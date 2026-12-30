using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Services;

namespace NsgHomeControl.Web.Pages.Admin.Systems;

/// <summary>Name and credentials of a system. What is stored is never shown again, only that it is there.</summary>
[EnableRateLimiting("systems")]
public sealed class EditModel(AppDbContext db, SystemStore store, SystemHost host, HomeState state) : PageModel
{
    [BindProperty] public string? Name { get; set; }
    [BindProperty] public Dictionary<string, string?> Fields { get; set; } = [];

    public ConnectorType Type { get; private set; } = null!;
    public HomeSystem? System { get; private set; }
    public bool IsStored { get; private set; }

    public async Task<IActionResult> OnGetAsync(int? id, string? type, CancellationToken ct)
    {
        if (!await LoadAsync(id, type, ct)) return NotFound();
        Name = System?.Name ?? Type.Name;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int? id, string? type, CancellationToken ct)
    {
        if (!await LoadAsync(id, type, ct)) return NotFound();
        if (string.IsNullOrWhiteSpace(Name)) ModelState.AddModelError(nameof(Name), "Bitte gib einen Namen ein.");
        else if (Name.Trim().Length > 60) ModelState.AddModelError(nameof(Name), "Der Name darf höchstens 60 Zeichen haben.");

        // Every field or none: a new user name with the old password would only be a refused sign-in.
        var entered = Type.Fields.Where(f => !string.IsNullOrEmpty(Fields.GetValueOrDefault(f.Key))).ToList();
        var changed = entered.Count > 0;
        if ((changed || !IsStored) && entered.Count < Type.Fields.Count)
        {
            foreach (var field in Type.Fields.Except(entered)) ModelState.AddModelError($"Fields[{field.Key}]", $"Bitte fülle auch „{field.Label}“ aus.");
        }

        if (!ModelState.IsValid) return Page();

        var system = System;
        if (system is null) db.Systems.Add(system = new HomeSystem { Type = Type.Id });
        system.Name = Name!.Trim();
        if (changed || System is null)
        {
            system.Settings = store.Protect(Type.Fields.ToDictionary(f => f.Key, f => f.Secret ? Fields[f.Key]! : Fields[f.Key]!.Trim()));
            // The token belongs to the credentials from before.
            system.Memory = null;
            if (System is not null) await host.StopSystemAsync(system.Id);
        }

        await db.SaveChangesAsync(ct);
        await host.RestartAsync(system.Id);
        TempData["Message"] = $"{system.Name} ist gespeichert.";
        return RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostDeleteAsync(int? id, CancellationToken ct)
    {
        if (id is null || !await LoadAsync(id, null, ct) || System is not { } system) return NotFound();
        await host.StopSystemAsync(system.Id);
        var devices = await db.Devices.Where(d => d.SystemId == system.Id).Select(d => d.Id).ToListAsync(ct);
        db.Systems.Remove(system);
        await db.SaveChangesAsync(ct);
        state.RemoveSystem(system.Id);
        foreach (var device in devices) state.RemoveDevice(device);
        TempData["Message"] = $"{system.Name} ist entfernt, die Zugangsdaten sind gelöscht.";
        return RedirectToPage("Index");
    }

    private async Task<bool> LoadAsync(int? id, string? type, CancellationToken ct)
    {
        if (id is { } known)
        {
            System = await db.Systems.FirstOrDefaultAsync(s => s.Id == known, ct);
            if (System is null) return false;
            type = System.Type;
        }

        if (host.Types.FirstOrDefault(t => t.Id == type) is not { } found) return false;
        Type = found;
        IsStored = System is not null && store.IsComplete(System, found);
        return true;
    }
}
