using System.Text.Json.Serialization;
using NsgHomeControl.Connectors;
using NsgHomeControl.Connectors.Weather;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Infrastructure;

namespace NsgHomeControl.Web.Rules;

/// <summary>What the rules know about the weather of a place at one moment; null means "not known", never "nothing".</summary>
public sealed record Sky(double Latitude, double Longitude)
{
    /// <summary>The strongest gust from now until so many hours ahead.</summary>
    public Func<int, double?> Gust { get; init; } = _ => null;
    public IReadOnlyList<WeatherAlert>? Alerts { get; init; }
    public double? Temperature { get; init; }
    public double? MaxToday { get; init; }
    public Radiation? Sun { get; init; }
    /// <summary>Something has been missing for so long that waiting any longer would be careless.</summary>
    public bool Blind { get; init; }
}

/// <summary>A device as the rules see it.</summary>
public sealed record RuleDevice(int Id, string Name, DeviceKind Kind, DeviceFeatures Can, DeviceState State)
{
    /// <summary>Can be sent something right now.</summary>
    public bool Ready { get; init; } = true;
    /// <summary>Works on an order.</summary>
    public bool Busy { get; init; }
    /// <summary>When its last order was over, and whether it was carried out.</summary>
    public DateTimeOffset? EndedAt { get; init; }
    public bool EndedWell { get; init; }

    /// <summary>The direction its window faces, in degrees clockwise from north.</summary>
    public int? Facing { get; init; }
    /// <summary>The gusts its maker allows (km/h).</summary>
    public int? WindLimit { get; init; }
    /// <summary>In front of a door: never comes down by itself, so nobody is locked out.</summary>
    public bool NeverDown { get; init; }
    public DateTimeOffset? LockedUntil { get; init; }
    public Sky? Sky { get; init; }
    /// <summary>The groups it belongs to.</summary>
    public IReadOnlyList<int> Groups { get; init; } = [];

    /// <summary>How warm it is in its room.</summary>
    public int? Indoor { get; init; }
    /// <summary>The blinds and shutters of its room that a rule is about to bring down.</summary>
    public IReadOnlyList<string> Coming { get; init; } = [];
    /// <summary>The same if the rules that only observe were active.</summary>
    public IReadOnlyList<string> WouldCome { get; init; } = [];
}

public sealed record RuleSettings(TimeSpan HandPause, DateTimeOffset? PausedUntil, TimeZoneInfo Zone);

/// <summary>What a device shall be: at a height, with its slats, or an air conditioner on or off. What is null does not matter.</summary>
public sealed record Goal(int? Position, int? Slats = null)
{
    public static readonly Goal Off = new((int?)null) { On = false };

    public bool? On { get; init; }
    public AcMode? Mode { get; init; }
    public int? Target { get; init; }
    public FanLevel? Fan { get; init; }

    [JsonIgnore]
    public DeviceCommand Command => new() { Position = Position, Slats = Slats, On = On, Mode = Mode, Target = Target, Fan = Fan };

    /// <summary>The state once the goal is reached.</summary>
    public DeviceState Applied(DeviceState state) => state with
    {
        Position = Position ?? state.Position, PositionAssumed = Position is null && state.PositionAssumed, Slats = Slats ?? state.Slats, SlatsAssumed = Slats is null && state.SlatsAssumed, On = On ?? state.On, Mode = Mode ?? state.Mode, Target = Target ?? state.Target, Fan = Fan ?? state.Fan,
    };
}

// ---- What is remembered from one moment to the next, stored as JSON with the device.

/// <summary>How far a rule is for one device.</summary>
public sealed class RuleTrack
{
    /// <summary>Since when its conditions are met without having begun.</summary>
    public DateTimeOffset? Since { get; set; }
    public DateTimeOffset? ActiveSince { get; set; }
    /// <summary>Since when they are over without having ended.</summary>
    public DateTimeOffset? Releasing { get; set; }
}

