using System.Globalization;
using System.Runtime.CompilerServices;

namespace NsgHomeControl.Connectors.Tahoma;

/// <summary>How often TaHoma is asked and how long an order may take.</summary>
public sealed record TahomaTimes(TimeSpan Idle, TimeSpan Busy, TimeSpan OrderLimit)
{
    public static readonly TahomaTimes Normal = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1.5), TimeSpan.FromMinutes(3));
}

/// <summary>TaHoma in the words of nsgHomeControl: blinds and shutters with their position and slats.</summary>
public sealed class TahomaConnector(TahomaCloud cloud, string user, string password, IConnectorMemory memory, TahomaTimes? times = null) : IConnector
{
    public const string UserField = "user", PasswordField = "password";

    public static readonly ConnectorType Type = new("tahoma", "TaHoma (Somfy)", "blind", "Jalousien und Rollläden über die TaHoma-Box von Somfy.",
        "Melde dich mit dem Somfy-Konto an, das du in der TaHoma-App benutzt.",
        [new(UserField, "E-Mail-Adresse des Somfy-Kontos", Secret: false), new(PasswordField, "Passwort", Secret: true, "new-password")],
        c => new TahomaConnector(new TahomaCloud(c.Http), c[UserField], c[PasswordField], c.Memory));

    private const string Closure = "core:ClosureState", Orientation = "core:SlateOrientationState", Lock = "io:PriorityLockOriginatorState";

    // Only what hangs in front of or behind a window. Windows, doors and gates are left out on purpose: they must not move by a slip.
    private static readonly HashSet<string> Covers =
        ["ExteriorVenetianBlind", "VenetianBlind", "RollerShutter", "AdjustableSlatsRollerShutter", "ExteriorScreen", "Screen", "Shutter"];

    private readonly TahomaTimes _times = times ?? TahomaTimes.Normal;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TahomaDevice> _devices = [];
    private readonly Dictionary<string, (string OrderId, DateTimeOffset Limit)> _executions = [];
    // Executions that were over before nsgHomeControl knew their name.
    private readonly Dictionary<string, string?> _early = [];
    private readonly List<OrderEnded> _ended = [];
    private string? _listener;
    private bool _boxOnline = true;
    private bool _readAgain;
    private int _failures;

    public async Task<IReadOnlyList<FoundDevice>> ConnectAsync(CancellationToken ct)
    {
        cloud.RefreshTokenChanged = memory.Save;
        if (!await TryResumeAsync(ct)) await cloud.SignInAsync(user, password, ct);
        // The feed first: what happens while the list is read is not lost.
        _listener = await cloud.RegisterListenerAsync(ct);
        return await ReadDevicesAsync(ct);
    }

    public async IAsyncEnumerable<Reading> ReadAsync([EnumeratorCancellation] CancellationToken ct)
    {
        while (true)
        {
            if (!IsBusy) await _wake.WaitAsync(_times.Idle, ct);
            if (IsBusy) await Task.Delay(_times.Busy, ct);
            foreach (var reading in await PollAsync(ct)) yield return reading;
        }
    }

