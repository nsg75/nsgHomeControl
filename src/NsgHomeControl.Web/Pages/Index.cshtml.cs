using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;

namespace NsgHomeControl.Web.Pages;

/// <summary>The overview: warnings and weather on top, below the devices by room, to be operated right there.</summary>
public sealed class IndexModel(HomeViewer viewer) : PageModel
{
    public Overview Home { get; private set; } = new([], [], false, false);
    public bool IsAdmin => User.IsInRole(Roles.Admin);
    public bool SeveralPlaces => Home.Places.Count > 1;

    public async Task OnGetAsync(CancellationToken ct) => Home = await viewer.ReadAsync(ct);

    /// <summary>The upper part alone: the open page fetches it when the weather or a notice has changed.</summary>
    public async Task<IActionResult> OnGetTopAsync(CancellationToken ct) => Partial("_Top", await viewer.ReadAsync(ct));
}