/// <summary>The comfort rule a device follows; what it needs when the rule is over or deleted.</summary>
public sealed record Following(int RuleId, BackTo Back, bool Night);

/// <summary>What was wanted and what was done about it: once for real, once for the rules that only observe.</summary>
public sealed class Run
{
    public Goal? Goal { get; set; }
    /// <summary>The rule that acted last, by its name.</summary>
    public string? Name { get; set; }
    public Following? Following { get; set; }
    /// <summary>Where the device was before the rule took it.</summary>
    public Goal? Before { get; set; }
    /// <summary>Where it goes now that the rule is over.</summary>
    public Goal? Rest { get; set; }
    public DateTimeOffset? SentAt { get; set; }
    public int Tries { get; set; }
    /// <summary>Done, or given up: the goal is not sent again.</summary>
    public bool Settled { get; set; }
    /// <summary>Since when it should be somewhere else.</summary>
    public DateTimeOffset? NeedSince { get; set; }
    /// <summary>Somebody was already told that it does not work.</summary>
    public bool Alarmed { get; set; }
    /// <summary>Where the device would be, if this run could move it.</summary>
    public DeviceState? Pretended { get; set; }
}

public sealed class DeviceMemory
{
    public Dictionary<int, RuleTrack> Rules { get; set; } = [];
    /// <summary>When somebody operated it last.</summary>
    public DateTimeOffset? HandAt { get; set; }
    /// <summary>Since when an air conditioner has been running.</summary>
    public DateTimeOffset? OnSince { get; set; }
    public Run Real { get; set; } = new();
    public Run? Shadow { get; set; }
}

// ---- What comes out.

public enum Truth { No, Yes, Unknown }

/// <summary>A rule for one device at one moment.</summary>
/// <param name="Because">Why, as the end of a sentence with "weil".</param>
/// <param name="Brief">Why, in a few words.</param>
/// <param name="Until">When a warning that is behind it ends.</param>
/// <param name="Began">It began at this very moment.</param>
/// <param name="Waits">The blinds and shutters it waits for, when nothing else is missing.</param>
public sealed record Judged(HomeRule Rule, RuleTrack Track, Truth Start, string Because, string Brief, DateTimeOffset? Until, bool Began = false, IReadOnlyList<string>? Waits = null);

public enum DecisionLevel { None, Base, Comfort, Paused, Hand, Protection, Locked }

/// <summary>What a device shall do, and why. Without a goal it is left alone.</summary>
public sealed record Decision(DecisionLevel Level, Goal? Goal, string Why, Judged? By = null, DateTimeOffset? Until = null)
{
    /// <summary>The same as something that only would happen.</summary>
    public string Would { get; init; } = Goal is null ? Why : "Wäre " + Words.Low(Why);
}

/// <param name="Send">To be sent now; null: nothing to do.</param>
/// <param name="First">The first try, not a repetition.</param>
/// <param name="Trouble">Protection wants it up and it does not get there; said once.</param>
/// <param name="GaveUp">A comfort rule tried several times in vain; said once.</param>
public sealed record Step(Decision Decision, Goal? Send = null, bool First = false, bool Trouble = false, bool GaveUp = false);

/// <summary>
/// The rules as a pure calculation: weather, devices and time in, what shall be done out. Everything it remembers is in the
/// <see cref="DeviceMemory"/> it is given, so the running app, "observe" and the look back use the same code.
/// Every active rule wants a state, and the highest level wins: locked, protection, a hand, comfort, the base state. A command goes out only
/// when the wanted state changes; only protection insists.
/// </summary>
public static class RuleEngine
{
    /// <summary>A motor's own idea of "all the way up" may be a few percent off.</summary>
    public const int Near = 4;
    private const int NearSlats = 10;
    /// <summary>From here on down it gives shade.</summary>
    private const int Shade = 50;

    private const int ComfortTries = 3;

