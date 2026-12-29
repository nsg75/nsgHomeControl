using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using NsgHome.Web.Data;
using NsgHome.Web.Home;

namespace NsgHome.Web.Pages.Admin;

/// <summary>How long the history is kept.</summary>
public sealed class SettingsModel(AppDbContext db, Journal journal) : PageModel
{
    [BindProperty] public int KeepDays { get; set; } = 90;

    public async Task OnGetAsync(CancellationToken ct)
        => KeepDays = await db.Settings.Where(s => s.Id == 1).Select(s => (int?)s.KeepDays).FirstOrDefaultAsync(ct) ?? 90;

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (KeepDays is < 1 or > 365) ModelState.AddModelError(nameof(KeepDays), "Bitte gib eine Zahl zwischen 1 und 365 ein.");
        if (!ModelState.IsValid) return Page();
        var settings = await db.Settings.FirstOrDefaultAsync(s => s.Id == 1, ct);
        if (settings is null) db.Settings.Add(settings = new HomeSettings());
        settings.KeepDays = KeepDays;
        await db.SaveChangesAsync(ct);
        var deleted = await journal.CleanAsync(ct);
        TempData["Message"] = "Gespeichert." + (deleted > 0 ? $" {deleted} ältere Einträge sind gelöscht." : "");
        return RedirectToPage();
    }
}
