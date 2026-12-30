using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Services;

namespace NsgHomeControl.Web.Home;

/// <summary>How long to wait after a failure. The clouds are unofficial guests' entrances: whoever keeps knocking is locked out.</summary>
public static class RetryPlan
{
    public static TimeSpan After(CloudFailure failure, int attempt)
    {
        int[] minutes = failure switch
        {
            CloudFailure.Rejected => [10, 20, 40, 60],
            CloudFailure.Unexpected => [5, 15, 30, 60],
            _ => [1, 2, 5, 10, 15],
        };
        return TimeSpan.FromMinutes(minutes[Math.Min(attempt, minutes.Length - 1)]);
    }
}

/// <summary>
/// Keeps one system connected: signs in, brings the list of devices up to date, takes in what the system says, sends orders and starts again
/// after an outage. Each system has its own, so one that fails does not touch the others.
/// </summary>
public sealed class SystemRunner(int systemId, IReadOnlyList<ConnectorType> types, IServiceScopeFactory scopes, SystemStore store, HomeState state,
    Journal journal, IHttpClientFactory http, ILogger logger, Func<CloudFailure, int, TimeSpan> retry)
{
    /// <summary>Changes this soon after an own order still belong to it.</summary>
    private static readonly TimeSpan Echo = TimeSpan.FromSeconds(15);

    private static readonly TimeSpan SendLimit = TimeSpan.FromSeconds(25);

    /// <summary>A hand at the wall switch causes several reports: within this time they are one line of the history.</summary>
    private static readonly TimeSpan SameHand = TimeSpan.FromSeconds(90);

    private readonly SemaphoreSlim _sending = new(1, 1);
    private readonly Dictionary<int, DateTime> _echoUntil = [];
    private readonly Dictionary<int, (int EntryId, DeviceState Before, DateTime At)> _outside = [];
    private Dictionary<string, Device> _devices = [];
    private volatile IConnector? _connector;
    private string _name = "";

    public async Task RunAsync(CancellationToken ct)
    {
        var attempt = 0;
        var outage = false;
        while (!ct.IsCancellationRequested)
        {
            CloudException failure;
            DateTime? connected = null;
            try
            {
                if (await LoadAsync(ct) is not var (system, type)) return;
                _name = system.Name;
                if (!store.IsComplete(system, type)) throw new CloudException(CloudFailure.BadCredentials, "Die Zugangsdaten fehlen. Bitte trag sie neu ein.");

                state.Set(systemId, new SystemStatus(SystemPhase.Connecting, null, DateTime.UtcNow));
                await using var connector = type.Create(new ConnectorContext(http.CreateClient(SystemHost.HttpClientName), store.Settings(system), store.Memory(systemId))
                {
                    // What a motor really says shows only here, when something is not displayed as it should be.
                    Trace = line => logger.LogInformation("System {Id}: {Line}", systemId, line),
                });
                await TakeInAsync(await connector.ConnectAsync(ct), first: true, ct);
                _connector = connector;
                connected = DateTime.UtcNow;
                state.Set(systemId, new SystemStatus(SystemPhase.Online, null, connected.Value));
                logger.LogInformation("System {Id} ({Type}) is connected, {Count} device(s)", systemId, type.Id, _devices.Count);
                if (outage) await journal.NoteAsync(_name, "Wieder verbunden", EntryOutcome.Note);
                outage = false;

                await foreach (var reading in connector.ReadAsync(ct)) await HandleAsync(reading, ct);
                failure = new CloudException(CloudFailure.Unavailable, "Die Verbindung wurde beendet.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (CloudException ex)
            {
                failure = ex;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "System {Id} failed unexpectedly", systemId);
                failure = new CloudException(CloudFailure.Unexpected, "In der Verbindung ist ein unerwarteter Fehler aufgetreten.", ex);
            }
            finally
            {
                _connector = null;
            }

            await journal.ForgottenAsync(systemId, "Die Verbindung brach ab, bevor eine Antwort kam.");
            foreach (var device in _devices.Values) state.End(device.Id, null, well: false);

            if (connected is { } since && DateTime.UtcNow - since > TimeSpan.FromMinutes(5)) attempt = 0;
            logger.LogWarning("System {Id} is not connected ({Failure}, attempt {Attempt}): {Message}", systemId, failure.Failure, attempt + 1, failure.Message);

            if (failure.Failure == CloudFailure.BadCredentials)
            {
                // Another try could lock the account.
                state.Set(systemId, new SystemStatus(SystemPhase.Refused, failure.Message, DateTime.UtcNow));
                await journal.NoteAsync(_name, "Anmeldung abgelehnt", EntryOutcome.Problem, failure.Message);
                return;
            }

            // A sign-in that ran out is renewed at once, but only once in a row.
            var pause = failure.Failure == CloudFailure.SignedOut && attempt == 0 ? TimeSpan.Zero : retry(failure.Failure, attempt);
            if (attempt > 0 && !outage)
            {
                outage = true;
                await journal.NoteAsync(_name, "Nicht erreichbar", EntryOutcome.Problem, failure.Message);
            }

            attempt++;
            state.Set(systemId, new SystemStatus(SystemPhase.Waiting, failure.Message, DateTime.UtcNow, DateTime.UtcNow + pause));
            try
            {
                await Task.Delay(pause, ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    /// <summary>The device in the words of its system; null while that is not connected.</summary>
    public RawDevice? Raw(string deviceKey) => _connector?.Raw(deviceKey);

    /// <summary>Sends a command to devices of this system; answers what went wrong, or null.</summary>
    public async Task<string?> SendAsync(IReadOnlyList<Device> devices, DeviceCommand command, Origin origin, CancellationToken ct)
    {
        await _sending.WaitAsync(ct);
        try
        {
            if (_connector is not { } connector) return $"{_name} ist gerade nicht verbunden. Der Befehl wurde nicht gesendet.";
            // Slats alone always go to a single device; a scene or a rule names the height as well.
            if (devices.Count == 1 && Assumption.OnTheWay(state.Device(devices[0].Id), ref command) is { } busy) return busy;
            var order = new Order(Guid.NewGuid().ToString("N"), [.. devices.Select(d => new DeviceOrder(d.Key, command))]);
            // First written down, then sent: the answer may come at once.
            await journal.SentAsync(order.Id, devices, Words.Of(command), origin, ct);
            foreach (var device in devices)
            {
                var before = state.Device(device.Id)?.State;
                state.Begin(device.Id, order.Id, command);
                if (state.Device(device.Id)?.State is { } now && now != before) await KeepAsync(device.Id, now, reported: false, CancellationToken.None);
            }

            try
            {
                // Once it is on its way it goes on, also when the page that asked is closed.
                using var limit = new CancellationTokenSource(SendLimit);
                await connector.ExecuteAsync(order, limit.Token);
                return null;
            }
            catch (Exception ex) when (ex is CloudException or OperationCanceledException or ObjectDisposedException)
            {
                var unsure = ex is not CloudException { Failure: not CloudFailure.Unavailable };
                var message = ex is CloudException ? ex.Message : $"{_name} antwortet nicht.";
                if (unsure) message += " Ob der Befehl ankam, zeigt gleich der Zustand.";
                // This one moved nothing, as far as anybody knows.
                await EndAsync(order.Id, unsure ? EntryOutcome.Unknown : EntryOutcome.Failed, message, null);
                return message;
            }
        }
        finally
        {
            _sending.Release();
        }
    }

    private async Task<(HomeSystem, ConnectorType)?> LoadAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var system = await db.Systems.AsNoTracking().FirstOrDefaultAsync(s => s.Id == systemId, ct);
        return system is not null && types.FirstOrDefault(t => t.Id == system.Type) is { } type ? (system, type) : null;
    }

    private async Task HandleAsync(Reading reading, CancellationToken ct)
    {
        switch (reading)
        {
            case StateReading r when _devices.TryGetValue(r.DeviceKey, out var device):
                await TakeInAsync(device, r.State, r.Available, observe: true, ct);
                break;
            case DevicesRead r:
                await TakeInAsync(r.Devices, first: false, ct);
                break;
            case OrderEnded r:
                // Taken but not confirmed: most likely it was carried out all the same.
                if (r.Problem is null || r.Unsure) await EndAsync(r.OrderId, r.Problem is null ? EntryOutcome.Done : EntryOutcome.Unknown, r.Problem, Assumption.After);
                else await EndAsync(r.OrderId, EntryOutcome.Failed, r.Problem, Assumption.Lost);
                break;
        }
    }

    private async Task EndAsync(string orderId, EntryOutcome outcome, string? detail, Func<DeviceState, DeviceCommand, DeviceState>? then)
    {
        foreach (var device in _devices.Values.Where(d => state.Device(d.Id)?.OrderId == orderId))
        {
            lock (_echoUntil) _echoUntil[device.Id] = DateTime.UtcNow + Echo;
            var before = state.Device(device.Id)?.State;
            state.End(device.Id, orderId, outcome == EntryOutcome.Done, then);
            if (state.Device(device.Id)?.State is { } now && now != before) await KeepAsync(device.Id, now, reported: false, CancellationToken.None);
        }

        await journal.EndedAsync(orderId, outcome, detail);
    }

    /// <summary>Brings the list of devices up to date. What the administrator entered stays; a device that is gone stays too, marked.</summary>
    private async Task TakeInAsync(IReadOnlyList<FoundDevice> found, bool first, CancellationToken ct)
    {
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var known = await db.Devices.Where(d => d.SystemId == systemId).ToListAsync(ct);
            foreach (var f in found)
            {
                var device = known.FirstOrDefault(d => d.Key == f.Key);
                if (device is null)
                {
                    device = new Device { SystemId = systemId, Key = f.Key };
                    db.Devices.Add(device);
                    known.Add(device);
                }

                (device.VendorName, device.VendorKind, device.VendorType, device.Features, device.Gone) = (f.Name, f.Kind, f.VendorType, HomeJson.Write(f.Features), false);
            }

            foreach (var device in known.Where(d => found.All(f => f.Key != d.Key)))
            {
                device.Gone = true;
                state.Update(device.Id, d => d with { Available = false });
            }

            await db.SaveChangesAsync(ct);
            _devices = known.ToDictionary(d => d.Key);
        }

        foreach (var f in found) await TakeInAsync(_devices[f.Key], f.State, f.Available, observe: !first, ct);
    }

    private async Task TakeInAsync(Device device, DeviceState now, bool available, bool observe, CancellationToken ct)
    {
        var (old, live) = state.Report(device.Id, now, available);
        if (observe && old is { OrderId: null } && !IsEcho(device.Id)) await ObserveAsync(device, old.State, live.State);
        if (old is null || old.State != live.State) await KeepAsync(device.Id, live.State, reported: true, ct);
    }

    /// <summary>Stores the state for the next start.</summary>
    private async Task KeepAsync(int deviceId, DeviceState now, bool reported, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var devices = scope.ServiceProvider.GetRequiredService<AppDbContext>().Devices.Where(d => d.Id == deviceId);
        var json = HomeJson.Write(now);
        if (reported) await devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.State, json).SetProperty(d => d.StateUtc, DateTime.UtcNow), ct);
        else await devices.ExecuteUpdateAsync(s => s.SetProperty(d => d.State, json), ct);
    }

    private bool IsEcho(int deviceId)
    {
        lock (_echoUntil) return _echoUntil.TryGetValue(deviceId, out var until) && DateTime.UtcNow < until;
    }

    /// <summary>A change nsgHomeControl did not ask for: somebody at the wall switch or in the vendor's app.</summary>
    private async Task ObserveAsync(Device device, DeviceState before, DeviceState now)
    {
        var goesOn = _outside.TryGetValue(device.Id, out var last) && DateTime.UtcNow - last.At < SameHand;
        if (Words.Change(before, now) is null || Words.Change(goesOn ? last.Before : before, now) is not { } text) return;
        // The name may have been changed since the list was read.
        var id = await journal.OutsideAsync(goesOn ? last.EntryId : null, await CurrentAsync(device), text);
        _outside[device.Id] = (id, goesOn ? last.Before : before, DateTime.UtcNow);
        state.Hand(device.Id);
    }

    private async Task<Device> CurrentAsync(Device device)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == device.Id) ?? device;
    }
}
