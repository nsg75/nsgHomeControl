using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Services;

namespace NsgHomeControl.Web.Home;

/// <summary>Runs a <see cref="SystemRunner"/> for every system and passes commands on to the right one.</summary>
public sealed class SystemHost(IReadOnlyList<ConnectorType> types, IServiceScopeFactory scopes, SystemStore store, HomeState state, Journal journal,
    IHttpClientFactory http, ILogger<SystemHost> logger, Func<CloudFailure, int, TimeSpan> retry) : IHostedService
{
    public const string HttpClientName = "cloud";

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<int, (SystemRunner Runner, Task Task, CancellationTokenSource Stop)> _running = [];

    public IReadOnlyList<ConnectorType> Types => types;

    public async Task StartAsync(CancellationToken ct)
    {
        await journal.ForgottenAsync(null, "nsgHomeControl wurde neu gestartet, bevor eine Antwort kam.");
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        foreach (var device in await db.Devices.AsNoTracking().ToListAsync(ct))
            state.Set(device.Id, new LiveDevice(HomeJson.Read<DeviceState>(device.State), !device.Gone, device.StateUtc, null));
        foreach (var id in await db.Systems.Select(s => s.Id).ToListAsync(ct)) await RestartAsync(id);
    }

    public async Task StopAsync(CancellationToken ct)
    {
        List<int> ids;
        lock (_running) ids = [.. _running.Keys];
        await Task.WhenAll(ids.Select(StopSystemAsync));
    }

    /// <summary>Connects a system anew: after its credentials changed, or because somebody does not want to wait for the next try.</summary>
    public async Task RestartAsync(int systemId)
    {
        await StopSystemAsync(systemId);
        await _gate.WaitAsync();
        try
        {
            var stop = new CancellationTokenSource();
            var runner = new SystemRunner(systemId, types, scopes, store, state, journal, http, logger, retry);
            var task = Task.Run(() => RunAsync(runner, systemId, stop.Token), CancellationToken.None);
            lock (_running) _running[systemId] = (runner, task, stop);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopSystemAsync(int systemId)
    {
        await _gate.WaitAsync();
        try
        {
            (SystemRunner, Task Task, CancellationTokenSource Stop) running;
            lock (_running)
            {
                if (!_running.Remove(systemId, out running)) return;
            }

            await running.Stop.CancelAsync();
            // It says goodbye to its cloud, but nobody waits long for that.
            await Task.WhenAny(running.Task, Task.Delay(TimeSpan.FromSeconds(5)));
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Sends one command to one or several devices; answers what went wrong, or null. Devices of one system go out in one order.</summary>
    public async Task<string?> SendAsync(IReadOnlyCollection<int> deviceIds, DeviceCommand command, Origin origin, CancellationToken ct)
    {
        List<Device> devices;
        await using (var scope = scopes.CreateAsyncScope())
        {
            devices = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Devices.AsNoTracking()
                .Where(d => deviceIds.Contains(d.Id) && !d.Gone).ToListAsync(ct);
        }

        if (devices.Count == 0) return "Dieses Gerät gibt es nicht mehr.";
        foreach (var device in devices)
        {
            if (command.Problem(HomeJson.Read<DeviceFeatures>(device.Features)) is { } problem) return $"{device.Name}: {problem}";
        }

        if (origin.Source is EntrySource.App or EntrySource.Scene && !command.IsSetting) foreach (var device in devices) state.Hand(device.Id);

        var problems = await Task.WhenAll(devices.GroupBy(d => d.SystemId).Select(group =>
        {
            SystemRunner? runner;
            lock (_running) runner = _running.TryGetValue(group.Key, out var running) ? running.Runner : null;
            return runner?.SendAsync([.. group], command, origin, ct) ?? Task.FromResult<string?>("Das System ist nicht eingerichtet.");
        }));
        return problems.OfType<string>().Distinct().ToList() is { Count: > 0 } found ? string.Join(" ", found) : null;
    }

    /// <summary>What the system itself says about a device; null while it is not connected or says nothing.</summary>
    public RawDevice? Raw(Device device)
    {
        lock (_running) return _running.TryGetValue(device.SystemId, out var running) ? running.Runner.Raw(device.Key) : null;
    }

    private async Task RunAsync(SystemRunner runner, int systemId, CancellationToken ct)
    {
        try
        {
            await runner.RunAsync(ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "The connection of system {Id} stopped", systemId);
            state.Set(systemId, new SystemStatus(SystemPhase.Waiting, "Die Verbindung ist unerwartet stehen geblieben. Bitte verbinde das System neu.", DateTime.UtcNow));
        }
    }
}
