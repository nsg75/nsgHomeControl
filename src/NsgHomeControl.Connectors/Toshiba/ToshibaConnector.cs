using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace NsgHomeControl.Connectors.Toshiba;

/// <summary>How long the unit may take to answer, and how often the state is read although nothing was reported.</summary>
public sealed record ToshibaTimes(TimeSpan Answer, TimeSpan Reread, TimeSpan ShortestLink)
{
    public static readonly ToshibaTimes Normal = new(TimeSpan.FromSeconds(12), TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(1));
}

/// <summary>Toshiba air conditioners in the words of nsgHomeControl.</summary>
public sealed class ToshibaConnector(ToshibaCloud cloud, string user, string password, IConnectorMemory memory, ToshibaTimes? times = null,
    Func<ToshibaLinkAccess, CancellationToken, Task<ToshibaLink>>? open = null) : IConnector
{
    public const string UserField = "user", PasswordField = "password";

    public static readonly ConnectorType Type = new("toshiba", "Toshiba Klimaanlage", "ac", "Klimaanlagen, die in der App „Toshiba Home AC Control“ laufen.",
        "Melde dich mit dem Konto an, das du in der Toshiba-App benutzt.",
        [new(UserField, "Benutzername des Toshiba-Kontos", Secret: false), new(PasswordField, "Passwort", Secret: true, "new-password")],
        c => new ToshibaConnector(new ToshibaCloud(c.Http), c[UserField], c[PasswordField], c.Memory));

    private sealed record Unit(ToshibaDevice Device, ToshibaState State);

    private sealed record Waiting(string OrderId, string UnitId, ToshibaState Command, DateTimeOffset Limit);

    private readonly ToshibaTimes _times = times ?? ToshibaTimes.Normal;
    private readonly Func<ToshibaLinkAccess, CancellationToken, Task<ToshibaLink>> _open = open ?? ToshibaLink.OpenAsync;
    private readonly SemaphoreSlim _wake = new(0);
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Unit> _units = [];
    private readonly List<Waiting> _waiting = [];
    private ToshibaLink? _link;
    private DateTimeOffset _opened;

    public async Task<IReadOnlyList<FoundDevice>> ConnectAsync(CancellationToken ct)
    {
        var devices = await SignInAndListAsync(ct);
        await OpenAsync(ct);
        lock (_gate)
        {
            _units.Clear();
            foreach (var device in devices) _units[device.UniqueId] = new Unit(device, device.State);
        }

        return [.. devices.Select(d => new FoundDevice(d.UniqueId, d.Name.Trim(), DeviceKind.AirConditioner, $"Modellreihe {d.Model}, Firmware {d.Firmware}",
            FeaturesOf(d.Model, d.Merit), d.State.ToDeviceState(), true))];
    }

    public async IAsyncEnumerable<Reading> ReadAsync([EnumeratorCancellation] CancellationToken ct)
    {
        var reread = DateTimeOffset.UtcNow + _times.Reread;
        while (true)
        {
            var link = _link!;
            // Until something is reported, an order runs out of time, or the state is due to be read again.
            DateTimeOffset next;
            lock (_gate) next = _waiting.Select(w => w.Limit).Append(reread).Min();
            await WaitAsync(link, next, ct);

            while (link.Updates.TryRead(out var update))
            {
                if (Take(update.DeviceUniqueId, update.State) is { } reading) yield return reading;
                foreach (var ended in Finished()) yield return ended;
            }

            if (link.Updates.Completion.IsCompleted) await ReopenAsync(ct);

            List<Waiting> late;
            lock (_gate) late = [.. _waiting.Where(w => w.Limit <= DateTimeOffset.UtcNow)];
            if (late.Count > 0 || reread <= DateTimeOffset.UtcNow || link != _link)
            {
                // Nothing came, or something may have been missed: ask the web interface, once.
                reread = DateTimeOffset.UtcNow + _times.Reread;
                List<Unit> units;
                lock (_gate) units = [.. _units.Values];
                foreach (var unit in units)
                {
                    var state = await cloud.GetStateAsync(unit.Device.Id, ct);
                    if (Take(unit.Device.UniqueId, state) is { } reading) yield return reading;
                }

                foreach (var ended in Finished()) yield return ended;
                foreach (var orderId in GiveUp(late)) yield return new OrderEnded(orderId, "Die Klimaanlage hat den Befehl nicht übernommen.");
            }
        }
    }

    public async Task ExecuteAsync(Order order, CancellationToken ct)
    {
        List<Waiting> commands = [];
        lock (_gate)
        {
            foreach (var (unitId, command) in order.Devices)
            {
                var unit = _units.GetValueOrDefault(unitId) ?? throw new CloudException(CloudFailure.Unexpected, "Toshiba kennt dieses Gerät nicht mehr.");
                commands.Add(new Waiting(order.Id, unitId, unit.State.CommandFor(command), DateTimeOffset.UtcNow + _times.Answer));
            }

            // Before sending: the answer comes within a second.
            _waiting.AddRange(commands);
        }

        try
        {
            foreach (var command in commands) await _link!.SendAsync(command.UnitId, command.Command, ct);
        }
        catch
        {
            lock (_gate) _waiting.RemoveAll(w => w.OrderId == order.Id);
            throw;
        }
        finally
        {
            _wake.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_link is not null) await _link.DisposeAsync();
    }

    /// <summary>With the stored sign-in when there is one, else with the password.</summary>
    private async Task<IReadOnlyList<ToshibaDevice>> SignInAndListAsync(CancellationToken ct)
    {
        if (memory.Load() is { Length: > 0 } stored && Stored(stored) is { } session)
        {
            try
            {
                cloud.Resume(user, session);
                return await cloud.GetDevicesAsync(ct);
            }
            catch (CloudException ex) when (ex.Failure is CloudFailure.SignedOut or CloudFailure.Unexpected)
            {
                memory.Save(null);
            }
        }

        await cloud.SignInAsync(user, password, ct);
        memory.Save(JsonSerializer.Serialize(cloud.Session));
        return await cloud.GetDevicesAsync(ct);
    }

    private static ToshibaSession? Stored(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<ToshibaSession>(json) is { Token.Length: > 0, ConsumerId.Length: > 0 } session ? session : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task OpenAsync(CancellationToken ct)
    {
        var link = await _open(await cloud.RegisterAsync(ct), ct);
        var old = Interlocked.Exchange(ref _link, link);
        _opened = DateTimeOffset.UtcNow;
        if (old is not null) await old.DisposeAsync();
    }

    /// <summary>The connection ends regularly when its token runs out: open a new one. One that broke at once is an outage.</summary>
    private async Task ReopenAsync(CancellationToken ct)
    {
        if (DateTimeOffset.UtcNow - _opened < _times.ShortestLink) throw new CloudException(CloudFailure.Unavailable, "Die Live-Verbindung zu Toshiba bricht immer wieder ab.");
        await OpenAsync(ct);
    }

    private async Task WaitAsync(ToshibaLink link, DateTimeOffset until, CancellationToken ct)
    {
        var pause = until - DateTimeOffset.UtcNow;
        if (pause <= TimeSpan.Zero) return;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        // WaitToReadAsync answers false when the link is gone.
        await Task.WhenAny(link.Updates.WaitToReadAsync(stop.Token).AsTask(), _wake.WaitAsync(stop.Token), Task.Delay(pause, stop.Token));
        await stop.CancelAsync();
        ct.ThrowIfCancellationRequested();
    }

    private StateReading? Take(string unitId, ToshibaState update)
    {
        lock (_gate)
        {
            if (!_units.TryGetValue(unitId, out var unit)) return null;
            var state = unit.State.With(update);
            _units[unitId] = unit with { State = state };
            return new StateReading(unitId, state.ToDeviceState(), true);
        }
    }

    /// <summary>The orders whose last command is carried out.</summary>
    private List<OrderEnded> Finished()
    {
        lock (_gate)
        {
            var done = _waiting.Where(w => _units.TryGetValue(w.UnitId, out var unit) && unit.State.Fulfils(w.Command)).ToList();
            foreach (var w in done) _waiting.Remove(w);
            return [.. done.Select(w => w.OrderId).Distinct().Where(id => _waiting.All(w => w.OrderId != id)).Select(id => new OrderEnded(id, null))];
        }
    }

    private List<string> GiveUp(List<Waiting> late)
    {
        lock (_gate)
        {
            var orders = late.Where(_waiting.Contains).Select(w => w.OrderId).Distinct().ToList();
            _waiting.RemoveAll(w => orders.Contains(w.OrderId));
            return orders;
        }
    }

    /// <summary>What a unit has, from its model series and the 16 bits of its extras.</summary>
    public static DeviceFeatures FeaturesOf(string model, string merit)
    {
        var bits = int.TryParse(merit.PadRight(4, '0')[..4], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var value) ? value : 0;
        // Counted from the left, as Toshiba's app does.
        bool Bit(int index) => (bits >> (15 - index) & 1) == 1;

        List<AcMode> modes = (Bit(6), Bit(7)) switch
        {
            (false, true) => [AcMode.Heat],
            (true, false) => [AcMode.Auto, AcMode.Cool, AcMode.Dry, AcMode.Fan],
            _ => [AcMode.Auto, AcMode.Cool, AcMode.Heat, AcMode.Dry, AcMode.Fan],
        };
        List<AirFlow> flows = [AirFlow.Still, AirFlow.Vertical];
        if (model is "2" or "3" && Bit(1)) flows.AddRange([AirFlow.Horizontal, AirFlow.Both]);
        if (model == "3" && Bit(14)) flows.AddRange([AirFlow.Position1, AirFlow.Position2, AirFlow.Position3, AirFlow.Position4, AirFlow.Position5]);

        return new DeviceFeatures
        {
            Power = true,
            Modes = modes,
            Target = new TemperatureRange(ToshibaState.MinTarget, ToshibaState.MaxTarget),
            Fans = Enum.GetValues<FanLevel>(),
            AirFlows = flows,
        };
    }
}
