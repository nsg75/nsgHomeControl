using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Web.Data;

namespace NsgHomeControl.Web.Pages.Admin.Places;

/// <summary>The places with their rooms.</summary>
public sealed class IndexModel(AppDbContext db) : PageModel
{
    public List<Place> Places { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
        => Places = await db.Places.AsNoTracking().Include(p => p.Rooms).OrderBy(p => p.Name).ToListAsync(ct);
}