    public async Task ExecuteAsync(Order order, CancellationToken ct)
    {
        List<(string, IReadOnlyList<TahomaCommand>)> actions;
        lock (_gate)
        {
            actions = [.. order.Devices.Select(d => (d.DeviceKey, Translate(_devices.GetValueOrDefault(d.DeviceKey)
                ?? throw new CloudException(CloudFailure.Unexpected, "TaHoma kennt dieses Gerät nicht mehr."), d.Command)))];
        }
        try
        {
            var execution = await cloud.ExecuteAsync("nsgHomeControl", actions, ct);
            lock (_gate)
            {
                if (_early.Remove(execution, out var problem)) _ended.Add(new OrderEnded(order.Id, problem));
                else _executions[execution] = (order.Id, DateTimeOffset.UtcNow + _times.OrderLimit);
            }
        }
        catch (CloudException ex) when (ex.Failure == CloudFailure.Unavailable)
        {
            // TaHoma may have taken it: look at the devices instead of sending it again.
            lock (_gate) _readAgain = true;
            throw;
        }
        finally
        {
            _wake.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_listener is null) return;
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await cloud.UnregisterListenerAsync(_listener, limit.Token);
        }
        catch (Exception ex) when (ex is CloudException or OperationCanceledException)
        {
            // It ends by itself after ten minutes.
        }
    }

    private bool IsBusy
    {
        get { lock (_gate) return _executions.Count > 0 || _ended.Count > 0 || _readAgain; }
    }

    private async Task<bool> TryResumeAsync(CancellationToken ct)
    {
        if (memory.Load() is not { Length: > 0 } token) return false;
        try
        {
            await cloud.ResumeAsync(token, ct);
            return true;
        }
        catch (CloudException ex) when (ex.Failure is CloudFailure.SignedOut or CloudFailure.Unexpected)
        {
            memory.Save(null);
            return false;
        }
    }

    private async Task<IReadOnlyList<Reading>> PollAsync(CancellationToken ct)
    {
        IReadOnlyList<TahomaEvent> events = [];
        var readings = new List<Reading>();
        bool readAgain;
        lock (_gate) (readAgain, _readAgain) = (_readAgain, false);
        try
        {
            events = await cloud.FetchEventsAsync(_listener!, ct);
            _failures = 0;
        }
        catch (CloudException ex) when (ex.Code == TahomaCloud.ListenerGone)
        {
            _listener = await cloud.RegisterListenerAsync(ct);
            readAgain = true;
        }
        catch (CloudException ex) when (ex.Failure == CloudFailure.Unavailable && ++_failures < 3)
        {
            // A single hiccup is no outage.
            lock (_gate) _readAgain |= readAgain;
            readAgain = false;
        }

        foreach (var e in events)
        {
            switch (e.Name)
            {
                case "GatewayDownEvent" or "GatewayAliveEvent" or "DeviceCreatedEvent" or "DeviceRemovedEvent" or "DeviceUpdatedEvent":
                    readAgain = true;
                    break;
                case "ExecutionStateChangedEvent" when e is { ExecutionId: { } execution, NewState: "COMPLETED" or "FAILED" }:
                    End(execution, e.NewState == "COMPLETED" ? null : Explain(e.FailureType));
                    break;
                default:
                    if (Apply(e) is { } reading) readings.Add(reading);
                    break;
            }
        }

        if (readAgain) readings.Add(new DevicesRead(await ReadDevicesAsync(ct)));

        // The end of an order after the states: then the new position is already there when it is called done.
        lock (_gate)
        {
            foreach (var (late, open) in _executions.Where(x => x.Value.Limit < DateTimeOffset.UtcNow).ToList())
            {
                _executions.Remove(late);
                _ended.Add(new OrderEnded(open.OrderId, "TaHoma hat nicht gemeldet, ob der Befehl ausgeführt wurde."));
            }

            readings.AddRange(_ended);
            _ended.Clear();
        }

        return readings;
    }

    private void End(string execution, string? problem)
    {
        lock (_gate)
        {
            if (_executions.Remove(execution, out var open))
            {
                _ended.Add(new OrderEnded(open.OrderId, problem));
                return;
            }

            // Mostly somebody else's (the TaHoma app); kept for a moment in case it is the one just being sent.
            if (_early.Count > 50) _early.Clear();
            _early[execution] = problem;
        }
    }

    private StateReading? Apply(TahomaEvent e)
    {
        lock (_gate)
        {
            if (e.DeviceUrl is null || !_devices.TryGetValue(e.DeviceUrl, out var device)) return null;
            var states = new Dictionary<string, string>(device.States);
            foreach (var (name, value) in e.States) states[name] = value;
            device = device with
            {
                States = states,
                Available = e.Name switch { "DeviceAvailableEvent" => true, "DeviceUnavailableEvent" => false, _ => device.Available },
            };
            _devices[e.DeviceUrl] = device;
            return new StateReading(device.Url, StateOf(device), device.Available && _boxOnline);
        }
    }

    private async Task<IReadOnlyList<FoundDevice>> ReadDevicesAsync(CancellationToken ct)
    {
        var online = await cloud.IsBoxOnlineAsync(ct);
        var devices = (await cloud.GetDevicesAsync(ct)).Where(d => Covers.Contains(d.UiClass)).ToList();
        lock (_gate)
        {
            _boxOnline = online;
            _devices.Clear();
            foreach (var device in devices) _devices[device.Url] = device;
            return [.. devices.Select(d => new FoundDevice(d.Url, d.Label.Trim(), KindOf(d.UiClass), d.UiClass, FeaturesOf(d), StateOf(d), d.Available && online))];
        }
    }

    public static DeviceKind KindOf(string uiClass) => uiClass switch
    {
        "ExteriorVenetianBlind" => DeviceKind.Blind,
        "RollerShutter" or "AdjustableSlatsRollerShutter" => DeviceKind.Shutter,
        _ => DeviceKind.Other,
    };

    public static DeviceFeatures FeaturesOf(TahomaDevice device) => new()
    {
        UpDown = First(device, "up", "open") is not null && First(device, "down", "close") is not null,
        Position = device.Commands.Contains("setClosure"),
        Stop = device.Commands.Contains("stop"),
        Slats = device.Commands.Contains("setOrientation") || device.Commands.Contains("setClosureAndOrientation"),
        Reports = device.Protocol != "rts",
    };

    public static DeviceState StateOf(TahomaDevice device) => new()
    {
        // A motor that never learned its running time reports 124: that is "unknown", not a position.
        Position = Percent(device.State(Closure)),
        Slats = Percent(device.State(Orientation)),
        LockedBy = device.State(Lock) switch
        {
            "wind" => "Windsensor", "rain" => "Regensensor", "security" => "Sicherheitsfunktion", "emergency" => "Notfunktion", _ => null,
        },
    };

    /// <summary>
    /// The commands for one device. All the way up and down with the plain commands: they run to the end stop even when the motor does not
    /// know where it is. Position and slats together in one command where the device has it.
    /// </summary>
    public static IReadOnlyList<TahomaCommand> Translate(TahomaDevice device, DeviceCommand command)
    {
        if (command.Stop) return [new TahomaCommand("stop")];
        if (command.Position is not { } position) return [new TahomaCommand("setOrientation", command.Slats ?? 0)];
        // All the way up the slats are packed together: there is nothing to turn.
        var slats = position == 0 ? null : command.Slats;
        if (slats is { } both && device.Commands.Contains("setClosureAndOrientation")) return [new TahomaCommand("setClosureAndOrientation", position, both)];

        var end = position switch { 0 => First(device, "up", "open"), 100 => First(device, "down", "close"), _ => null };
        var move = end is null ? new TahomaCommand("setClosure", position) : new TahomaCommand(end);
        return slats is { } turn ? [move, new TahomaCommand("setOrientation", turn)] : [move];
    }

    private static string? First(TahomaDevice device, params string[] commands) => commands.FirstOrDefault(device.Commands.Contains);

    private static int? Percent(string? value)
        => double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number is >= 0 and <= 100 ? (int)Math.Round(number) : null;

    private static string Explain(string? failure)
    {
        var type = failure?.ToUpperInvariant() ?? "";
        if (type.Contains("CANCEL")) return "Abgebrochen, weil ein anderer Befehl oder der Wandschalter dazwischenkam.";
        if (type.Contains("NOANSWER") || type.Contains("NO_ANSWER") || type.Contains("UNREACHABLE")) return "Der Motor antwortet nicht.";
        if (type.Contains("LOCK") || type.Contains("PRIORITY") || type.Contains("HAZARD")) return $"Der Motor ist gerade gesperrt ({failure}).";
        return type.Length > 0 ? $"TaHoma meldet einen Fehler ({failure})." : "TaHoma meldet einen Fehler ohne nähere Angabe.";
    }
}