    private static readonly TimeSpan ComfortPause = TimeSpan.FromMinutes(5), TroubleAfter = TimeSpan.FromMinutes(5), LongestTrip = TimeSpan.FromMinutes(3);
    private static readonly int[] ProtectionPauses = [2, 3, 5, 10, 20, 30];

    /// <summary>Looks at the conditions of every rule that covers the device and brings its tracks up to date.</summary>
    public static IReadOnlyList<Judged> Judge(RuleDevice device, IEnumerable<HomeRule> rules, DeviceMemory memory, DateTimeOffset now, TimeZoneInfo zone)
    {
        memory.OnSince = device.State.On switch { true => memory.OnSince ?? now, false => null, _ => memory.OnSince };
        var judged = new List<Judged>();
        foreach (var rule in rules.Where(r => r.Mode != RuleMode.Off && r.Covers(device)))
        {
            if (!memory.Rules.TryGetValue(rule.Id, out var track)) memory.Rules[rule.Id] = track = new RuleTrack();
            judged.Add(Judge(device, rule, track, memory.OnSince, now, zone));
        }

        foreach (var gone in memory.Rules.Keys.Where(id => judged.All(j => j.Rule.Id != id)).ToList()) memory.Rules.Remove(gone);
        return judged;
    }

    private sealed record Check(RuleCondition Condition, Truth Start, Truth Hold, string Because, string Brief, DateTimeOffset? Until = null);

    private static Judged Judge(RuleDevice device, HomeRule rule, RuleTrack track, DateTimeOffset? onSince, DateTimeOffset now, TimeZoneInfo zone)
    {
        var spec = rule.Spec;
        // A rule that only observes lives in a house where the others that observe are at work.
        var coming = rule.Mode == RuleMode.Active ? device.Coming : device.WouldCome;
        var checks = spec.When.Select(c => InTheRoom(c, device, coming, onSince, now) ?? Settled(Look(c, device, now, zone))).ToList();
        var inTime = rule.Level == RuleLevel.Protection || spec.IsTime(TimeZoneInfo.ConvertTime(now, zone).DateTime);
        var start = inTime ? Together(checks, c => c.Start) : Truth.No;
        var hold = inTime ? Together(checks, c => c.Hold) : Truth.No;

        // Not known: everything stays as it is.
        var before = track.ActiveSince;
        if (track.ActiveSince is null)
        {
            track.Since = start switch { Truth.Yes => track.Since ?? now, Truth.No => null, _ => track.Since };
            if (start == Truth.Yes && now - track.Since >= TimeSpan.FromMinutes(spec.After)) (track.ActiveSince, track.Since, track.Releasing) = (now, null, null);
        }
        else
        {
            track.Releasing = hold switch { Truth.No => track.Releasing ?? now, Truth.Yes => null, _ => track.Releasing };
            // Clouds and gusts come back, a time that is over does not: then there is nothing to wait for.
            if (!inTime || hold == Truth.No && now - track.Releasing >= TimeSpan.FromMinutes(spec.Release)) (track.ActiveSince, track.Releasing) = (null, null);
        }

        var reasons = checks.Where(c => c.Condition.Must && c.Hold == Truth.Yes)
            .Concat(checks.Where(c => !c.Condition.Must && c.Start == Truth.Yes).Take(rule.Level == RuleLevel.Protection ? 2 : 1)).ToList();
        if (reasons.Count == 0) reasons = checks.Where(c => c.Hold == Truth.Yes && c.Condition.Release is not null).Take(1).ToList();
        var because = Words.List(reasons.Select(r => r.Because));
        // It only waits for its end, and none of its conditions holds any more.
        var brief = string.Join(", ", reasons.Select(r => r.Brief).Where(b => b.Length > 0).Distinct());
        if (because.Length == 0 && track.Releasing is { } over) (because, brief) = ($"„{rule.Name}“ erst um {Ui.Moment(over + TimeSpan.FromMinutes(spec.Release))} endet", "endet gleich");
        // Right after a start or in a short gap: it goes on as it was.
        else if (because.Length == 0 && checks.Any(c => c.Hold == Truth.Unknown)) (because, brief) = ("gerade frische Werte fehlen", "frische Werte fehlen noch");
        var waits = inTime && track.ActiveSince is null && coming.Count > 0 && start == Truth.No
            && Together([.. checks.Select(c => c.Condition.Kind == ConditionKind.Shaded ? c with { Start = Truth.Yes } : c)], c => c.Start) == Truth.Yes;
        return new Judged(rule, track, start, because, brief, reasons.Max(r => r.Until),
            before is null && track.ActiveSince is not null, waits ? coming : null);

        // Without any fresh weather for long, protection assumes the worst and comfort nothing at all.
        Check Settled(Check check) => check with { Start = Settle(check.Start), Hold = Settle(check.Hold) };
        Truth Settle(Truth truth) => truth != Truth.Unknown || device.Sky?.Blind != true ? truth : rule.Level == RuleLevel.Protection ? Truth.Yes : Truth.No;
    }

