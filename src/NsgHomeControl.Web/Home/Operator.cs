using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Infrastructure;
using NsgHomeControl.Web.Rules;

namespace NsgHomeControl.Web.Home;

/// <summary>
/// What people do with several devices at once: all blinds up, a scene. Both count as operated by hand. The answers say what did not work, or are
/// null; what works is done in any case.
/// </summary>
public sealed class Operator(AppDbContext db, HomeState state, SystemHost systems)
{
    /// <summary>Also the hidden ones: this is what one presses when the wind comes up.</summary>
    public async Task<string?> BlindsUpAsync(string? person, CancellationToken ct)
    {
        var blinds = (await db.Devices.AsNoTracking().Where(d => !d.Gone).ToListAsync(ct)).Where(d => d.Kind == DeviceKind.Blind).ToList();
        if (blinds.Count == 0) return "Es gibt keine Jalousien.";
        // Somebody may be standing on a ladder in front of a locked one.
        var free = blinds.Where(d => !IsLocked(d)).ToList();
        if (free.Count == 0) return "Alle Jalousien sind gesperrt.";
        var problem = await systems.SendAsync([.. free.Select(d => d.Id)], new DeviceCommand { Position = 0 }, Origin.Of(person), ct);
        return problem ?? (free.Count < blinds.Count ? $"Gesperrt und nicht gefahren: {Names(blinds.Except(free))}." : null);
    }

    public async Task<string?> SceneAsync(int id, string? person, CancellationToken ct)
    {
        if (await db.Scenes.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct) is not { } stored) return "Diese Szene gibt es nicht mehr.";
        var scene = stored.Read();
        var wanted = (await db.Devices.AsNoTracking().Include(d => d.Groups).Where(d => !d.Gone).ToListAsync(ct))
            .Select(d => (Device: d, Can: HomeJson.Read<DeviceFeatures>(d.Features))).Select(d => (d.Device, d.Can, Goal: scene.For(d.Device, d.Can))).Where(d => d.Goal is not null).ToList();
        if (wanted.Count == 0) return "Für diese Szene gibt es gerade kein Gerät.";

        var problems = new List<string>();
        var ready = new List<(Device Device, Goal Goal)>();
        var locked = new List<Device>();
        var held = new List<(Device Device, string Reason)>();
        foreach (var (device, can, goal) in wanted)
        {
            if (IsLocked(device)) locked.Add(device);
            // As with a single device: under protection everything may go up, nothing down.
            else if (goal!.Position is > 0 && state.Rules(device.Id)?.Protected is { } reason) held.Add((device, reason));
            else if (RuleEngine.Fit(goal, can) is { } fit) ready.Add((device, fit));
            else problems.Add($"{device.Name} kennt die Betriebsart „{Words.Of(goal!.Mode ?? AcMode.Auto)}“ nicht.");
        }

        problems.InsertRange(0, held.GroupBy(h => h.Reason, h => h.Device).Select(group => $"{Names(group)}: {group.Key}"));
        if (locked.Count > 0) problems.Insert(0, $"Gesperrt: {Names(locked)}.");
        // It is not left half done because somebody closes the page meanwhile.
        var sent = await Task.WhenAll(ready.GroupBy(r => r.Goal, r => r.Device.Id)
            .Select(group => systems.SendAsync([.. group], group.Key.Command, new Origin(EntrySource.Scene, person, scene.Name), CancellationToken.None)));
        problems.AddRange(sent.OfType<string>().Distinct());
        if (problems.Count > 0 && sent.Any(s => s is null)) problems.Add("Der Rest läuft.");
        return problems.Count == 0 ? null : string.Join(" ", problems);
    }

    private static bool IsLocked(Device device) => device.LockedUntilUtc > DateTime.UtcNow;

    private static string Names(IEnumerable<Device> devices) => Words.List(devices.Select(d => d.Name).Order(StringComparer.Create(Ui.De, true)));
}
