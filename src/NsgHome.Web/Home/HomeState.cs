using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using NsgHome.Connectors;
using NsgHome.Connectors.Weather;

namespace NsgHome.Web.Home;

/// <summary>What is known about a device right now.</summary>
/// <param name="AtUtc">When it last said something.</param>
/// <param name="OrderId">The order it is working on.</param>
public sealed record LiveDevice(DeviceState State, bool Available, DateTime? AtUtc, string? OrderId);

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

    public LiveDevice? Device(int id) => _devices.GetValueOrDefault(id);
    public SystemStatus? System(int id) => _systems.GetValueOrDefault(id);
    public WeatherReport? Weather(int placeId) => _weather.GetValueOrDefault(placeId);

    public void Set(int deviceId, LiveDevice device) => _devices[deviceId] = device;

    /// <summary>
    /// Takes over what a device reports and answers what was known before. The order it is working on stays, also when that is being sent at
    /// this very moment.
    /// </summary>
    public LiveDevice? Report(int deviceId, DeviceState now, bool available)
    {
        LiveDevice? before = null;
        _devices.AddOrUpdate(deviceId, _ =>
        {
            before = null;
            return new LiveDevice(now, available, DateTime.UtcNow, null);
        }, (_, old) =>
        {
            before = old;
            return old with { State = now, Available = available, AtUtc = DateTime.UtcNow };
        });
        return before;
    }

    public void Set(int systemId, SystemStatus status) => _systems[systemId] = status;
    public void Set(int placeId, WeatherReport report) => _weather[placeId] = report;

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
    public static T Read<T>(string json) where T : new()
    {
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
