using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Services;

namespace NsgHomeControl.Web.Rules;

/// <summary>
/// Runs the rules: looks at weather and devices whenever something changes and at least once a minute, sends what the rules want and writes down
/// what those that only observe would have done. The thinking is in <see cref="RuleEngine"/>.
/// </summary>
public sealed class RuleHost(IServiceScopeFactory scopes, HomeState state, SystemHost systems, Journal journal, Notifier notifier, ILogger<RuleHost> logger) : BackgroundService
{
    public const int DefaultHandHours = 4;

    private static readonly TimeSpan Pace = TimeSpan.FromMinutes(1), Gather = TimeSpan.FromMilliseconds(300);

    /// <summary>A report older than this says nothing; when something is missing for as long again, protection acts.</summary>
    private static readonly TimeSpan Patience = TimeSpan.FromMinutes(30);

    private static readonly TimeSpan OutageAfter = TimeSpan.FromMinutes(30), OutageWithBlindDown = TimeSpan.FromMinutes(10);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<int, DateTimeOffset> _incomplete = [];
    private readonly Dictionary<int, (DateTimeOffset Since, bool Told)> _outages = [];

    /// <summary>The messages whose reason still stands, by their key.</summary>
    private readonly HashSet<string> _open = [];

    private sealed record House(IReadOnlyList<HomeRule> Rules, IReadOnlyList<Device> Devices, IReadOnlyList<Place> Places, IReadOnlyList<HomeSystem> Systems, HomeSettings Settings);

