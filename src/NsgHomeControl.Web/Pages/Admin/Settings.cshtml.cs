using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Rules;
using NsgHomeControl.Web.Services;

namespace NsgHomeControl.Web.Pages.Admin;

/// <summary>How long the history is kept, how long the rules wait after a hand, and whether messages get out.</summary>
public sealed class SettingsModel(AppDbContext db, Journal journal, HomeState state, Notifier notifier) : PageModel
{
    [BindProperty] public int? HandHours { get; set; }
    public bool CanNotify => notifier.CanNotify;
    public bool CanMail => notifier.CanMail;

    [BindProperty] public int KeepDays { get; set; } = 90;

    public async Task OnGetAsync(CancellationToken ct)
    {
        var settings = await db.Settings.AsNoTracking().FirstOrDefaultAsync(s => s.Id == 1, ct) ?? new HomeSettings();
        (KeepDays, HandHours) = (settings.KeepDays, settings.HandHours ?? RuleHost.DefaultHandHours);
    }

    public IActionResult OnPostTest()
    {
        if (!CanNotify && !CanMail) TempData["Problem"] = "Weder die Benachrichtigungen von MatOS noch MatSMTP sind mit nsgHomeControl verbunden.";
        else
        {
            notifier.Post("nsghomecontrol-test", "Test von nsgHomeControl", "So kommt eine Nachricht an, wenn der Windschutz auslöst oder etwas nicht erreichbar ist.", "info");
            TempData["Message"] = "Die Testnachricht ist unterwegs.";
        }

        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (KeepDays is < 1 or > 365) ModelState.AddModelError(nameof(KeepDays), "Bitte gib eine Zahl zwischen 1 und 365 ein.");
        if (HandHours is < 0 or > 24) ModelState.AddModelError(nameof(HandHours), "Bitte gib eine Zahl zwischen 0 und 24 ein.");
        if (!ModelState.IsValid) return Page();
        var settings = await db.Settings.FirstOrDefaultAsync(s => s.Id == 1, ct);
        if (settings is null) db.Settings.Add(settings = new HomeSettings());
        settings.KeepDays = KeepDays;
        settings.HandHours = HandHours;
        await db.SaveChangesAsync(ct);
        state.Signal();
        var deleted = await journal.CleanAsync(ct);
        TempData["Message"] = "Gespeichert." + (deleted > 0 ? $" {deleted} ältere Einträge sind gelöscht." : "");
        return RedirectToPage();
    }
}
