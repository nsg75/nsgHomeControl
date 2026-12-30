using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Rules;

namespace NsgHomeControl.Web.Pages.Admin.Rules;

/// <summary>The rules in their order, what is missing for them to work, and templates for new ones.</summary>
public sealed class IndexModel(AppDbContext db, HomeState state) : PageModel
{
    public IReadOnlyList<HomeRule> Rules { get; private set; } = [];
    public IReadOnlyList<Device> Devices { get; private set; } = [];
    public IReadOnlyList<DeviceGroup> Groups { get; private set; } = [];
    public IReadOnlyList<string> Gaps { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        Rules = [.. (await db.Rules.AsNoTracking().OrderBy(r => r.Level).ThenBy(r => r.Rank).ThenBy(r => r.Id).ToListAsync(ct)).Select(r => r.Read())];
        Devices = await db.Devices.AsNoTracking().Include(d => d.Groups).Where(d => !d.Gone).ToListAsync(ct);
        Groups = await db.Groups.AsNoTracking().OrderBy(g => g.Name).ToListAsync(ct);
        Gaps = RuleWords.Gaps(Rules, Devices, await db.Places.CountAsync(ct));
    }

    /// <summary>Puts a comfort rule before the one above it: when both want something, the upper one wins.</summary>
    public async Task<IActionResult> OnPostUpAsync(int id, CancellationToken ct)
    {
        var rules = await db.Rules.Where(r => r.Level == RuleLevel.Comfort).OrderBy(r => r.Rank).ThenBy(r => r.Id).ToListAsync(ct);
        var at = rules.FindIndex(r => r.Id == id);
        if (at > 0) (rules[at - 1], rules[at]) = (rules[at], rules[at - 1]);
        for (var i = 0; i < rules.Count; i++) rules[i].Rank = i + 1;
        await db.SaveChangesAsync(ct);
        state.Signal();
        return RedirectToPage();
    }
}