    /// <summary>The conditions that need no weather; null: it is another one.</summary>
    private static Check? InTheRoom(RuleCondition condition, RuleDevice device, IReadOnlyList<string> coming, DateTimeOffset? onSince, DateTimeOffset now)
    {
        var warm = Ui.Whole(device.Indoor, "°C");
        switch (condition.Kind)
        {
            case ConditionKind.Indoor:
                return Measured(condition, device.Indoor, condition.Limit, condition.Release, $"es im Raum {warm} warm ist", $"Raum {warm}");
            case ConditionKind.Chilly:
                // The same turned around: the colder, the more.
                return Measured(condition, -device.Indoor, -condition.Limit, -condition.Release, $"es im Raum nur {warm} warm ist", $"Raum {warm}");
            case ConditionKind.Running:
            {
                var on = device.State.On switch { true => Truth.Yes, false => Truth.No, _ => Truth.Unknown };
                var hours = (now - onSince)?.TotalHours;
                return new Check(condition, on == Truth.Yes && !(hours >= condition.Limit) ? Truth.No : on, on, $"sie seit {Ui.Whole(hours, "Std.")} läuft", $"läuft seit {Ui.Whole(hours, "Std.")}");
            }
            case ConditionKind.Shaded:
                // Once it runs it goes on, whatever the blinds do.
                return new Check(condition, coming.Count == 0 ? Truth.Yes : Truth.No, Truth.Yes, "", "");
            default:
                return null;
        }
    }

    private static Truth Together(IReadOnlyList<Check> checks, Func<Check, Truth> of)
    {
        if (checks.Count == 0) return Truth.No;
        var must = checks.Where(c => c.Condition.Must).Select(of).ToList();
        var any = checks.Where(c => !c.Condition.Must).Select(of).ToList();
        var one = any.Count == 0 || any.Contains(Truth.Yes) ? Truth.Yes : any.Contains(Truth.Unknown) ? Truth.Unknown : Truth.No;
        return must.Contains(Truth.No) || one == Truth.No ? Truth.No : must.Contains(Truth.Unknown) ? Truth.Unknown : one;
    }

