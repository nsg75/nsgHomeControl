using System.Globalization;
using System.Runtime.CompilerServices;

namespace NsgHomeControl.Connectors.Tahoma;

/// <summary>How often TaHoma is asked and how long an order may take.</summary>
public sealed record TahomaTimes(TimeSpan Idle, TimeSpan Busy, TimeSpan OrderLimit)
{
    public static readonly TahomaTimes Normal = new(TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1.5), TimeSpan.FromMinutes(2));

    /// <summary>For an order that moves no height: slats turn in seconds.</summary>
    public TimeSpan ShortLimit { get; init; } = TimeSpan.FromSeconds(20);
    /// <summary>How long nothing is heard of an order before TaHoma is asked about it, and between two such questions.</summary>
    public TimeSpan Check { get; init; } = TimeSpan.FromSeconds(12);
    /// <summary>How long a motor has to answer the question how it stands.</summary>
    public TimeSpan Settle { get; init; } = TimeSpan.FromSeconds(6);
}

/// <summary>TaHoma in the words of nsgHomeControl: blinds and shutters with their position and slats.</summary>
public sealed class TahomaConnector(TahomaCloud cloud, string user, string password, IConnectorMemory memory, TahomaTimes? times = null, Action<string>? trace = null) : IConnector
{
    public const string UserField = "user", PasswordField = "password";

    public static readonly ConnectorType Type = new("tahoma", "TaHoma (Somfy)", "blind", "Jalousien und Rollläden über die TaHoma-Box von Somfy.",
        "Melde dich mit dem Somfy-Konto an, das du in der TaHoma-App benutzt.",
        [new(UserField, "E-Mail-Adresse des Somfy-Kontos", Secret: false), new(PasswordField, "Passwort", Secret: true, "new-password")],
        c => new TahomaConnector(new TahomaCloud(c.Http), c[UserField], c[PasswordField], c.Memory, trace: c.Trace));

    private const string Closure = "core:ClosureState", Orientation = "core:SlateOrientationState", Lock = "io:PriorityLockOriginatorState",
        MyClosure = "core:Memorized1PositionState", MyOrientation = "core:Memorized1OrientationState";
    private const string NoWord = "TaHoma hat nicht gemeldet, ob der Befehl ausgeführt wurde.";
    /// <summary>A few percent are the motor's rounding.</summary>
    private const int Near = 4;
    /// <summary>A motor that never answered this many questions is not asked any more until the next start.</summary>
    private const int Questions = 3;

    // Only what hangs in front of or behind a window. Windows, doors and gates are left out on purpose: they must not move by a slip.
    private static readonly HashSet<string> Covers =
        ["ExteriorVenetianBlind", "VenetianBlind", "RollerShutter", "AdjustableSlatsRollerShutter", "ExteriorScreen", "Screen", "Shutter"];

    /// <summary>An execution whose end is still to come.</summary>
    /// <param name="Check">When to ask about it, should the feed say nothing until then.</param>
    /// <param name="Gone">TaHoma did not know it any more when it was asked last.</param>
    private sealed record Open(Order Order, DateTimeOffset Limit, DateTimeOffset Check, bool Gone = false);

