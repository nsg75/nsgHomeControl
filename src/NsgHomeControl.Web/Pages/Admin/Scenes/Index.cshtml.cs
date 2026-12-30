using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Rules;

namespace NsgHomeControl.Web.Pages.Admin.Scenes;

/// <summary>The scenes in the order of their buttons, and templates for new ones.</summary>
public sealed class IndexModel(AppDbContext db) : PageModel
{
    private IReadOnlyList<SceneTarget> _targets = [];

    public IReadOnlyList<HomeScene> Scenes { get; private set; } = [];

    /// <summary>"Alle Rollläden: ganz herunter".</summary>
    public IEnumerable<string> Steps(HomeScene scene) => scene.Spec.Steps
        .Select(s => (Step: s, Target: _targets.FirstOrDefault(t => (t.Kind, t.Group, t.Device, t.Climate) == (s.Kind, s.Group, s.Device, s.Goal.On is not null))))
        .Where(s => s.Target is not null).Select(s => $"{s.Target!.Name}: {RuleWords.Then(s.Step.Goal)}");

    public async Task OnGetAsync(CancellationToken ct)
    {
        Scenes = [.. (await db.Scenes.AsNoTracking().OrderBy(s => s.Rank).ThenBy(s => s.Id).ToListAsync(ct)).Select(s => s.Read())];
        _targets = await EditModel.TargetsAsync(db, ct);
    }

    /// <summary>Puts a scene before the one above it.</summary>
    public async Task<IActionResult> OnPostUpAsync(int id, CancellationToken ct)
    {
        var scenes = await db.Scenes.OrderBy(s => s.Rank).ThenBy(s => s.Id).ToListAsync(ct);
        var at = scenes.FindIndex(s => s.Id == id);
        if (at > 0) (scenes[at - 1], scenes[at]) = (scenes[at], scenes[at - 1]);
        for (var i = 0; i < scenes.Count; i++) scenes[i].Rank = i + 1;
        await db.SaveChangesAsync(ct);
        return RedirectToPage();
    }
}