    private static Check Look(RuleCondition condition, RuleDevice device, DateTimeOffset now, TimeZoneInfo zone)
    {
        if (device.Sky is not { } sky) return new Check(condition, Truth.No, Truth.No, "", "");
        var blind = ("es zu lange keine frischen Wetterdaten gibt", "keine frischen Wetterdaten");
        switch (condition.Kind)
        {
            case ConditionKind.Gust:
            {
                // The maker's limit only ever makes it more careful.
                var limit = Math.Min(condition.Limit ?? 0, device.WindLimit ?? double.MaxValue);
                var release = Math.Min(condition.Release ?? limit, limit - ((condition.Limit ?? 0) - (condition.Release ?? condition.Limit ?? 0)));
                var gust = sky.Gust(condition.Hours);
                return gust is null ? new Check(condition, Truth.Unknown, Truth.Unknown, blind.Item1, blind.Item2)
                    : Measured(condition, gust, limit, release, $"Böen bis {Ui.Whole(gust, "km/h")} erwartet werden", $"Böen bis {Ui.Whole(gust, "km/h")}");
            }
            case ConditionKind.Alert:
            {
                if (sky.Alerts is null) return new Check(condition, Truth.Unknown, Truth.Unknown, blind.Item1, blind.Item2);
                var alert = sky.Alerts.Where(a => a.IsWind && (a.From is null || a.From <= now.AddHours(condition.Hours)) && (a.Until is null || a.Until > now)).MaxBy(a => a.Until ?? DateTimeOffset.MaxValue);
                if (alert is null) return new Check(condition, Truth.No, Truth.No, "", "");
                var name = Words.Warning(alert.Event);
                return new Check(condition, Truth.Yes, Truth.Yes, $"vor {name} gewarnt wird", $"Warnung vor {name}", alert.Until);
            }
            case ConditionKind.Sun:
            {
                if (device.Facing is not { } facing) return new Check(condition, Truth.No, Truth.No, "", "");
                // Once the sun is behind the house, a bright sky alone is no reason for shade.
                var watts = !Sun.Reaches(now, sky.Latitude, sky.Longitude, facing) ? 0 : sky.Sun is { } sun ? Sun.OnWall(sun, now, sky.Latitude, sky.Longitude, facing) : (double?)null;
                return Measured(condition, watts, condition.Limit, condition.Release, $"die Sonne mit {Ui.Whole(watts, "W/m²")} aufs Fenster scheint", $"Sonne {Ui.Whole(watts, "W/m²")}");
            }
            case ConditionKind.Temperature:
                return Measured(condition, sky.Temperature, condition.Limit, condition.Release, $"es draußen {Ui.Whole(sky.Temperature, "°C")} warm ist", $"draußen {Ui.Whole(sky.Temperature, "°C")}");
            case ConditionKind.MaxToday:
                return Measured(condition, sky.MaxToday, condition.Limit, condition.Release, $"heute bis {Ui.Whole(sky.MaxToday, "°C")} erwartet werden", $"heute bis {Ui.Whole(sky.MaxToday, "°C")}");
            default:
                var night = IsNight(condition, sky, now, zone) ? Truth.Yes : Truth.No;
                return new Check(condition, night, night, "es Nacht ist", "Nacht");
        }
    }

    private static Check Measured(RuleCondition condition, double? value, double? limit, double? release, string because, string brief)
        => value is not { } v ? new Check(condition, Truth.Unknown, condition.Release is null ? Truth.Yes : Truth.Unknown, because, brief)
            : new Check(condition, v >= limit ? Truth.Yes : Truth.No, condition.Release is null || v >= release ? Truth.Yes : Truth.No, because, brief);

    private static bool IsNight(RuleCondition condition, Sky sky, DateTimeOffset now, TimeZoneInfo zone)
    {
        var local = TimeZoneInfo.ConvertTime(now, zone);
        if (local.Hour >= 12) return !Sun.IsUp(now.AddMinutes(-condition.AfterSunset), sky.Latitude, sky.Longitude);
        var until = local.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? condition.UntilWeekend : condition.Until;
        return until is { } time ? TimeOnly.FromDateTime(local.DateTime) < time : !Sun.IsUp(now, sky.Latitude, sky.Longitude);
    }

    /// <summary>What the given rules want of the device now and whether something has to be sent for it.</summary>
    /// <param name="rules">The rules that count in this run, in their order.</param>
    public static Step Drive(RuleDevice device, IReadOnlyList<Judged> rules, DeviceMemory memory, Run run, RuleSettings settings, DateTimeOffset now)
    {
        var decision = Decide(device, rules, memory, run, settings, now);
        return Act(device, decision, run, now);
    }

