using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;

namespace NsgHomeControl.Web.Pages.Admin.Systems;

/// <summary>The connected systems and how they are, and what else can be connected.</summary>
[EnableRateLimiting("systems")]
public sealed class IndexModel(AppDbContext db, HomeState state, SystemHost host) : PageModel
{
    public sealed record Row(HomeSystem System, ConnectorType? Type, SystemStatus? Status, int Devices);

    public List<Row> Systems { get; private set; } = [];
    public IReadOnlyList<ConnectorType> Types => host.Types;
    /// <summary>A connection is being made: the page looks again by itself.</summary>
    public bool Waiting => Systems.Any(s => s.Status is null or { Phase: SystemPhase.Connecting });

    public async Task OnGetAsync(CancellationToken ct)
    {
        var counts = await db.Devices.Where(d => !d.Gone).GroupBy(d => d.SystemId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        Systems = [.. (await db.Systems.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct))
            .Select(s => new Row(s, host.Types.FirstOrDefault(t => t.Id == s.Type), state.System(s.Id), counts.GetValueOrDefault(s.Id)))];
    }

    /// <summary>Does not wait for the next planned try.</summary>
    public async Task<IActionResult> OnPostConnectAsync(int id, CancellationToken ct)
    {
        if (!await db.Systems.AnyAsync(s => s.Id == id, ct)) return RedirectToPage();
        await host.RestartAsync(id);
        return RedirectToPage();
    }
}
