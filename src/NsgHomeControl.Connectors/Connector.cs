namespace NsgHomeControl.Connectors;

/// <summary>A device a system offers.</summary>
/// <param name="Key">The name of the device in its system; it stays the same for good.</param>
/// <param name="VendorType">What the system itself calls the type, for the administrator.</param>
public sealed record FoundDevice(string Key, string Name, DeviceKind Kind, string VendorType, DeviceFeatures Features, DeviceState State, bool Available);

public sealed record DeviceOrder(string DeviceKey, DeviceCommand Command);

/// <summary>One order for one or several devices of a system; it ends once, with an <see cref="OrderEnded"/>.</summary>
public sealed record Order(string Id, IReadOnlyList<DeviceOrder> Devices);

/// <summary>Something a system says while it is connected.</summary>
public abstract record Reading;

/// <summary>The whole state of a device, not only what changed.</summary>
public sealed record StateReading(string DeviceKey, DeviceState State, bool Available) : Reading;

/// <summary>An order is over. <paramref name="Problem"/> is null when it was carried out.</summary>
/// <param name="Unsure">The system took it but never said how it ended.</param>
public sealed record OrderEnded(string OrderId, string? Problem, bool Unsure = false) : Reading;

/// <summary>What the system itself says about a device, untranslated, for whoever wants to know why something is shown the way it is.</summary>
public sealed record RawDevice(IReadOnlyCollection<string> Commands, IReadOnlyDictionary<string, string> States);

/// <summary>The list was read again: devices may be new, renamed or gone.</summary>
public sealed record DevicesRead(IReadOnlyList<FoundDevice> Devices) : Reading;

/// <summary>
/// The connection to one account of a vendor. It translates everything into the words of <see cref="DeviceState"/> and
/// <see cref="DeviceCommand"/>; nothing outside knows a brand. One connector is one connection: when it breaks, the app makes a new one.
/// </summary>
public interface IConnector : IAsyncDisposable
{
    /// <summary>Signs in and reads the devices.</summary>
    Task<IReadOnlyList<FoundDevice>> ConnectAsync(CancellationToken ct);

    /// <summary>What happens from now on; throws a <see cref="CloudException"/> when the connection is gone.</summary>
    IAsyncEnumerable<Reading> ReadAsync(CancellationToken ct);

    /// <summary>
    /// Hands an order over and returns as soon as the system took it. Never repeated here: after a timeout the system may have it already,
    /// so the connector reads the state instead.
    /// </summary>
    Task ExecuteAsync(Order order, CancellationToken ct);

    /// <summary>The device in the words of its system; null when there is nothing to show.</summary>
    RawDevice? Raw(string deviceKey) => null;
}

/// <summary>What a connector keeps between two starts, above all the token of its sign-in; the app stores it encrypted.</summary>
public interface IConnectorMemory
{
    string? Load();
    void Save(string? value);
}

/// <summary>A field of the form a system is set up with.</summary>
public sealed record ConnectorField(string Key, string Label, bool Secret, string Autocomplete = "off");

public sealed record ConnectorContext(HttpClient Http, IReadOnlyDictionary<string, string> Settings, IConnectorMemory Memory)
{
    public string this[string key] => Settings.GetValueOrDefault(key) ?? "";

    /// <summary>Takes what a connector sends and hears, for the log. Never credentials.</summary>
    public Action<string>? Trace { get; init; }
}

/// <summary>A kind of system the app can connect: its name, its form and how to make a connection.</summary>
public sealed record ConnectorType(string Id, string Name, string Icon, string Description, string Hint, IReadOnlyList<ConnectorField> Fields,
    Func<ConnectorContext, IConnector> Create);