    private static Decision Decide(RuleDevice device, IReadOnlyList<Judged> rules, DeviceMemory memory, Run run, RuleSettings settings, DateTimeOffset now)
    {
        var climate = device.Can.Power;
        if (device.LockedUntil > now)
            return new Decision(DecisionLevel.Locked, null, $"Gesperrt bis {Ui.Moment(device.LockedUntil)}. {(climate ? "nsgHomeControl schaltet nichts." : "Nichts bewegt sich, auch nicht bei Wind.")}", null, device.LockedUntil);

        if (rules.FirstOrDefault(r => r.Rule.Level == RuleLevel.Protection && r.Track.ActiveSince is not null) is { } protection)
        {
            var pause = TimeSpan.FromMinutes(protection.Rule.Spec.Release);
            if (protection.Track.Releasing is { } since)
                return new Decision(DecisionLevel.Protection, new Goal(0), $"Oben, weil es gerade noch zu windig war. Frei um {Ui.Moment(since + pause)}.", protection, since + pause);
            return new Decision(DecisionLevel.Protection, new Goal(0), $"Oben, weil {protection.Because}." + (protection.Until is { } end ? $" Frei frühestens um {Ui.Moment(end + pause)}." : ""), protection);
        }

        var hand = memory.HandAt + settings.HandPause;
        if (hand > now)
        {
            // Whoever operates it takes over. Only a night still ends for a device the night rule had closed, and an air conditioner a rule had
            // switched on is not forgotten because somebody set another temperature.
            (run.Rest, run.Before) = (null, null);
            if (run.Following is { Night: false } && !(climate && device.State.On != false)) run.Following = null;
            return new Decision(DecisionLevel.Hand, null, $"Von Hand bedient. Die Automatik macht um {Ui.Moment(hand)} weiter.", null, hand);
        }

        if (settings.PausedUntil > now)
            return new Decision(DecisionLevel.Paused, null, settings.PausedUntil.Value.Year > 9000 ? "Die Automatik ist pausiert." : $"Die Automatik ist bis {Ui.Moment(settings.PausedUntil)} pausiert.", null, settings.PausedUntil);

        string? refused = null;
        if (rules.Select(r => (Judged: r, Goal: r.Rule.Level == RuleLevel.Comfort && r.Track.ActiveSince is not null ? Fit(r.Rule.Spec.Goal, device.Can) : null)).FirstOrDefault(r => r.Goal is not null)
            is { Goal: { } goal, Judged: var comfort })
        {
            var spec = comfort.Rule.Spec;
            var going = run.Following?.RuleId == comfort.Rule.Id && run.Goal == goal;
            refused = goal.Position is null or 0 ? null : Refusal(device, rules, going);
            if (refused is null)
            {
                if (run.Following is null) run.Before = Now(device);
                run.Following = new Following(comfort.Rule.Id, spec.Back, spec.IsNight);
                run.Rest = null;
                // Nobody wants the motor to start at two in the morning because a pause is over.
                if (spec.IsNight && (hand > comfort.Track.ActiveSince || settings.PausedUntil > comfort.Track.ActiveSince))
                    return new Decision(DecisionLevel.Hand, null, "Bleibt diese Nacht, wie es ist: Am Abend war die Automatik pausiert.", comfort);
                var comes = new Decision(DecisionLevel.Comfort, goal, $"{Words.Of(goal)}, weil {comfort.Because}.", comfort);
                return goal.On == true ? comes with { Would = $"Würde {Words.Doing(goal)}, weil {comfort.Because}." } : comes;
            }
        }

        if (run.Following is { } over && refused is null)
        {
            run.Rest = (device.Kind != DeviceKind.Blind && over.Back == BackTo.Before ? run.Before : null) ?? (climate ? Goal.Off : new Goal(0));
            (run.Following, run.Before) = (null, null);
        }

        if (device.Kind == DeviceKind.Blind && !climate && rules.Any(r => r.Rule.Level == RuleLevel.Comfort)) return new Decision(DecisionLevel.Base, new Goal(0), refused ?? "Oben, weil keine Regel etwas anderes verlangt.");
        if (rules.Count == 0 && run.Rest is null) return new Decision(DecisionLevel.None, null, "");
        var idle = climate ? Soon(rules) : null;
        return new Decision(DecisionLevel.Base, run.Rest, refused ?? (run.Rest is { } rest ? $"{Words.Of(rest)}, weil keine Regel etwas anderes verlangt." + (idle is null ? "" : " " + idle) : idle ?? "Keine Regel verlangt gerade etwas."));
    }

