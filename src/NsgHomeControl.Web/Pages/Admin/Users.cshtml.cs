using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Services;

namespace NsgHomeControl.Web.Pages.Admin;

/// <summary>Who may use nsgHomeControl, and who may set it up.</summary>
public sealed class UsersModel(AccountService accounts) : PageModel
{
    public List<AccountService.UserOverview> Users { get; private set; } = [];

    /// <summary>The local way in stays an administrator, and nobody locks themselves out.</summary>
    public bool CanChange(User user) => !(user.ExternalSubject is null && user.UserName == "admin") && !IsSelf(user.Id);

    public async Task OnGetAsync(CancellationToken ct) => Users = await accounts.OverviewAsync(ct);

    public async Task<IActionResult> OnPostAsync(int id, string role, CancellationToken ct)
    {
        var problem = IsSelf(id) ? "Deine eigene Rolle kannst du nicht ändern, sonst sperrst du dich womöglich aus." : await accounts.SetRoleAsync(id, role, ct);
        if (problem is null) TempData["Message"] = "Die Rolle ist geändert. Die Person meldet sich einmal neu an.";
        else TempData["Problem"] = problem;
        return RedirectToPage();
    }

    private bool IsSelf(int id) => User.FindFirstValue(ClaimTypes.NameIdentifier) == id.ToString();
}
