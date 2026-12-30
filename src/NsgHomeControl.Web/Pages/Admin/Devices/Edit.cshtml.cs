using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;

namespace NsgHomeControl.Web.Pages.Admin.Devices;

/// <summary>Name, type and room of a device and what the rules have to know about it. An empty name and "as the system says" follow the system, also when it changes later.</summary>
public sealed class EditModel(AppDbContext db, HomeState state, SystemHost systems) : PageModel
{
    [BindProperty] public string? Name { get; set; }
    [BindProperty] public DeviceKind? Kind { get; set; }
    [BindProperty] public int? RoomId { get; set; }
    [BindProperty] public bool Hidden { get; set; }
    [BindProperty] public int? Facing { get; set; }
    [BindProperty] public int? WindLimit { get; set; }
    [BindProperty] public bool NeverDown { get; set; }
    /// <summary>Locks it for so many hours from now; 0 ends a lock, null leaves it as it is.</summary>
    [BindProperty] public int? LockHours { get; set; }

    public Device Device { get; private set; } = null!;
    public List<Place> Places { get; private set; } = [];
    public DeviceFeatures Can => HomeJson.Read<DeviceFeatures>(Device.Features);
    /// <summary>Goes up and down, so rules can drive it.</summary>
    public bool Drives => !Can.Power && (Can.UpDown || Can.Position);
    /// <summary>Rules can do something with it.</summary>
    public bool Obeys => Drives || Can.Power;
    public DateTime? LockedUntilUtc => Device.LockedUntilUtc > DateTime.UtcNow ? Device.LockedUntilUtc : null;
    public DeviceState State => state.Device(Device.Id)?.State ?? HomeJson.Read<DeviceState>(Device.State);
    /// <summary>For whoever wants to know why something is shown the way it is.</summary>
    public RawDevice? Raw => systems.Raw(Device);
    public DateTime? LastSeenUtc => state.Device(Device.Id)?.AtUtc ?? Device.StateUtc;

    public async Task<IActionResult> OnGetAsync(int id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        (Name, Kind, RoomId, Hidden) = (Device.OwnName, Device.OwnKind, Device.RoomId, Device.Hidden);
        (Facing, WindLimit, NeverDown) = (Device.Facing, Device.WindLimit, Device.NeverDown);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        var name = string.IsNullOrWhiteSpace(Name) ? null : Name.Trim();
        if (name?.Length > 60) ModelState.AddModelError(nameof(Name), "Der Name darf höchstens 60 Zeichen haben.");
        if (RoomId is { } room && Places.All(p => p.Rooms.All(r => r.Id != room))) ModelState.AddModelError(nameof(RoomId), "Diesen Raum gibt es nicht mehr.");
        if (Drives && Facing is < 0 or > 359) ModelState.AddModelError(nameof(Facing), "Diese Himmelsrichtung gibt es nicht.");
        if (Drives && WindLimit is < 10 or > 150) ModelState.AddModelError(nameof(WindLimit), "Der Windgrenzwert muss zwischen 10 und 150 km/h liegen.");
        if (Obeys && LockHours is < 0 or > 168) ModelState.AddModelError(nameof(LockHours), "Länger als eine Woche lässt sich ein Gerät nicht sperren.");
        if (!ModelState.IsValid) return Page();

        Device.OwnName = name == Device.VendorName ? null : name;
        Device.OwnKind = Kind;
        Device.RoomId = RoomId;
        Device.Hidden = Hidden;
        if (Drives) (Device.Facing, Device.WindLimit, Device.NeverDown) = (Facing, WindLimit, NeverDown);
        if (Obeys && LockHours is { } hours) Device.LockedUntilUtc = hours == 0 ? null : DateTime.UtcNow.AddHours(hours);

        await db.SaveChangesAsync(ct);
        state.Signal();
        TempData["Message"] = $"{Device.Name} ist gespeichert.";
        return RedirectToPage("Index");
    }

    /// <summary>Tells the motor which position to keep.</summary>
    public async Task<IActionResult> OnPostMyAsync(int id, int? myPosition, int? mySlats, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        ModelState.Clear();
        var command = new DeviceCommand { MyPosition = myPosition, MySlats = Can.SetMySlats ? mySlats : null };
        var problem = myPosition is null ? "Bitte trag die Höhe ein."
            : state.Rules(id)?.Protected is { } reason ? "Die my-Position lässt sich gerade nicht festlegen, weil sich das Gerät dabei bewegen könnte. " + reason
            : await systems.SendAsync([id], command, Origin.Of(User.FindFirstValue(ClaimTypes.Name)), ct);
        if (problem is null) TempData["Message"] = $"Die my-Position von {Device.Name} ist gesendet: {Words.My(command.MyPosition, command.MySlats)}. Ob der Motor sie übernommen hat, steht im Verlauf.";
        else TempData["Problem"] = problem;
        return RedirectToPage(new { id });
    }

    /// <summary>Forgets a device its system does not list any more. The history keeps its lines.</summary>
    public async Task<IActionResult> OnPostDeleteAsync(int id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        if (!Device.Gone)
        {
            TempData["Problem"] = "Das System meldet dieses Gerät noch, es käme gleich wieder. Blende es stattdessen aus.";
            return RedirectToPage("Index");
        }

        db.Devices.Remove(Device);
        await db.SaveChangesAsync(ct);
        state.RemoveDevice(id);
        TempData["Message"] = $"{Device.Name} ist entfernt.";
        return RedirectToPage("Index");
    }

    private async Task<bool> LoadAsync(int id, CancellationToken ct)
    {
        Places = await db.Places.AsNoTracking().Include(p => p.Rooms).OrderBy(p => p.Name).ToListAsync(ct);
        if (await db.Devices.Include(d => d.System).FirstOrDefaultAsync(d => d.Id == id, ct) is not { } device) return false;
        Device = device;
        return true;
    }
}