    /// <summary>What an air conditioner is waiting for, when a rule is about to begin.</summary>
    private static string? Soon(IReadOnlyList<Judged> rules)
    {
        foreach (var r in rules.Where(r => r.Track.ActiveSince is null && r.Rule.Spec.Goal is not null))
        {
            if (r.Waits is { } names) return $"„{r.Rule.Name}“ wartet auf Schatten: {Words.List(names)} {(names.Count > 1 ? "sollen" : "soll")} zuerst herunter.";
            if (r.Track.Since is { } since) return $"„{r.Rule.Name}“ beginnt gegen {Ui.Moment(since + TimeSpan.FromMinutes(r.Rule.Spec.After))}, wenn es so bleibt.";
        }

        return null;
    }

    /// <summary>
    /// A rule is about to bring the device down, or it is on its way. Not when something holds it up (protection, a hand, a lock, a pause) or when it
    /// does not react: nobody shall sit in the heat waiting for shade that does not come.
    /// </summary>
    public static bool IsComing(RuleDevice device, IReadOnlyList<Judged> rules, Decision decision, Run run)
    {
        if (!device.Ready || device.State.Position is not { } position) return false;
        if (decision is { Level: DecisionLevel.Comfort, Goal.Position: { } goal }) return goal >= Shade && position < goal - Near && !run.Settled;
        return decision.Level == DecisionLevel.Base && Refusal(device, rules, false) is null
            && rules.Any(r => r.Rule is { Level: RuleLevel.Comfort, Spec.Position: >= Shade } && r.Track is { ActiveSince: null, Since: not null } && position < r.Rule.Spec.Position - Near);
    }

    private static Goal? Now(RuleDevice device) => device.Can.Power
        ? device.State.On == true ? new Goal((int?)null) { On = true, Mode = device.State.Mode, Target = device.State.Target, Fan = device.State.Fan } : Goal.Off
        : device.State.Position is { } position ? new Goal(position) : null;

    /// <summary>Why a device must not come down by itself; null when it may.</summary>
    /// <param name="going">It is already down for this rule: a gap in the weather data does not bring it up at once.</param>
    private static string? Refusal(RuleDevice device, IReadOnlyList<Judged> rules, bool going)
    {
        if (device.NeverDown) return device.Kind == DeviceKind.Blind ? "Oben, weil dieses Gerät nie von selbst herunterfährt." : "Bleibt, wie es ist: Dieses Gerät fährt nie von selbst herunter.";
        if (device.Kind != DeviceKind.Blind) return null;
        var wind = rules.Where(r => r.Rule.Level == RuleLevel.Protection && r.Rule.Spec.WatchesWind).ToList();
        if (wind.Count == 0) return "Oben, weil kein Windschutz für dieses Gerät aktiv ist.";
        if (going || wind.All(r => r.Start == Truth.No)) return null;
        return wind.Any(r => r.Start == Truth.Yes) ? $"Oben, weil {wind.First(r => r.Start == Truth.Yes).Because}." : "Oben, weil gerade frische Wetterdaten fehlen.";
    }

