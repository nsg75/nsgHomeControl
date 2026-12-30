using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Infrastructure;

namespace NsgHomeControl.Web.Pages;

/// <summary>What happened when and why, the newest first. Who it was, only administrators see.</summary>
public sealed class HistoryModel(AppDbContext db) : PageModel
{
    private const int PageSize = 50;

    [BindProperty(SupportsGet = true)] public int? Device { get; set; }
    [BindProperty(SupportsGet = true)] public EntrySource? Source { get; set; }
    [BindProperty(SupportsGet = true)] public DateOnly? Day { get; set; }
    /// <summary>The last line of the page before: older ones follow.</summary>
    [BindProperty(SupportsGet = true)] public int? Before { get; set; }

    public List<Entry> Entries { get; private set; } = [];
    public List<Device> Devices { get; private set; } = [];
    public int KeepDays { get; private set; } = 90;
    public bool HasMore { get; private set; }
    public bool Filtered => Device is not null || Source is not null || Day is not null;
    public bool ShowPersons => User.IsInRole(Roles.Admin);

    public async Task OnGetAsync(CancellationToken ct)
    {
        // A value nobody can read filters nothing.
        ModelState.Clear();
        KeepDays = await db.Settings.Where(s => s.Id == 1).Select(s => (int?)s.KeepDays).FirstOrDefaultAsync(ct) ?? 90;
        Devices = [.. (await db.Devices.AsNoTracking().ToListAsync(ct)).OrderBy(d => d.Name, StringComparer.Create(Ui.De, true))];

        var query = db.Entries.AsNoTracking();
        if (Device is { } device) query = query.Where(e => e.DeviceId == device);
        if (Source is { } source) query = query.Where(e => e.Source == source);
        if (Day is { } day)
        {
            // A day of the people in the house, not one of UTC.
            var from = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
            var to = day.AddDays(1).ToDateTime(TimeOnly.MinValue, DateTimeKind.Local).ToUniversalTime();
            query = query.Where(e => e.AtUtc >= from && e.AtUtc < to);
        }

        if (Before is { } before) query = query.Where(e => e.Id < before);
        Entries = await query.OrderByDescending(e => e.Id).Take(PageSize + 1).ToListAsync(ct);
        HasMore = Entries.Count > PageSize;
        if (HasMore) Entries.RemoveAt(PageSize);
        if (!ShowPersons) foreach (var entry in Entries) entry.Person = null;
    }
}
