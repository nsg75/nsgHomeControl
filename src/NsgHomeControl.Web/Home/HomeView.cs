using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Connectors.Weather;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Infrastructure;
using NsgHomeControl.Web.Rules;

namespace NsgHomeControl.Web.Home;

/// <summary>A device as the overview shows it; the page asks for this every few seconds.</summary>
/// <param name="Note">What stands in the way or is worth knowing, under the state.</param>
/// <param name="Ready">False: it cannot be operated right now.</param>
/// <param name="Why">What the rules want of it, and why.</param>
/// <param name="Observed">What the rules that only observe would do.</param>
/// <param name="ByHand">The rules wait because somebody operated it.</param>
public sealed record DeviceView(int Id, string Status, string? Note, bool Busy, bool Ready, int? Position, int? Slats, bool? On, AcMode? Mode, int? Target,
    FanLevel? Fan, AirFlow? Air, string? Climate, string? Why, string? Observed, bool ByHand)
{
    /// <summary>The position kept in the motor, in words.</summary>
    public string? My { get; init; }
}

/// <summary>A device with what its card needs once.</summary>
public sealed record DeviceCard(int Id, string Name, DeviceKind Kind, DeviceFeatures Can, DeviceView Now);

public sealed record RoomCards(string Name, IReadOnlyList<DeviceCard> Devices);

public sealed record PlaceCards(int? Id, string Name, WeatherReport? Weather, IReadOnlyList<RoomCards> Rooms);

/// <summary>A system that does not work right now, in a sentence.</summary>
public sealed record SystemNotice(string Name, string Text, bool Refused);

/// <summary>What is worth knowing about the rules as a whole.</summary>
/// <param name="HasComfort">There is something to pause.</param>
/// <param name="Locked">The locked devices, each as "name bis 18:00".</param>
public sealed record AutomationNotice(bool HasComfort, DateTime? PausedUntilUtc, IReadOnlyList<string> Locked);

/// <summary>A scene as a button.</summary>
public sealed record SceneButton(int Id, string Name, string Icon);

public sealed record Overview(IReadOnlyList<PlaceCards> Places, IReadOnlyList<SystemNotice> Notices, bool HasPlace, bool HasSystem)
{
    public AutomationNotice Automation { get; init; } = new(false, null, []);
    public IReadOnlyList<SceneButton> Scenes { get; init; } = [];

    public IEnumerable<DeviceCard> Cards => Places.SelectMany(p => p.Rooms).SelectMany(r => r.Devices);

    /// <summary>Changes when a device, a name, a room or a scene does: then the page has to be built again.</summary>
    public string Layout => Stamp(string.Join('|', Places.SelectMany(p => p.Rooms.SelectMany(r => r.Devices.Select(d => $"{p.Name}/{r.Name}/{d.Id}/{d.Name}/{d.Kind}/{HomeJson.Write(d.Can)}")))
        .Concat(Scenes.Select(s => $"{s.Id}/{s.Name}/{s.Icon}"))));

    /// <summary>Changes when the weather or a notice does.</summary>
    public string Top => Stamp(string.Join('|', Places.Select(p => $"{p.Id}{p.Weather?.At.Ticks}").Concat(Notices.Select(n => n.Name + n.Text)).Append($"{Automation.PausedUntilUtc}{string.Join(',', Automation.Locked)}")));

    private static string Stamp(string text) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))[..16];
}

/// <summary>Puts the overview together: the devices by place and room, their states, the weather and the systems that do not work.</summary>
public sealed class HomeViewer(AppDbContext db, HomeState state)
{
    public async Task<Overview> ReadAsync(CancellationToken ct)
    {
        var places = await db.Places.AsNoTracking().Include(p => p.Rooms).OrderBy(p => p.Name).ToListAsync(ct);
        var systems = await db.Systems.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct);
        var devices = await db.Devices.AsNoTracking().Where(d => !d.Hidden && !d.Gone).ToListAsync(ct);
        var cards = devices.Select(d => (d.RoomId, Card: CardOf(d))).OrderBy(d => Order(d.Card.Kind)).ThenBy(d => d.Card.Name, StringComparer.Create(Ui.De, true)).ToList();