    private readonly TahomaTimes _times = times ?? TahomaTimes.Normal;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, TahomaDevice> _devices = [];
    private readonly Dictionary<string, Open> _executions = [];
    // Executions that were over before nsgHomeControl knew their name.
    private readonly Dictionary<string, string?> _early = [];
    private readonly List<OrderEnded> _ended = [];
    // Devices that did not say (yet) how they stand: their motors are asked.
    private readonly HashSet<string> _ask = [];
    private readonly Dictionary<string, int> _asked = [];
    private DateTimeOffset? _lookAt;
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
                var now = DateTimeOffset.UtcNow;
                var open = new Open(order, now + (Moves(order) ? _times.OrderLimit : _times.ShortLimit), now + _times.Check);
                if (_early.Remove(execution, out var problem)) Close(open, problem);
                else _executions[execution] = open;
            }

            trace?.Invoke($"{Short(execution)} sent: {string.Join("; ", actions.Select(a => $"{Name(a.Item1)} {string.Join(" ", a.Item2.Select(c => $"{c.Name}({string.Join(",", c.Parameters)})"))}"))}");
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

    public RawDevice? Raw(string deviceKey)
    {
        lock (_gate) return _devices.TryGetValue(deviceKey, out var device) ? new RawDevice([.. device.Commands], device.States) : null;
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
        get { lock (_gate) return _executions.Count > 0 || _ended.Count > 0 || _ask.Count > 0 || _lookAt is not null || _readAgain; }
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
        bool readAgain, heard = false;
        lock (_gate) (readAgain, _readAgain) = (_readAgain, false);
        try
        {
            events = await cloud.FetchEventsAsync(_listener!, ct);
            _failures = 0;
            heard = true;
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
            Trace(e);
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

        // After a hiccup the next round does this.
        if (heard)
        {
            await CheckAsync(ct);
            await AskAsync(ct);
        }

        lock (_gate)
        {
            if (_lookAt < DateTimeOffset.UtcNow) (_lookAt, readAgain) = (null, true);
        }

        if (readAgain) readings.Add(new DevicesRead(await ReadDevicesAsync(ct)));

        // The end of an order after the states: then the new position is already there when it is called done.
        lock (_gate)
        {
            foreach (var (late, open) in _executions.Where(x => x.Value.Limit < DateTimeOffset.UtcNow).ToList())
            {
                _executions.Remove(late);
                Close(open, NoWord, unsure: true);
            }

            readings.AddRange(_ended);
            _ended.Clear();
        }

        return readings;
    }

    /// <summary>The feed loses the end of an execution now and then. Whoever only waits for it sees a blind that moves for ever.</summary>
    private async Task CheckAsync(CancellationToken ct)
    {
        List<KeyValuePair<string, Open>> late;
        lock (_gate) late = [.. _executions.Where(x => x.Value.Check < DateTimeOffset.UtcNow)];
        foreach (var (execution, open) in late)
        {
            TahomaExecution? found = null;
            try
            {
                found = await cloud.FindExecutionAsync(execution, ct);
                trace?.Invoke($"{Short(execution)} asked: {found.State ?? "not known"}{(found.Running ? " (running)" : "")}{(found.FailureType is { } why ? $" {why}" : "")}");
            }
            catch (CloudException ex)
            {
                // Then the limit ends it.
                trace?.Invoke($"{Short(execution)} asked: {ex.Message}");
            }

            if (found is { State: "COMPLETED" or "FAILED" } over) End(execution, over.State == "COMPLETED" ? null : Explain(over.FailureType));
            else if (found is { State: null } && open.Gone) End(execution, NoWord, unsure: true);
            else
            {
                // Gone: its end may just be on its way through the feed. A blind gets longer than slats, for it may still be moving.
                var gone = found is { State: null };
                lock (_gate) if (_executions.ContainsKey(execution)) _executions[execution] = open with { Gone = gone, Check = DateTimeOffset.UtcNow + (gone && !Moves(open.Order) ? 2 * _times.Busy : _times.Check) };
            }
        }
    }

    private static bool Moves(Order order) => order.Devices.Any(d => d.Command.Position is not null || d.Command.My);

    /// <summary>Asks the motors that did not say how they stand, and reads the list once they had time to answer.</summary>
    private async Task AskAsync(CancellationToken ct)
    {
        List<string> urls;
        lock (_gate)
        {
            if (_ask.Count == 0) return;
            urls = [.. _ask.Where(url => _asked.GetValueOrDefault(url) < Questions)];
            _ask.Clear();
            if (urls.Count == 0) return;
            foreach (var url in urls) _asked[url] = _asked.GetValueOrDefault(url) + 1;
            _lookAt = DateTimeOffset.UtcNow + _times.Settle;
        }

        foreach (var url in urls)
        {
            try
            {
                await cloud.RefreshDeviceAsync(url, ct);
                trace?.Invoke($"{Name(url)}: asked for its states");
            }
            catch (CloudException ex)
            {
                // Not every device can be asked; it is shown where it was sent to.
                trace?.Invoke($"{Name(url)}: cannot be asked for its states: {ex.Message}");
            }
        }
    }

    /// <summary>An own order is over; whatever of its devices does not stand where it was sent to is asked.</summary>
    private void Close(Open open, string? problem, bool unsure = false)
    {
        _ended.Add(new OrderEnded(open.Order.Id, problem, unsure));
        foreach (var (key, command) in open.Order.Devices)
            if (_devices.TryGetValue(key, out var device) && device.Protocol == "io" && !Shows(StateOf(device), command)) _ask.Add(key);
    }

    /// <summary>Whether a device reports what the command wanted of it.</summary>
    private static bool Shows(DeviceState now, DeviceCommand command)
    {
        // Where it stops nobody knows beforehand.
        if (command.Stop) return false;
        if (command.IsSetting) return Is(now.MyPosition, command.MyPosition) && Is(now.MySlats, command.MySlats);
        if (command.My) return now is { MyPosition: not null, Position: not null } && Is(now.Position, now.MyPosition) && Is(now.Slats, now.MySlats);
        return Is(now.Position, command.Position) && (command.Position == 0 || Is(now.Slats, command.Slats));

        static bool Is(int? value, int? wanted) => wanted is null || value is { } known && Math.Abs(known - wanted.Value) <= Near;
    }

    private void End(string execution, string? problem, bool unsure = false)
    {
        lock (_gate)
        {
            if (_executions.Remove(execution, out var open))
            {
                Close(open, problem, unsure);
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
            if (StateOf(device).Position is not null) _asked.Remove(device.Url);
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
            var before = new Dictionary<string, TahomaDevice>(_devices);
            _devices.Clear();
            foreach (var device in devices)
            {
                _devices[device.Url] = device;
                if (StateOf(device).Position is not null) _asked.Remove(device.Url);
                Trace(device, before.GetValueOrDefault(device.Url));
                // Right after the start; later it is asked when it was moved.
                if (online && device is { Protocol: "io", Available: true } && !before.ContainsKey(device.Url) && FeaturesOf(device).Position && StateOf(device).Position is null) _ask.Add(device.Url);
            }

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
        My = device.Commands.Contains("my"),
        SetMy = device.Commands.Contains("setMemorized1Position"),
        SetMySlats = device.Commands.Contains("setMemorized1Position") && device.Commands.Contains("setMemorized1Orientation"),
        Reports = device.Protocol != "rts",
    };

    public static DeviceState StateOf(TahomaDevice device) => new()
    {
        // A motor that never learned its running time reports 124: that is "unknown", not a position.
        Position = Percent(device.State(Closure)),
        Slats = Percent(device.State(Orientation)),
        MyPosition = Percent(device.State(MyClosure)),
        MySlats = Percent(device.State(MyOrientation)),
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
        if (command.My) return [new TahomaCommand("my")];
        if (command.IsSetting)
        {
            var kept = new List<TahomaCommand>();
            if (command.MyPosition is { } height) kept.Add(new TahomaCommand("setMemorized1Position", height));
            if (command.MySlats is { } angle) kept.Add(new TahomaCommand("setMemorized1Orientation", angle));
            return kept;
        }

        if (command.Position is not { } position) return [new TahomaCommand("setOrientation", command.Slats ?? 0)];
        // All the way up the slats are packed together: there is nothing to turn.
        var slats = position == 0 ? null : command.Slats;
        if (slats is { } both && device.Commands.Contains("setClosureAndOrientation")) return [new TahomaCommand("setClosureAndOrientation", position, both)];

        var end = position switch { 0 => First(device, "up", "open"), 100 => First(device, "down", "close"), _ => null };
        var move = end is null ? new TahomaCommand("setClosure", position) : new TahomaCommand(end);
        return slats is { } turn ? [move, new TahomaCommand("setOrientation", turn)] : [move];
    }

    // ---- for the log: the devices by their names, never by their address (it holds the number of the box)

    private string Name(string url)
    {
        lock (_gate) return _devices.TryGetValue(url, out var device) ? device.Label.Trim() : "another device";
    }

    private static string Short(string execution) => "Order " + execution[..Math.Min(8, execution.Length)];

    private void Trace(TahomaEvent e)
    {
        if (trace is null) return;
        if (e.ExecutionId is { } execution && e.Name == "ExecutionStateChangedEvent") trace($"{Short(execution)} {e.NewState}{(e.FailureType is { } why ? $" {why}" : "")}");
        // How strong the radio is changes all the time.
        var states = e.States.Where(s => !s.Key.Contains("RSSI", StringComparison.Ordinal)).ToList();
        if (e.DeviceUrl is { } url && states.Count > 0) trace($"{Name(url)} reports {string.Join(", ", states.Select(s => $"{s.Key}={s.Value}"))}");
    }

    private void Trace(TahomaDevice device, TahomaDevice? before)
    {
        if (trace is null) return;
        var states = device.States.Where(s => before?.State(s.Key) != s.Value && !s.Key.Contains("RSSI", StringComparison.Ordinal)).ToList();
        if (before is null || states.Count > 0) trace($"{device.Label.Trim()} ({device.UiClass}, {device.Protocol}) has {(states.Count == 0 ? "no states" : string.Join(", ", states.Select(s => $"{s.Key}={s.Value}")))}");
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
