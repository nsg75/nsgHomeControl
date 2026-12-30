using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Connectors.Weather;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;

namespace NsgHomeControl.Web.Pages.Admin.Places;

/// <summary>Where a place is and which rooms it has. The coordinates are kept to about a kilometre: weather needs no more.</summary>
public sealed class EditModel(AppDbContext db, OpenMeteo openMeteo, WeatherHost weather, HomeState state) : PageModel
{
    [BindProperty] public string? Name { get; set; }
    [BindProperty] public double? Latitude { get; set; }
    [BindProperty] public double? Longitude { get; set; }
    [BindProperty] public string? Search { get; set; }

    public Place? Place { get; private set; }
    public IReadOnlyList<PlaceHit>? Hits { get; private set; }
    public string? SearchProblem { get; private set; }

    public async Task<IActionResult> OnGetAsync(int? id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        (Name, Latitude, Longitude) = (Place?.Name, Place?.Latitude, Place?.Longitude);
        return Page();
    }

    /// <summary>Looks the place up by its name; the hits are only offered, nothing is stored yet.</summary>
    public async Task<IActionResult> OnPostSearchAsync(int? id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        ModelState.Clear();
        if (string.IsNullOrWhiteSpace(Search) || Search.Trim().Length < 2)
        {
            SearchProblem = "Bitte gib mindestens zwei Buchstaben ein.";
            return Page();
        }

        try
        {
            Hits = await openMeteo.SearchAsync(Search.Trim(), ct);
        }
        catch (CloudException ex)
        {
            SearchProblem = ex.Message + " Du kannst die Koordinaten auch von Hand eintragen.";
        }

        return Page();
    }

    public async Task<IActionResult> OnPostAsync(int? id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct)) return NotFound();
        if (string.IsNullOrWhiteSpace(Name)) ModelState.AddModelError(nameof(Name), "Bitte gib einen Namen ein.");
        else if (Name.Trim().Length > 60) ModelState.AddModelError(nameof(Name), "Der Name darf höchstens 60 Zeichen haben.");
        // The warnings and the model are the DWD's.
        if (Latitude is not (>= 47 and <= 55.2) || Longitude is not (>= 5.8 and <= 15.1))
            ModelState.AddModelError(nameof(Latitude), "Die Koordinaten müssen in Deutschland liegen (Breite 47 bis 55, Länge 6 bis 15). Such den Ort über seinen Namen.");
        if (!ModelState.IsValid) return Page();

        var place = Place;
        if (place is null) db.Places.Add(place = new Place());
        (place.Name, place.Latitude, place.Longitude) = (Name!.Trim(), Math.Round(Latitude!.Value, 2), Math.Round(Longitude!.Value, 2));
        await db.SaveChangesAsync(ct);
        state.RemoveWeather(place.Id);
        var report = await weather.ReadAsync(place, ct);
        TempData["Message"] = $"{place.Name} ist gespeichert." + (report.Problems.Count > 0 ? " Das Wetter kommt nach, sobald die Dienste antworten." : "");
        // A new place needs its rooms next.
        return RedirectToPage(new { id = place.Id });
    }

    public async Task<IActionResult> OnPostDeleteAsync(int? id, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct) || Place is not { } place) return NotFound();
        db.Places.Remove(place);
        await db.SaveChangesAsync(ct);
        state.RemoveWeather(place.Id);
        TempData["Message"] = $"{place.Name} ist entfernt.";
        return RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostRoomAsync(int? id, int? room, string? roomName, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct) || Place is not { } place) return NotFound();
        var name = roomName?.Trim() ?? "";
        if (name.Length is 0 or > 40) TempData["Problem"] = "Der Name eines Raums hat 1 bis 40 Zeichen.";
        else if (place.Rooms.Any(r => r.Id != room && r.Name.Equals(name, StringComparison.CurrentCultureIgnoreCase))) TempData["Problem"] = $"Den Raum „{name}“ gibt es schon.";
        else
        {
            if (room is null) place.Rooms.Add(new Room { Name = name, Rank = place.Rooms.Select(r => r.Rank).DefaultIfEmpty().Max() + 1 });
            else if (place.Rooms.FirstOrDefault(r => r.Id == room) is { } known) known.Name = name;
            await db.SaveChangesAsync(ct);
            TempData["Message"] = $"Der Raum „{name}“ ist gespeichert.";
        }

        return RedirectToPage(new { id });
    }

    /// <summary>Puts a room before the one above it.</summary>
    public async Task<IActionResult> OnPostRoomUpAsync(int? id, int room, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct) || Place is not { } place) return NotFound();
        var rooms = place.Rooms.InOrder().ToList();
        var at = rooms.FindIndex(r => r.Id == room);
        if (at > 0) (rooms[at - 1], rooms[at]) = (rooms[at], rooms[at - 1]);
        for (var i = 0; i < rooms.Count; i++) rooms[i].Rank = i + 1;
        await db.SaveChangesAsync(ct);
        return RedirectToPage(new { id });
    }

    public async Task<IActionResult> OnPostDeleteRoomAsync(int? id, int room, CancellationToken ct)
    {
        if (!await LoadAsync(id, ct) || Place is not { } place) return NotFound();
        if (place.Rooms.FirstOrDefault(r => r.Id == room) is { } known)
        {
            db.Rooms.Remove(known);
            await db.SaveChangesAsync(ct);
            TempData["Message"] = $"Der Raum „{known.Name}“ ist entfernt.";
        }

        return RedirectToPage(new { id });
    }

    private async Task<bool> LoadAsync(int? id, CancellationToken ct)
    {
        if (id is null) return true;
        Place = await db.Places.Include(p => p.Rooms).FirstOrDefaultAsync(p => p.Id == id, ct);
        return Place is not null;
    }
}
