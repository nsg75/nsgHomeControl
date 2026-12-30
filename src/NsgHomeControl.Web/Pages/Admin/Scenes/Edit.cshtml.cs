using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Infrastructure;

namespace NsgHomeControl.Web.Pages.Admin.Scenes;

/// <summary>One scene: its name, its sign and what each device shall do.</summary>
public sealed class EditModel(AppDbContext db) : PageModel
{
    [BindProperty] public SceneForm Input { get; set; } = new();

    public Scene? Scene { get; private set; }
    public IReadOnlyList<SceneTarget> Targets { get; private set; } = [];
    public IReadOnlyList<AcMode> Modes { get; private set; } = [];
    /// <summary>The devices no rule may bring down; a scene does.</summary>
    public IReadOnlyList<string> Doors { get; private set; } = [];

    /// <summary>What was entered for this target, or an empty line.</summary>
    public SceneLine Line(SceneTarget target) => Input.Lines.FirstOrDefault(l => l.Is(target)) ?? new SceneLine { Kind = target.Kind, Group = target.Group, Device = target.Device, Climate = target.Climate };

    public static async Task<IReadOnlyList<SceneTarget>> TargetsAsync(AppDbContext db, CancellationToken ct) => SceneTarget.All(
        await db.Devices.AsNoTracking().Include(d => d.Groups).Where(d => !d.Gone).ToListAsync(ct), await db.Groups.AsNoTracking().ToListAsync(ct));

    public async Task<IActionResult> OnGetAsync(int? id, string? template, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        if (Scene?.Read() is { } scene) Input = SceneForm.Of(scene.Name, scene.Icon, scene.Spec, Targets);
        else
        {
            var chosen = SceneTemplates.All.FirstOrDefault(t => t.Id == template) ?? SceneTemplates.All.First(t => t.Id == "own");
            Input = chosen.Id == "own" ? SceneForm.Of(null, "play", chosen.Spec, Targets) : SceneForm.Of(chosen.Name, chosen.Icon, chosen.Spec, Targets);
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int? id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        var spec = Input.Read(Targets, out var problems);
        foreach (var problem in problems) ModelState.AddModelError("", problem);
        if (!ModelState.IsValid) return Page();

        var scene = Scene;
        if (scene is null)
        {
            scene = new Scene { Rank = (await db.Scenes.MaxAsync(s => (int?)s.Rank, ct) ?? 0) + 1 };
            db.Scenes.Add(scene);
        }

        (scene.Name, scene.Icon, scene.Spec) = (Input.Name!.Trim(), Input.Icon, HomeJson.Write(spec));
        await db.SaveChangesAsync(ct);
        TempData["Message"] = $"„{scene.Name}“ ist gespeichert und steht als Knopf in der Übersicht.";
        return RedirectToPage("Index", new { id = (int?)null });
    }

    public async Task<IActionResult> OnPostDeleteAsync(int? id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct) || Scene is null) return NotFound();
        db.Scenes.Remove(Scene);
        await db.SaveChangesAsync(ct);
        TempData["Message"] = $"„{Scene.Name}“ ist gelöscht.";
        return RedirectToPage("Index", new { id = (int?)null });
    }

    private async Task<bool> LoadAsync(int? id, CancellationToken ct)
    {
        Targets = await TargetsAsync(db, ct);
        var devices = await db.Devices.AsNoTracking().Where(d => !d.Gone).ToListAsync(ct);
        Modes = [.. devices.SelectMany(d => HomeJson.Read<DeviceFeatures>(d.Features).Modes).Distinct().Order()];
        Doors = [.. devices.Where(d => d.NeverDown).Select(d => d.Name).Order(StringComparer.Create(Ui.De, true))];
        if (id is null) return true;
        Scene = await db.Scenes.FirstOrDefaultAsync(s => s.Id == id, ct);
        return Scene is not null;
    }
}
