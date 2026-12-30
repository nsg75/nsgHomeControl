using System.Buffers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using MQTTnet;
using MQTTnet.Formatter;
using MQTTnet.Protocol;

namespace NsgHomeControl.Connectors.Toshiba;

/// <summary>Where the live connection goes and with which token (an Azure shared access signature).</summary>
public sealed record ToshibaLinkAccess(string Host, string ClientId, string Token)
{
    public static ToshibaLinkAccess FromToken(string token)
    {
        // "SharedAccessSignature sr=<hub>%2Fdevices%2F<client id>&sig=...&se=..."
        var resource = token.Split(' ', 2)[^1].Split('&').FirstOrDefault(p => p.StartsWith("sr=", StringComparison.Ordinal));
        var parts = Uri.UnescapeDataString(resource?[3..] ?? "").Split("/devices/", 2);
        return parts is [{ Length: > 0 } host, { Length: > 0 } client]
            ? new ToshibaLinkAccess(host, client, token)
            : throw new CloudException(CloudFailure.Unexpected, "Toshiba liefert den Zugang zur Live-Verbindung in einem unbekannten Format.");
    }
}

/// <summary>A change a unit reported by itself.</summary>
public sealed record ToshibaUpdate(string DeviceUniqueId, ToshibaState State);

/// <summary>
/// The live connection to Toshiba's Azure IoT Hub: commands go out as messages of a device, changes come in as "direct methods" that want an
/// answer. MQTT on port 8883, or inside HTTPS where that port is closed.
/// </summary>
public sealed class ToshibaLink : IAsyncDisposable
{
    private const string MethodTopic = "$iothub/methods/POST/";

    private readonly IMqttClient _client = new MqttClientFactory().CreateMqttClient();
    private readonly Channel<ToshibaUpdate> _updates = Channel.CreateUnbounded<ToshibaUpdate>();
    private readonly ToshibaLinkAccess _access;

    private ToshibaLink(ToshibaLinkAccess access)
    {
        _access = access;
        _client.ApplicationMessageReceivedAsync += ReceiveAsync;
        _client.DisconnectedAsync += _ =>
        {
            // Whoever reads the updates learns from their end that the connection is gone (it ends with the token at the latest).
            _updates.Writer.TryComplete();
            return Task.CompletedTask;
        };
    }

    public ChannelReader<ToshibaUpdate> Updates => _updates.Reader;

    /// <summary>The way that worked: "MQTT (8883)" or "MQTT über HTTPS (443)".</summary>
    public string Way { get; private set; } = "";

    public static Task<ToshibaLink> OpenAsync(ToshibaLinkAccess access, CancellationToken ct) => OpenAsync(access,
    [
        ("MQTT (8883)", o => o.WithTcpServer(access.Host, 8883).WithTlsOptions(t => t.UseTls())),
        ("MQTT über HTTPS (443)", o => o.WithWebSocketServer(w => w.WithUri($"wss://{access.Host}/$iothub/websocket")).WithTlsOptions(t => t.UseTls())),
    ], ct);

    /// <summary>Tries the ways in order; a test passes its own broker.</summary>
    public static async Task<ToshibaLink> OpenAsync(ToshibaLinkAccess access,
        IReadOnlyList<(string Name, Func<MqttClientOptionsBuilder, MqttClientOptionsBuilder> Server)> ways, CancellationToken ct)
    {
        Exception? last = null;
        foreach (var (name, server) in ways)
        {
            var link = new ToshibaLink(access);
            try
            {
                var options = server(new MqttClientOptionsBuilder())
                    .WithProtocolVersion(MqttProtocolVersion.V311)
                    .WithClientId(access.ClientId)
                    .WithCredentials($"{access.Host}/{access.ClientId}/?api-version=2019-10-01", access.Token)
                    .WithTimeout(TimeSpan.FromSeconds(15))
                    .WithKeepAlivePeriod(TimeSpan.FromSeconds(60))
                    .Build();
                var result = await link._client.ConnectAsync(options, ct);
                if (result.ResultCode != MqttClientConnectResultCode.Success)
                    throw new CloudException(CloudFailure.Rejected, $"Die Live-Verbindung wurde abgelehnt ({result.ResultCode}).");
                await link._client.SubscribeAsync(MethodTopic + "#", MqttQualityOfServiceLevel.AtMostOnce, ct);
                link.Way = name;
                return link;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                last = ex;
                await link.DisposeAsync();
            }
        }

        throw last as CloudException ?? new CloudException(CloudFailure.Unavailable, "Die Live-Verbindung zu Toshiba kommt nicht zustande.", last);
    }

    public async Task SendAsync(string deviceUniqueId, ToshibaState command, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["sourceId"] = _access.ClientId,
            ["messageId"] = "0000000",
            ["targetId"] = new JsonArray(deviceUniqueId),
            ["cmd"] = "CMD_FCU_TO_AC",
            ["payload"] = new JsonObject { ["data"] = command.ToHex() },
            ["timeStamp"] = "0000000",
        };
        try
        {
            await _client.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic($"devices/{_access.ClientId}/messages/events/%24.ct=application%2Fjson&%24.ce=utf-8&type=mob")
                .WithPayload(body.ToJsonString())
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
                .Build(), ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw new CloudException(CloudFailure.Unavailable, "Der Befehl ließ sich nicht an Toshiba senden.", ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _updates.Writer.TryComplete();
        try
        {
            if (_client.IsConnected) await _client.DisconnectAsync();
        }
        catch (Exception)
        {
            // The connection is gone either way.
        }

        _client.Dispose();
    }

    private async Task ReceiveAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        var topic = args.ApplicationMessage.Topic;
        if (!topic.StartsWith(MethodTopic, StringComparison.Ordinal)) return;

        var json = Json.TryParse(Encoding.UTF8.GetString(args.ApplicationMessage.Payload.ToArray()));
        if (json?.Text("sourceId") is { } source && json?.Get("payload") is { } payload)
        {
            try
            {
                var state = json?.Text("cmd") switch
                {
                    "CMD_FCU_FROM_AC" when payload.Text("data") is { } data => ToshibaState.Parse(data),
                    // Every few minutes the unit says how warm it is, inside and outside.
                    "CMD_HEARTBEAT" => ToshibaState.Temperatures(payload.Text("iTemp"), payload.Text("oTemp")),
                    _ => null,
                };
                if (state is not null) _updates.Writer.TryWrite(new ToshibaUpdate(source, state));
            }
            catch (FormatException)
            {
                // Not a state nsgHomeControl can read; the next one may be.
            }
        }

        // Toshiba waits for an answer to every call, also to the ones nsgHomeControl does not use.
        var request = topic.Split("$rid=", 2);
        if (request.Length == 2)
        {
            await _client.PublishAsync(new MqttApplicationMessageBuilder()
                .WithTopic($"$iothub/methods/res/0/?$rid={request[1].Split('&')[0]}").WithPayload("null").Build());
        }
    }
}
