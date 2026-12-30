using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Infrastructure;

namespace NsgHomeControl.Web.Pages.Admin.Devices;

/// <summary>A group: its name, its devices and which rules and scenes use it.</summary>
public sealed class GroupModel(AppDbContext db, HomeState state) : PageModel
{
    [BindProperty] public string? Name { get; set; }
    [BindProperty] public List<int> Members { get; set; } = [];

    public DeviceGroup? Group { get; private set; }
    public IReadOnlyList<Device> Devices { get; private set; } = [];
    /// <summary>The rules and scenes that name it, each in quotation marks.</summary>
    public IReadOnlyList<string> Users { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(int? id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        if (Group is not null) (Name, Members) = (Group.Name, [.. Group.Devices.Select(d => d.Id)]);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int? id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        var name = Name?.Trim() ?? "";
        if (name.Length is 0 or > 60) ModelState.AddModelError("", "Bitte gib einen Namen mit höchstens 60 Zeichen ein.");
        else if ((await db.Groups.AsNoTracking().Where(g => g.Id != id).Select(g => g.Name).ToListAsync(ct)).Any(n => string.Compare(n, name, true, Ui.De) == 0))
            ModelState.AddModelError("", $"Es gibt schon eine Gruppe „{name}“.");
        if (!ModelState.IsValid) return Page();

        var group = Group;
        if (group is null) db.Groups.Add(group = new DeviceGroup());
        group.Name = name;
        // What is not in the list stays: a device its system does not name right now comes back into its group.
        group.Devices.RemoveAll(d => Devices.Any(o => o.Id == d.Id) && !Members.Contains(d.Id));
        group.Devices.AddRange(Devices.Where(d => Members.Contains(d.Id) && group.Devices.All(o => o.Id != d.Id)));
        await db.SaveChangesAsync(ct);
        state.Signal();
        TempData["Message"] = $"„{group.Name}“ ist gespeichert.";
        return RedirectToPage("Index", new { id = (int?)null });
    }

    public async Task<IActionResult> OnPostDeleteAsync(int? id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct) || Group is null) return NotFound();
        db.Groups.Remove(Group);
        await db.SaveChangesAsync(ct);
        state.Signal();
        TempData["Message"] = $"„{Group.Name}“ ist gelöscht.";
        return RedirectToPage("Index", new { id = (int?)null });
    }

    private async Task<bool> LoadAsync(int? id, CancellationToken ct)
    {
        Devices = [.. (await db.Devices.Where(d => !d.Gone).ToListAsync(ct)).OrderBy(d => d.Name, StringComparer.Create(Ui.De, true))];
        if (id is null) return true;
        Group = await db.Groups.Include(g => g.Devices).FirstOrDefaultAsync(g => g.Id == id, ct);
        if (Group is null) return false;
        Users =
        [
            .. (await db.Rules.AsNoTracking().OrderBy(r => r.Name).ToListAsync(ct)).Where(r => r.Read().Spec.Groups.Contains(Group.Id)).Select(r => $"Regel „{r.Name}“"),
            .. (await db.Scenes.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct)).Where(s => s.Read().Spec.Steps.Any(p => p.Group == Group.Id)).Select(s => $"Szene „{s.Name}“"),
        ];
        return true;
    }
}
