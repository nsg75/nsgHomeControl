using System.Runtime.CompilerServices;

namespace NsgHome.Connectors.Demo;

/// <summary>
/// A home that is not there: two blinds, a shutter and an air conditioner that behave like real ones, slowly and with an answer. To try the
/// app and to develop it without anything moving at home.
/// </summary>
/// <param name="step">How often the simulation goes on; a blind moves five percent per step.</param>
public sealed class DemoConnector(TimeSpan? step = null) : IConnector
{
    public static readonly ConnectorType Type = new("demo", "Demo", "play", "Erfundene Geräte zum Ausprobieren. Zu Hause bewegt sich nichts.",
        "Das Demo-System braucht keine Zugangsdaten.", [], _ => new DemoConnector());

    private const int Speed = 5;

    private static readonly DeviceFeatures Blind = new() { UpDown = true, Position = true, Stop = true, Slats = true };
    private static readonly DeviceFeatures Shutter = new() { UpDown = true, Position = true, Stop = true };
    private static readonly DeviceFeatures Air = new()
    {
        Power = true,
        Modes = Enum.GetValues<AcMode>(),
        Target = new TemperatureRange(17, 30),
        Fans = Enum.GetValues<FanLevel>(),
        AirFlows = [AirFlow.Still, AirFlow.Vertical, AirFlow.Horizontal, AirFlow.Both],
    };

    private sealed class Thing(FoundDevice device)
    {
        public FoundDevice Device { get; } = device;
        public DeviceState State { get; set; } = device.State;
        public DeviceCommand? Goal { get; set; }
        public string? OrderId { get; set; }
    }

    private readonly TimeSpan _step = step ?? TimeSpan.FromMilliseconds(700);
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _wake = new(0);
    private readonly List<Reading> _ready = [];
    private readonly Dictionary<string, Thing> _things = new[]
    {
        new FoundDevice("demo-1", "Jalousie Wohnzimmer", DeviceKind.Blind, "Demo", Blind, new DeviceState { Position = 0, Slats = 0 }, true),
        new FoundDevice("demo-2", "Jalousie Küche", DeviceKind.Blind, "Demo", Blind, new DeviceState { Position = 100, Slats = 50 }, true),
        new FoundDevice("demo-3", "Rollladen Schlafzimmer", DeviceKind.Shutter, "Demo", Shutter, new DeviceState { Position = 40 }, true),
        new FoundDevice("demo-4", "Klimaanlage Schlafzimmer", DeviceKind.AirConditioner, "Demo", Air,
            new DeviceState { On = false, Mode = AcMode.Cool, Target = 22, Fan = FanLevel.Auto, Air = AirFlow.Still, Indoor = 24, Outdoor = 27 }, true),
    }.ToDictionary(d => d.Key, d => new Thing(d));

    public Task<IReadOnlyList<FoundDevice>> ConnectAsync(CancellationToken ct)
        => Task.FromResult<IReadOnlyList<FoundDevice>>([.. _things.Values.Select(t => t.Device with { State = t.State })]);

    public async IAsyncEnumerable<Reading> ReadAsync([EnumeratorCancellation] CancellationToken ct)
    {
        while (true)
        {
            bool idle;
            lock (_gate) idle = _ready.Count == 0 && _things.Values.All(t => t.Goal is null);
            if (idle) await _wake.WaitAsync(ct);
            else await Task.Delay(_step, ct);

            List<Reading> readings;
            lock (_gate)
            {
                readings = [.. _ready];
                _ready.Clear();
                foreach (var thing in _things.Values.Where(t => t.Goal is not null)) Move(thing, readings);
            }

            foreach (var reading in readings) yield return reading;
        }
    }

    public Task ExecuteAsync(Order order, CancellationToken ct)
    {
        lock (_gate)
        {
            foreach (var (key, command) in order.Devices)
            {
                var thing = _things[key];
                if (thing.OrderId is { } old && old != order.Id) _ready.Add(new OrderEnded(old, "Abgebrochen, weil ein anderer Befehl dazwischenkam."));
                (thing.Goal, thing.OrderId) = (command, order.Id);
            }
        }

        _wake.Release();
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    /// <summary>One step towards what the device was told; the last one ends the order.</summary>
    private void Move(Thing thing, List<Reading> readings)
    {
        var (goal, now) = (thing.Goal!, thing.State);
        var position = goal.Position is { } to && now.Position is { } from ? from + Math.Clamp(to - from, -Speed, Speed) : now.Position;
        var arrived = goal.Stop || goal.Position is null || position == goal.Position;
        thing.State = now with
        {
            Position = position,
            // On the way down the slats hang closed; they turn when the blind has arrived.
            Slats = !thing.Device.Features.Slats || goal.Stop ? now.Slats : arrived ? goal.Slats ?? (goal.Position is > 0 ? 100 : now.Slats) : position > now.Position ? 100 : now.Slats,
            On = goal.On ?? now.On,
            Mode = goal.Mode ?? now.Mode,
            Target = goal.Target ?? now.Target,
            Fan = goal.Fan ?? now.Fan,
            Air = goal.Air ?? now.Air,
        };
        readings.Add(new StateReading(thing.Device.Key, thing.State, true));
        if (!arrived) return;

        var orderId = thing.OrderId!;
        (thing.Goal, thing.OrderId) = (null, null);
        if (_things.Values.All(t => t.OrderId != orderId)) readings.Add(new OrderEnded(orderId, null));
    }
}
