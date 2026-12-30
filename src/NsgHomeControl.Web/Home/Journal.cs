using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Web.Data;

namespace NsgHomeControl.Web.Home;

/// <summary>Who or what is behind a command.</summary>
public sealed record Origin(EntrySource Source, string? Person = null, string? Rule = null, string? Reason = null)
{
    public static Origin Of(string? person) => new(EntrySource.App, person);
}

/// <summary>Writes the history. Every call stands for itself (its own scope), since the runners live longer than a request.</summary>
public sealed class Journal(IServiceScopeFactory scopes)
{
    /// <summary>An order that goes out: one line per device. An order still running for such a device is over with it.</summary>
    public Task SentAsync(string orderId, IReadOnlyList<Device> devices, string text, Origin origin, CancellationToken ct) => WithAsync(async db =>
    {
        var ids = devices.Select(d => (int?)d.Id).ToList();
        await db.Entries.Where(e => e.Outcome == EntryOutcome.Sent && ids.Contains(e.DeviceId)).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Outcome, EntryOutcome.Replaced).SetProperty(e => e.EndedUtc, DateTime.UtcNow), ct);
        db.Entries.AddRange(devices.Select(d => new Entry
        {
            DeviceId = d.Id, Subject = d.Name, Source = origin.Source, Person = origin.Person, Rule = origin.Rule, Reason = origin.Reason, Text = text,
            Outcome = EntryOutcome.Sent, OrderId = orderId,
        }));
        await db.SaveChangesAsync(ct);
    });

    public Task EndedAsync(string orderId, EntryOutcome outcome, string? detail) => WithAsync(db =>
        db.Entries.Where(e => e.OrderId == orderId && e.Outcome == EntryOutcome.Sent).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Outcome, outcome).SetProperty(e => e.Detail, detail).SetProperty(e => e.EndedUtc, DateTime.UtcNow)));

    /// <summary>Orders nobody will answer any more: of one system whose connection broke, or of all after a restart.</summary>
    public Task ForgottenAsync(int? systemId, string detail) => WithAsync(db =>
        db.Entries.Where(e => e.Outcome == EntryOutcome.Sent && (systemId == null || e.Device!.SystemId == systemId)).ExecuteUpdateAsync(s => s
            .SetProperty(e => e.Outcome, EntryOutcome.Unknown).SetProperty(e => e.Detail, detail).SetProperty(e => e.EndedUtc, DateTime.UtcNow)));

    /// <summary>Somebody operated the device without nsgHomeControl; answers the line, so a change that goes on can be added to it.</summary>
    public async Task<int> OutsideAsync(int? entryId, Device device, string text)
    {
        var id = 0;
        await WithAsync(async db =>
        {
            var entry = entryId is { } known ? await db.Entries.FirstOrDefaultAsync(e => e.Id == known) : null;
            if (entry is null)
            {
                entry = new Entry { DeviceId = device.Id, Subject = device.Name, Source = EntrySource.Outside, Outcome = EntryOutcome.Note };
                db.Entries.Add(entry);
            }

            entry.Text = text;
            await db.SaveChangesAsync();
            id = entry.Id;
        });
        return id;
    }

    public Task NoteAsync(string subject, string text, EntryOutcome outcome, string? detail = null) => WithAsync(db =>
    {
        db.Entries.Add(new Entry { Subject = subject, Source = EntrySource.System, Text = text, Outcome = outcome, Detail = detail });
        return db.SaveChangesAsync();
    });

    /// <summary>What a rule would have done, or something else worth knowing about a device.</summary>
    public Task NoteAsync(Device device, Origin origin, string text, EntryOutcome outcome) => WithAsync(db =>
    {
        db.Entries.Add(new Entry
        {
            DeviceId = device.Id, Subject = device.Name, Source = origin.Source, Person = origin.Person, Rule = origin.Rule, Reason = origin.Reason, Text = text, Outcome = outcome,
        });
        return db.SaveChangesAsync();
    });

    /// <summary>Somebody paused the rules or let them go on.</summary>
    public Task AutomationAsync(string text, string? person) => WithAsync(db =>
    {
        db.Entries.Add(new Entry { Subject = "Automatik", Source = EntrySource.App, Person = person, Text = text, Outcome = EntryOutcome.Note });
        return db.SaveChangesAsync();
    });

    /// <summary>Deletes what is older than the settings allow, and sign-ins that are over.</summary>
    public async Task<int> CleanAsync(CancellationToken ct)
    {
        var deleted = 0;
        await WithAsync(async db =>
        {
            var days = await db.Settings.Where(s => s.Id == 1).Select(s => (int?)s.KeepDays).FirstOrDefaultAsync(ct) ?? 90;
            deleted = await db.Entries.Where(e => e.AtUtc < DateTime.UtcNow.AddDays(-days)).ExecuteDeleteAsync(ct);
            await db.Sessions.Where(s => s.ExpiresUtc < DateTime.UtcNow.AddDays(-7)).ExecuteDeleteAsync(ct);
        });
        return deleted;
    }

    private async Task WithAsync(Func<AppDbContext, Task> work)
    {
        await using var scope = scopes.CreateAsyncScope();
        await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }
}