    /// <summary>The goal as far as the device can do it; null when it cannot at all.</summary>
    public static Goal? Fit(Goal? goal, DeviceFeatures can)
    {
        if (goal is null or { On: false }) return goal;
        if (goal.On == true)
        {
            // Better nothing than heating where it should cool.
            if (goal.Mode is { } mode && !can.Modes.Contains(mode)) return null;
            return goal with { Target = goal.Target is { } target && can.Target is { } range ? Math.Clamp(target, range.Min, range.Max) : null, Fan = goal.Fan is { } fan && can.Fans.Contains(fan) ? fan : null };
        }

        var position = can.Position || goal.Position is 0 or 100 ? goal.Position : goal.Position >= 50 ? 100 : 0;
        return new Goal(position, can.Slats && position > 0 ? goal.Slats : null);
    }

    private static Step Act(RuleDevice device, Decision decision, Run run, DateTimeOffset now)
    {
        if (decision.Goal is not { } goal)
        {
            (run.Goal, run.SentAt, run.Tries, run.Settled, run.NeedSince, run.Alarmed) = (null, null, 0, false, null, false);
            return new Step(decision);
        }

        if (run.Goal != goal) (run.Goal, run.SentAt, run.Tries, run.Settled, run.NeedSince, run.Alarmed) = (goal, null, 0, false, null, false);

        var insists = decision.Level == DecisionLevel.Protection;
        // Where it was only sent to proves nothing: protection wants to have sent it up itself, and an order nobody confirmed is tried again.
        var there = device.State.PositionAssumed && (insists || run.SentAt is not null && !device.EndedWell) ? null : IsAt(device, goal);
        if (there == true)
        {
            (run.Settled, run.NeedSince, run.Tries, run.Alarmed) = (true, null, 0, false);
            return new Step(decision);
        }

        // Done once is enough, unless protection sees it somewhere else again.
        if (run.Settled && (!insists || there is null)) return new Step(decision);
        run.Settled = false;

        if (device.Busy && now - run.SentAt < LongestTrip) return new Step(decision);
        // Carried out, as far as the device can tell.
        if (run.SentAt is { } sent && device.EndedWell && device.EndedAt >= sent && (there is null || !insists))
        {
            (run.Settled, run.NeedSince) = (true, null);
            return new Step(decision);
        }

        run.NeedSince ??= now;
        var trouble = insists && !run.Alarmed && now - run.NeedSince >= TroubleAfter;
        if (trouble) run.Alarmed = true;

        var pause = insists ? TimeSpan.FromMinutes(ProtectionPauses[Math.Clamp(run.Tries - 1, 0, ProtectionPauses.Length - 1)]) : ComfortPause;
        if (!device.Ready || run.Tries > 0 && now - run.SentAt < pause) return new Step(decision, Trouble: trouble);
        if (!insists && run.Tries >= ComfortTries)
        {
            run.Settled = true;
            return new Step(decision, GaveUp: true);
        }

        run.Tries++;
        run.SentAt = now;
        return new Step(decision, goal, run.Tries == 1, trouble);
    }

    /// <summary>Whether somebody can see that it is not what it should be. The slats do not count: motors only guess their angle.</summary>
    public static bool IsElsewhere(RuleDevice device, Goal goal) => IsAt(device, goal with { Slats = null }) == false;

    /// <summary>Whether the device is where it shall be; null when it does not say.</summary>
    private static bool? IsAt(RuleDevice device, Goal goal)
    {
        if (goal.On is { } on)
        {
            if (device.State.On is not { } runs) return null;
            return runs == on && (!on || Same(goal.Mode, device.State.Mode) && Same(goal.Target, device.State.Target) && Same(goal.Fan, device.State.Fan));
        }

        if (device.State.Position is not { } position) return null;
        if (Math.Abs(position - (goal.Position ?? position)) > Near) return false;
        return goal.Slats is not { } slats || device.State.Slats is not { } now || Math.Abs(now - slats) <= NearSlats;

        static bool Same<T>(T? wanted, T? now) where T : struct => wanted is null || now is null || wanted.Equals(now);
    }
}
