using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using NsgHome.Connectors;
using NsgHome.Web.Data;
using NsgHome.Web.Home;

namespace NsgHome.Web.Pages.Admin.Devices;

/// <summary>Name, type and room of a device. An empty name and "as the system says" follow the system, also when it changes later.</summary>
public sealed class EditModel(AppDbContext db, HomeState state) : PageModel
{
    [BindProperty] public string? Name { get; set; }
    [BindProperty] public DeviceKind? Kind { get; set; }
    [BindProperty] public int? RoomId { get; set; }
    [BindProperty] public bool Hidden { get; set; }

    public Device Device { get; private set; } = null!;
    public List<Place> Places { get; private set; } = [];
    public DeviceFeatures Can => HomeJson.Read<DeviceFeatures>(Device.Features);
    public DateTime? LastSeenUtc => state.Device(Device.Id)?.AtUtc ?? Device.StateUtc;

    public async Task<IActionResult> OnGetAsync(int id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        (Name, Kind, RoomId, Hidden) = (Device.OwnName, Device.OwnKind, Device.RoomId, Device.Hidden);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        var name = string.IsNullOrWhiteSpace(Name) ? null : Name.Trim();
        if (name?.Length > 60) ModelState.AddModelError(nameof(Name), "Der Name darf höchstens 60 Zeichen haben.");
        if (RoomId is { } room && Places.All(p => p.Rooms.All(r => r.Id != room))) ModelState.AddModelError(nameof(RoomId), "Diesen Raum gibt es nicht mehr.");
        if (!ModelState.IsValid) return Page();

        Device.OwnName = name == Device.VendorName ? null : name;
        Device.OwnKind = Kind;
        Device.RoomId = RoomId;
        Device.Hidden = Hidden;
        await db.SaveChangesAsync(ct);
        TempData["Message"] = $"{Device.Name} ist gespeichert.";
        return RedirectToPage("Index");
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
