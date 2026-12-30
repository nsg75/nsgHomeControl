using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Connectors.Weather;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Rules;

namespace NsgHomeControl.Web.Pages.Admin.Rules;

/// <summary>One rule: when, what then, when it is over, for which devices. The look back tries out what is entered, also before it is saved.</summary>
public sealed class EditModel(AppDbContext db, HomeState state, PastWeather past) : PageModel
{
    [BindProperty] public RuleForm Input { get; set; } = new();
    [BindProperty] public ReviewSpan Span { get; set; }

    public Rule? Rule { get; private set; }
    public IReadOnlyList<Device> Devices { get; private set; } = [];
    public IReadOnlyList<DeviceGroup> Groups { get; private set; } = [];

    public IReadOnlyList<DeviceReview>? Reviews { get; private set; }
    public (DateOnly From, DateOnly To) ReviewDays { get; private set; }
    public string? ReviewProblem { get; private set; }
    /// <summary>What the look back left out, each as a sentence.</summary>
    public IReadOnlyList<string> ReviewNotes { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(int? id, string? template, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        if (Rule?.Read() is { } rule) Input = RuleForm.Of(rule.Name, rule.Level, rule.Mode, rule.Spec);
        else
        {
            var chosen = RuleTemplates.All.FirstOrDefault(t => t.Id == template) ?? RuleTemplates.All.First(t => t.Id == "own");
            Input = RuleForm.Of(chosen.Id is "own" or "ac-own" ? null : chosen.Name, chosen.Level, RuleMode.Observe, chosen.Spec);
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int? id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        if (Check() is not { } spec) return Page();
        var rule = Rule;
        if (rule is null)
        {
            rule = new Rule { Rank = (await db.Rules.MaxAsync(r => (int?)r.Rank, ct) ?? 0) + 1 };
            db.Rules.Add(rule);
        }

        (rule.Name, rule.Level, rule.Mode, rule.Spec) = (Input.Name!.Trim(), spec.IsClimate ? RuleLevel.Comfort : Input.Level, Input.Mode, HomeJson.Write(spec));
        await db.SaveChangesAsync(ct);
        state.Signal();
        TempData["Message"] = $"„{rule.Name}“ ist gespeichert. " + rule.Mode switch
        {
            RuleMode.Active => spec.IsClimate ? "Die Regel ist aktiv." : "Die Regel ist aktiv und bewegt die Geräte.",
            RuleMode.Observe => "Sie beobachtet nur: Was sie tun würde, steht in der Übersicht und im Verlauf.",
            _ => "Sie ist ausgeschaltet.",
        };
        return RedirectToPage("Index", new { id = (int?)null });
    }

    /// <summary>Tries the rule out on past weather, together with the other rules that are not switched off. Nothing is stored and nothing moves.</summary>
    public async Task<IActionResult> OnPostReviewAsync(int? id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        if (Check() is not { } spec) return Page();
        if (spec.IsClimate) return Page();
        var places = await db.Places.AsNoTracking().ToDictionaryAsync(p => p.Id, ct);
        if (places.Count == 0)
        {
            ReviewProblem = "Es gibt noch keinen Ort. Ohne ihn weiß nsgHomeControl nicht, welches Wetter gilt.";
            return Page();
        }

        var tried = new HomeRule(Rule?.Id ?? 0, Input.Name!.Trim(), Input.Level, RuleMode.Active, spec);
        var others = (await db.Rules.AsNoTracking().OrderBy(r => r.Rank).ThenBy(r => r.Id).ToListAsync(ct)).Select(r => r.Read()).ToList();
        var rules = others.Select(r => r.Id == tried.Id ? tried : r).Where(r => r.Mode != RuleMode.Off).ToList();
        if (Rule is null) rules.Add(tried);
        ReviewDays = RuleReview.Days(Span, DateOnly.FromDateTime(DateTime.Now));

        var notes = new List<string>();
        var reviews = new List<DeviceReview>();
        try
        {
            foreach (var device in Devices.OrderBy(d => d.Name))
            {
                var can = HomeJson.Read<DeviceFeatures>(device.Features);
                var seen = RuleHost.DeviceOf(device, can, new DeviceState(), null);
                if (!can.UpDown && !can.Position || !tried.Covers(seen)) continue;
                if (RuleHost.SkyFor(device, places) is not { } place)
                {
                    notes.Add($"{device.Name} fehlt hier: Ohne Raum weiß nsgHomeControl bei mehreren Orten nicht, welches Wetter gilt.");
                    continue;
                }

                var hours = await past.ReadAsync(place, ReviewDays.From, ReviewDays.To, ct);
                reviews.Add(RuleReview.Run(seen, rules, hours, place.Latitude, place.Longitude, TimeZoneInfo.Local));
            }
        }
        catch (CloudException ex)
        {
            ReviewProblem = ex.Message + " Bitte versuch es später noch einmal.";
            return Page();
        }

        if (reviews.Count == 0 && notes.Count == 0) ReviewProblem = "Die Regel gilt gerade für kein Gerät, das nsgHomeControl fahren kann.";
        if (spec.When.Any(c => c.Kind == ConditionKind.Indoor)) notes.Add("Wie warm es früher im Raum war, weiß nsgHomeControl nicht. Der Rückblick rechnet so, als wäre diese Bedingung immer erfüllt gewesen.");
        notes.AddRange(RuleWords.Gaps([.. rules.Select(r => r with { Mode = RuleMode.Active })], Devices, places.Count).Where(g => !g.StartsWith("Die Regel", StringComparison.Ordinal)));
        (Reviews, ReviewNotes) = (reviews, notes);
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync(int? id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct) || Rule is null) return NotFound();
        db.Rules.Remove(Rule);
        await db.SaveChangesAsync(ct);
        state.Signal();
        TempData["Message"] = $"„{Rule.Name}“ ist gelöscht.";
        return RedirectToPage("Index", new { id = (int?)null });
    }

    private RuleSpec? Check()
    {
        var spec = Input.Read(out var problems);
        foreach (var problem in problems) ModelState.AddModelError("", problem);
        return ModelState.IsValid ? spec : null;
    }

    private async Task<bool> LoadAsync(int? id, CancellationToken ct)
    {
        Devices = await db.Devices.AsNoTracking().Include(d => d.Room).Include(d => d.Groups).Where(d => !d.Gone).ToListAsync(ct);
        Groups = await db.Groups.AsNoTracking().OrderBy(g => g.Name).ToListAsync(ct);
        if (id is null) return true;
        Rule = await db.Rules.FirstOrDefaultAsync(r => r.Id == id, ct);
        return Rule is not null;
    }
}