        var result = places.Select(p => new PlaceCards(p.Id, p.Name, state.Weather(p.Id), [.. p.Rooms.InOrder()
            .Select(r => new RoomCards(r.Name, [.. cards.Where(c => c.RoomId == r.Id).Select(c => c.Card)])).Where(r => r.Devices.Count > 0)])).ToList();
        if (cards.Where(c => c.RoomId is null).Select(c => c.Card).ToList() is { Count: > 0 } homeless)
        {
            var rest = new RoomCards("Ohne Raum", homeless);
            // With one place there is no doubt where they are.
            if (result.Count == 1) result[0] = result[0] with { Rooms = [.. result[0].Rooms, rest] };
            else result.Add(new PlaceCards(null, "Ohne Ort", null, [rest]));
        }

        var paused = await db.Settings.AsNoTracking().Where(s => s.Id == 1).Select(s => s.PausedUntilUtc).FirstOrDefaultAsync(ct);
        return new Overview(result, [.. systems.Select(Notice).OfType<SystemNotice>()], places.Count > 0, systems.Count > 0)
        {
            Automation = new AutomationNotice(await db.Rules.AnyAsync(r => r.Mode == RuleMode.Active && r.Level == RuleLevel.Comfort, ct), paused > DateTime.UtcNow ? paused : null,
                [.. devices.Where(d => d.LockedUntilUtc > DateTime.UtcNow).OrderBy(d => d.Name).Select(d => $"{d.Name} bis {Ui.Moment(d.LockedUntilUtc)}")]),
            Scenes = await db.Scenes.AsNoTracking().OrderBy(s => s.Rank).ThenBy(s => s.Id).Select(s => new SceneButton(s.Id, s.Name, s.Icon)).ToListAsync(ct),
        };
    }

    private SystemNotice? Notice(HomeSystem system) => state.System(system.Id) switch
    {
        { Phase: SystemPhase.Refused } s => new SystemNotice(system.Name, s.Message ?? "Die Anmeldung wurde abgelehnt.", true),
        { Phase: SystemPhase.Waiting } s => new SystemNotice(system.Name, $"{s.Message}{(s.NextTryUtc is { } next ? $" Nächster Versuch um {Ui.Moment(next)}." : "")}", false),
        _ => null,
    };

    private DeviceCard CardOf(Device device)
    {
        var can = HomeJson.Read<DeviceFeatures>(device.Features);
        return new DeviceCard(device.Id, device.Name, device.Kind, can, ViewOf(device, can));
    }

    private DeviceView ViewOf(Device device, DeviceFeatures can)
    {
        var live = state.Device(device.Id);
        var now = live?.State ?? HomeJson.Read<DeviceState>(device.State);
        var phase = state.System(device.SystemId)?.Phase;
        var online = phase == SystemPhase.Online;
        var busy = live?.OrderId is not null;
        var note = !online ? $"{(phase == SystemPhase.Connecting ? "Verbindet sich" : "Nicht verbunden")}{(live?.AtUtc is { } at ? $", Stand von {Ui.Moment(at)}" : "")}"
            : live?.Available != true ? "Nicht erreichbar"
            : now.LockedBy is { } lockedBy ? $"Gesperrt durch: {lockedBy}"
            : busy ? Words.Doing(live!.Command ?? new DeviceCommand())
            : can.Position && now.Position is null ? "Das Gerät hat seine Höhe nicht gemeldet. Nach der nächsten Fahrt steht sie hier."
            : null;
        // Nobody needs to read that the position is not known while it is on its way to one.
        var status = busy && now.Position is null && live!.Command is { } command && Assumption.Moves(command) ? "Unterwegs" : Words.State(can, now);
        var rules = state.Rules(device.Id);
        var climate = string.Join(" · ", new[] { now.Indoor is { } i ? $"Raum {i} °C" : null, now.Outdoor is { } o ? $"außen {o} °C" : null }.OfType<string>());
        return new DeviceView(device.Id, status, note, busy, online && live?.Available == true, now.Position, now.Slats, now.On, now.Mode, now.Target,
            now.Fan, now.Air, climate.Length > 0 ? climate : null, rules?.Why, rules?.Observed, rules?.ByHand == true)
        {
            My = can.My ? Words.My(now.MyPosition, now.MySlats) : null,
        };
    }

    private static int Order(DeviceKind kind) => kind switch { DeviceKind.Blind => 0, DeviceKind.Shutter => 1, DeviceKind.AirConditioner => 2, _ => 3 };
}