    private sealed record Work(Device Device, DeviceMemory Memory, IReadOnlyList<Judged> Judged, Step Real, Step? Shadow);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await EvaluateAsync(ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "The rules could not be evaluated");
            }

            await state.ChangedAsync(Pace, ct);
            // What changes together is looked at together.
            await Task.Delay(Gather, ct);
        }
    }

    /// <summary>Looks at everything once.</summary>
    public async Task EvaluateAsync(CancellationToken ct)
    {
        List<Work> work;
        await _gate.WaitAsync(ct);
        try
        {
            work = await ThinkAsync(DateTimeOffset.UtcNow, ct);
            await SayAsync(work);
        }
        finally
        {
            _gate.Release();
        }

        // One order for all devices that shall do the same for the same reason. A system that does not answer holds up no other.
        await Task.WhenAll(work.Where(w => w.Real.Send is not null)
            .GroupBy(w => (w.Real.Send, w.Real.Decision.Level, w.Real.Decision.By?.Rule.Id, w.Memory.Real.Name))
            .Select(async group =>
            {
                var problem = await systems.SendAsync([.. group.Select(w => w.Device.Id)], group.Key.Send!.Command, OriginOf(group.First().Real, group.First().Memory.Real), ct);
                if (problem is not null) logger.LogWarning("A rule could not move its devices: {Problem}", problem);
            }));
    }

    /// <summary>Writes down what the observing rules would do and tells the administrators what matters.</summary>
    private async Task SayAsync(IReadOnlyList<Work> work)
    {
        foreach (var w in work.Where(w => w.Shadow?.Send is { } goal && goal != w.Real.Send))
            await journal.NoteAsync(w.Device, OriginOf(w.Shadow!, w.Memory.Shadow!), Words.Of(w.Shadow!.Send!.Command), EntryOutcome.Observed);

        foreach (var begun in work.SelectMany(w => w.Judged.Where(j => j.Began && j.Rule.Spec.Tell).Select(j => (w.Device, Judged: j))).GroupBy(b => b.Judged.Rule.Id))
        {
            var rule = begun.First().Judged.Rule;
            var active = rule.Mode == RuleMode.Active;
            foreach (var (device, judged) in begun)
                await journal.NoteAsync(device, new Origin(EntrySource.Rule, null, rule.Name, judged.Brief), "Nachricht an die Administratoren", active ? EntryOutcome.Note : EntryOutcome.Observed);
            if (active) Tell(NoteKey(rule.Id), rule.Name, string.Join(" ", begun.Select(b => $"{b.Device.Name}: {b.Judged.Brief.TrimEnd('.')}.")));
        }

        foreach (var w in work.Where(w => w.Real.Trouble))
        {
            await journal.NoteAsync(w.Device, OriginOf(w.Real, w.Memory.Real), "Ließ sich nicht hochfahren", EntryOutcome.Problem);
            Tell(TroubleKey(w), $"{w.Device.Name} bitte von Hand hochfahren",
                $"{w.Device.Name} soll zum Schutz nach oben ({w.Real.Decision.By?.Brief}), lässt sich aber nicht hochfahren. Bitte am Wandschalter hochfahren.");
        }

        foreach (var w in work.Where(w => w.Real.GaveUp))
            Tell(StuckKey(w), $"{w.Device.Name} reagiert nicht", $"Die Regel „{w.Memory.Real.Name}“ hat {w.Device.Name} dreimal vergeblich einen Befehl geschickt und gibt auf.");

        foreach (var group in work.Where(w => w.Real is { First: true, Decision.Level: DecisionLevel.Protection }).GroupBy(w => w.Real.Decision.By!.Rule.Id))
        {
            var by = group.First().Real.Decision.By!;
            Tell(RuleKey(group.Key), $"{by.Rule.Name}: fährt hoch", $"{Words.List(group.Select(w => w.Device.Name))}: {by.Brief}.");
        }

        // What is over needs nobody's attention any more.
        var standing = work.Where(w => w.Real.Decision.Level == DecisionLevel.Protection).Select(w => RuleKey(w.Real.Decision.By!.Rule.Id))
            .Concat(work.Where(w => w.Memory.Real.Alarmed).Select(TroubleKey))
            .Concat(work.Where(w => w.Memory.Real is { Settled: true, Tries: > 0 }).Select(StuckKey))
            .Concat(work.SelectMany(w => w.Judged).Where(j => j.Rule is { Mode: RuleMode.Active, Spec.Tell: true } && j.Track.ActiveSince is not null).Select(j => NoteKey(j.Rule.Id))).ToHashSet();
        foreach (var key in _open.Where(k => !standing.Contains(k)).ToList())
        {
            _open.Remove(key);
            notifier.Resolve(key);
        }
    }

    private static string TroubleKey(Work work) => $"nsghomecontrol-trouble-{work.Device.Id}";
    private static string StuckKey(Work work) => $"nsghomecontrol-stuck-{work.Device.Id}";
    private static string RuleKey(int id) => $"nsghomecontrol-rule-{id}";
    private static string NoteKey(int id) => $"nsghomecontrol-note-{id}";

    private void Tell(string key, string title, string text)
    {
        _open.Add(key);
        notifier.Post(key, title, text);
    }

    /// <summary>Ends the pause after a hand: the rules take the device over again at once.</summary>
    public async Task ResumeAsync(int deviceId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            if (await db.Devices.FirstOrDefaultAsync(d => d.Id == deviceId, ct) is not { } device) return;
            var memory = HomeJson.Read<DeviceMemory>(device.Automation);
            memory.HandAt = null;
            device.Automation = HomeJson.Write(memory);
            await db.SaveChangesAsync(ct);
        }
        finally
        {
            _gate.Release();
        }

        state.Signal();
    }

    /// <summary>Lets all comfort rules rest until then; null: they go on.</summary>
    public async Task PauseAsync(DateTime? untilUtc, string? person, CancellationToken ct)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var settings = await db.Settings.FirstOrDefaultAsync(s => s.Id == 1, ct);
            if (settings is null) db.Settings.Add(settings = new HomeSettings());
            settings.PausedUntilUtc = untilUtc;
            await db.SaveChangesAsync(ct);
        }

        await journal.AutomationAsync(untilUtc is not { } until ? "Läuft wieder" : until.Year > 9000 ? "Pausiert" : $"Pausiert bis {Infrastructure.Ui.Moment(until)}", person);
        state.Signal();
    }

    private static Origin OriginOf(Step step, Run run)
        => new(EntrySource.Rule, null, step.Decision.By?.Rule.Name ?? run.Name, step.Decision.By is { } by ? by.Brief : run.Name is null ? "Keine Regel verlangt etwas anderes" : "Vorbei");

    private async Task<List<Work>> ThinkAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var house = await LoadAsync(db, ct);
        Watch(house, now);

        var hands = state.TakeHands();
        var skies = house.Places.ToDictionary(p => p.Id, p => SkyOf(p, now));
        var settings = SettingsOf(house.Settings);
        var work = new List<Work>();
        var words = new Dictionary<int, DeviceRules>();
        var all = house.Devices.Select(d => (Device: d, Seen: See(d, skies))).Where(d => d.Seen is not null).ToList();
        // Whatever measures in a room does so for all devices there.
        var rooms = all.Where(d => d.Device.RoomId is not null && d.Seen!.Indoor is not null).GroupBy(d => d.Device.RoomId!.Value).ToDictionary(g => g.Key, g => g.First().Seen!.Indoor);
        var coming = new List<(int Room, string Name, bool Really)>();
        // Air conditioners come last: they wait for the shade.
        foreach (var (device, found) in all.OrderBy(d => d.Seen!.Can.Power))
        {
            var seen = found! with
            {
                Indoor = found!.Indoor ?? (device.RoomId is { } room ? rooms.GetValueOrDefault(room) : null),
                Coming = [.. coming.Where(c => c.Room == device.RoomId && c.Really).Select(c => c.Name)],
                WouldCome = [.. coming.Where(c => c.Room == device.RoomId && !c.Really).Select(c => c.Name)],
            };
            var memory = HomeJson.Read<DeviceMemory>(device.Automation);
            if (hands.TryGetValue(device.Id, out var hand))
            {
                memory.HandAt = new DateTimeOffset(DateTime.SpecifyKind(hand, DateTimeKind.Utc));
                if (memory.Shadow is { } watching) watching.Pretended = null;
            }

            var judged = RuleEngine.Judge(seen, house.Rules, memory, now, settings.Zone);
            var active = judged.Where(j => j.Rule.Mode == RuleMode.Active).ToList();
            var real = Drive(seen, active, memory, memory.Real, settings, now);
            Step? shadow = null;
            if (active.Count == judged.Count) memory.Shadow = null;
            else
            {
                var run = memory.Shadow ??= new Run();
                var pretended = seen with { State = run.Pretended ?? seen.State, Ready = true, Busy = false, EndedAt = null };
                shadow = Drive(pretended, judged, memory, run, settings, now);
                if (shadow.Send is { } goal) run.Pretended = goal.Applied(pretended.State);
                if (device.RoomId is { } here && RuleEngine.IsComing(pretended with { State = run.Pretended ?? seen.State }, judged, shadow.Decision, run)) coming.Add((here, device.Name, false));
            }

            if (device.RoomId is { } there && RuleEngine.IsComing(seen, active, real.Decision, memory.Real))
            {
                coming.Add((there, device.Name, true));
                if (shadow is null) coming.Add((there, device.Name, false));
            }

            work.Add(new Work(device, memory, judged, real, shadow));
            if (InWords(seen, real, shadow, active.Count > 0) is { } text) words[device.Id] = text;

            var json = HomeJson.Write(memory);
            if (json == Nothing) json = null;
            if (json != device.Automation) await db.Devices.Where(d => d.Id == device.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.Automation, json), ct);
        }

        state.Set(words);
        return work;
    }

    private static readonly string Nothing = HomeJson.Write(new DeviceMemory());

    private static Step Drive(RuleDevice device, IReadOnlyList<Judged> rules, DeviceMemory memory, Run run, RuleSettings settings, DateTimeOffset now)
    {
        var step = RuleEngine.Drive(device, rules, memory, run, settings, now);
        // The way back is still the work of the rule that is over.
        if (step.Decision.By is { } by) run.Name = by.Rule.Name;
        return step;
    }

    private static DeviceRules? InWords(RuleDevice device, Step real, Step? shadow, bool ruled)
    {
        var decision = real.Decision;
        var why = ruled || decision.Level == DecisionLevel.Locked || decision.Goal is not null ? decision.Why : null;
        // Locked, paused or in somebody's hands: that holds for both and is said once.
        var observed = shadow is not null && (!ruled || shadow.Decision.Goal != decision.Goal) && decision.Level != DecisionLevel.Locked
            ? shadow.Decision.Would : null;
        if (why is null && observed is null) return null;
        // Not there and not on its way: nobody should read that it is up while it is not.
        if (why is not null && decision.Goal is { } goal && !device.Busy && real.Send is null && RuleEngine.IsElsewhere(device, goal)) why = "Sollte so sein: " + Words.Low(why);
        return new DeviceRules(why, observed, decision.Level is DecisionLevel.Protection or DecisionLevel.Locked ? decision.Why : null, decision.Level == DecisionLevel.Locked,
            decision is { Level: DecisionLevel.Hand, Until: not null } && ruled || shadow?.Decision is { Level: DecisionLevel.Hand, Until: not null });
    }

    private static async Task<House> LoadAsync(AppDbContext db, CancellationToken ct) => new(
        [.. (await db.Rules.AsNoTracking().OrderBy(r => r.Rank).ThenBy(r => r.Id).ToListAsync(ct)).Select(r => r.Read())],
        [.. (await db.Devices.AsNoTracking().Include(d => d.Room).Include(d => d.Groups).Where(d => !d.Gone).ToListAsync(ct)).OrderBy(d => d.Name, StringComparer.Create(Infrastructure.Ui.De, true))],
        await db.Places.AsNoTracking().ToListAsync(ct),
        await db.Systems.AsNoTracking().ToListAsync(ct),
        await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1, ct) ?? new HomeSettings());

    public static RuleSettings SettingsOf(HomeSettings settings) => new(TimeSpan.FromHours(settings.HandHours ?? DefaultHandHours),
        settings.PausedUntilUtc is { } until ? new DateTimeOffset(DateTime.SpecifyKind(until, DateTimeKind.Utc)) : null, TimeZoneInfo.Local);

    /// <summary>The device as the rules see it; null when there is nothing to drive.</summary>
    private RuleDevice? See(Device device, Dictionary<int, Sky> skies)
    {
        var can = HomeJson.Read<DeviceFeatures>(device.Features);
        if (!can.UpDown && !can.Position && !can.Power) return null;
        var live = state.Device(device.Id);
        var now = live?.State ?? HomeJson.Read<DeviceState>(device.State);
        var there = state.System(device.SystemId)?.Phase == SystemPhase.Online && live?.Available == true;
        return DeviceOf(device, can, now, SkyFor(device, skies)) with
        {
            // What was measured before an outage says nothing about now.
            Indoor = there ? now.Indoor : null,
            Ready = there && now.LockedBy is null,
            Busy = live?.OrderId is not null,
            EndedAt = live?.Ended is { } ended ? new DateTimeOffset(ended.AtUtc) : null,
            EndedWell = live?.Ended?.Well == true,
        };
    }

    /// <summary>What was entered about a device, for the running rules and for the look back.</summary>
    public static RuleDevice DeviceOf(Device device, DeviceFeatures can, DeviceState now, Sky? sky) => new(device.Id, device.Name, device.Kind, can, now)
    {
        Facing = device.Facing, WindLimit = device.WindLimit, NeverDown = device.NeverDown, Sky = sky, Groups = [.. device.Groups.Select(g => g.Id)],
        LockedUntil = device.LockedUntilUtc is { } until ? new DateTimeOffset(DateTime.SpecifyKind(until, DateTimeKind.Utc)) : null,
    };

    /// <summary>The place of the room; with a single place there is no doubt.</summary>
    public static T? SkyFor<T>(Device device, IReadOnlyDictionary<int, T> places) where T : class
        => device.Room is { } room ? places.GetValueOrDefault(room.PlaceId) : places.Count == 1 ? places.Values.First() : null;

    private Sky SkyOf(Place place, DateTimeOffset now)
    {
        var report = state.Weather(place.Id) is { } r && now - r.At <= Patience ? r : null;
        var forecast = report?.Forecast;
        var complete = forecast?.Gust is not null && report?.Alerts is not null;
        if (complete) _incomplete.Remove(place.Id);
        else _incomplete.TryAdd(place.Id, now);
        return new Sky(place.Latitude, place.Longitude)
        {
            // A measurement alone says nothing about the next hours.
            Gust = hours => forecast?.Gust is null ? null : report!.GustWithin(hours),
            Alerts = report?.Alerts,
            Temperature = report?.Temperature,
            MaxToday = forecast?.MaxToday,
            Sun = forecast?.Sun,
            Blind = !complete && now - _incomplete[place.Id] >= Patience,
        };
    }

    /// <summary>Tells when a system is away for long; sooner while a blind is down that nobody could bring up then.</summary>
    private void Watch(House house, DateTimeOffset now)
    {
        foreach (var gone in _outages.Keys.Where(id => house.Systems.All(s => s.Id != id)).ToList()) _outages.Remove(gone);
        foreach (var system in house.Systems)
        {
            var phase = state.System(system.Id)?.Phase;
            var key = $"nsghomecontrol-system-{system.Id}";
            if (phase == SystemPhase.Online)
            {
                if (_outages.Remove(system.Id, out var over) && over.Told) notifier.Resolve(key);
                continue;
            }

            if (!_outages.TryGetValue(system.Id, out var outage)) _outages[system.Id] = outage = (now, false);
            var down = house.Devices.Where(d => d.SystemId == system.Id && d.Kind == DeviceKind.Blind && state.Device(d.Id)?.State is not { Position: 0, PositionAssumed: false }).Select(d => d.Name).ToList();
            if (outage.Told || phase != SystemPhase.Refused && now - outage.Since < (down.Count > 0 ? OutageWithBlindDown : OutageAfter)) continue;
            _outages[system.Id] = outage with { Told = true };
            notifier.Post(key, $"{system.Name} ist nicht erreichbar", (phase == SystemPhase.Refused ? "Die Anmeldung wurde abgelehnt. Bitte prüf die Zugangsdaten in nsgHomeControl."
                : "nsgHomeControl kann die Geräte gerade nicht bewegen und versucht es weiter.") + (down.Count > 0 ? $" Nicht sicher oben: {Words.List(down)}. Bei Wind bitte am Wandschalter hochfahren." : ""));
        }
    }
}
