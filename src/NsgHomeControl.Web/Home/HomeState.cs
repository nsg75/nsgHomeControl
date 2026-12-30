using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using NsgHomeControl.Connectors;
using NsgHomeControl.Connectors.Weather;

namespace NsgHomeControl.Web.Home;

/// <summary>What is known about a device right now.</summary>
/// <param name="AtUtc">When it last said something.</param>
/// <param name="OrderId">The order it is working on.</param>
public sealed record LiveDevice(DeviceState State, bool Available, DateTime? AtUtc, string? OrderId)
{
    /// <summary>When its last order was over, and whether it was carried out.</summary>
    public (DateTime AtUtc, bool Well)? Ended { get; init; }

    /// <summary>What the order it is working on wants of it.</summary>
    public DeviceCommand? Command { get; init; }

    /// <summary>What it was still doing when that order came. If the order never goes out, nobody knows how far that got.</summary>
    public DeviceCommand? Overtaken { get; init; }
}

/// <summary>What the rules want of a device, in words for the overview.</summary>
/// <param name="Observed">What the rules that only observe would do; null when that is the same or there are none.</param>
/// <param name="Protected">Why it must stay up; null when it may be operated.</param>
/// <param name="Locked">Nothing may move it at all.</param>
/// <param name="ByHand">The rules wait because somebody operated it.</param>
public sealed record DeviceRules(string? Why, string? Observed, string? Protected, bool Locked, bool ByHand);

public enum SystemPhase
{
    Connecting,
    Online,
    /// <summary>Not reachable; the next try is planned.</summary>
    Waiting,
    /// <summary>The credentials are wrong: nothing is tried until they are changed.</summary>
    Refused,
}

public sealed record SystemStatus(SystemPhase Phase, string? Message, DateTime SinceUtc, DateTime? NextTryUtc = null);

/// <summary>The present, in memory: states, connections and weather. The pages read it, the runners write it.</summary>
public sealed class HomeState
{
    private readonly ConcurrentDictionary<int, LiveDevice> _devices = new();
    private readonly ConcurrentDictionary<int, SystemStatus> _systems = new();
    private readonly ConcurrentDictionary<int, WeatherReport> _weather = new();
    private readonly ConcurrentDictionary<int, DateTime> _hands = new();
    private readonly Channel<bool> _changed = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    private volatile IReadOnlyDictionary<int, DeviceRules> _rules = new Dictionary<int, DeviceRules>();

    public LiveDevice? Device(int id) => _devices.GetValueOrDefault(id);
    public SystemStatus? System(int id) => _systems.GetValueOrDefault(id);
    public WeatherReport? Weather(int placeId) => _weather.GetValueOrDefault(placeId);
    public DeviceRules? Rules(int deviceId) => _rules.GetValueOrDefault(deviceId);

    /// <summary>How many devices protection holds up right now.</summary>
    public int Protected => _rules.Values.Count(r => r is { Protected: not null, Locked: false });

    public void Set(IReadOnlyDictionary<int, DeviceRules> rules) => _rules = rules;

    /// <summary>Something the rules may care about is different now.</summary>
    public void Signal() => _changed.Writer.TryWrite(true);

    /// <summary>Waits for a <see cref="Signal"/>, but no longer than <paramref name="limit"/>.</summary>
    public async Task ChangedAsync(TimeSpan limit, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(limit);
        try
        {
            await _changed.Reader.ReadAsync(wait.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            // Nothing has changed; the time alone goes on.
        }
    }

    /// <summary>A person operated the device: here, at the wall switch or in the vendor's app.</summary>
    public void Hand(int deviceId)
    {
        _hands[deviceId] = DateTime.UtcNow;
        Signal();
    }

    /// <summary>Hands over who was operated since the last time.</summary>
    public IReadOnlyDictionary<int, DateTime> TakeHands()
    {
        var taken = new Dictionary<int, DateTime>();
        foreach (var id in _hands.Keys) if (_hands.TryRemove(id, out var at)) taken[id] = at;
        return taken;
    }

    public void Set(int deviceId, LiveDevice device) => _devices[deviceId] = device;

    /// <summary>
    /// Takes over what a device reports and answers what was known before and what is known now. The order it is working on stays, also when that
    /// is being sent at this very moment.
    /// </summary>
    public (LiveDevice? Before, LiveDevice Now) Report(int deviceId, DeviceState state, bool available)
    {
        LiveDevice? before = null;
        var now = _devices.AddOrUpdate(deviceId, _ =>
        {
            before = null;
            return new LiveDevice(state, available, DateTime.UtcNow, null);
        }, (_, old) =>
        {
            before = old;
            return old with { State = Assumption.Keep(old.State, state), Available = available, AtUtc = DateTime.UtcNow };
        });
        if (before?.State != now.State || before.Available != available) Signal();
        return (before, now);
    }

    /// <summary>An order goes out to the device; one that was still running is over with it.</summary>
    public void Begin(int deviceId, string orderId, DeviceCommand command)
        => Update(deviceId, d => d with
        {
            OrderId = orderId, Command = command, Overtaken = d.OrderId is null ? null : d.Command,
            State = d is { OrderId: not null, Command: { } running } ? Assumption.BrokenOff(d.State, running, command) : d.State,
        });

    public void Set(int systemId, SystemStatus status)
    {
        _systems[systemId] = status;
        Signal();
    }

    public void Set(int placeId, WeatherReport report)
    {
        _weather[placeId] = report;
        Signal();
    }

    /// <summary>The order a device worked on is over.</summary>
    /// <param name="then">What that means for its state; null when the order did not go out.</param>
    public void End(int deviceId, string? orderId, bool well, Func<DeviceState, DeviceCommand, DeviceState>? then = null)
    {
        Update(deviceId, d => d.OrderId is null || orderId is not null && d.OrderId != orderId ? d : d with
        {
            OrderId = null, Command = null, Overtaken = null, Ended = (DateTime.UtcNow, well),
            State = then is null ? d.Overtaken is { } overtaken ? Assumption.Lost(d.State, overtaken) : d.State : d.Command is { } command ? then(d.State, command) : d.State,
        });
        Signal();
    }

    /// <summary>Changes what is known about a device, if anything is.</summary>
    public void Update(int deviceId, Func<LiveDevice, LiveDevice> change)
    {
        while (_devices.TryGetValue(deviceId, out var old) && !_devices.TryUpdate(deviceId, change(old), old)) { }
    }

    public void RemoveSystem(int id) => _systems.TryRemove(id, out _);
    public void RemoveDevice(int id) => _devices.TryRemove(id, out _);
    public void RemoveWeather(int placeId) => _weather.TryRemove(placeId, out _);
}

/// <summary>States and features as JSON, in the database and for the page: enums by name, nothing that is not known.</summary>
public static class HomeJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter() },
    };

    public static string Write<T>(T value) => JsonSerializer.Serialize(value, Options);

    /// <summary>Reads what an earlier version wrote; what cannot be read counts as nothing known.</summary>
    public static T Read<T>(string? json) where T : new()
    {
        if (string.IsNullOrEmpty(json)) return new T();
        try
        {
            return JsonSerializer.Deserialize<T>(json, Options) ?? new T();
        }
        catch (JsonException)
        {
            return new T();
        }
    }
}
