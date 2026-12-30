using System.Buffers;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using MQTTnet;
using MQTTnet.Protocol;
using MQTTnet.Server;
using NsgHomeControl.Connectors.Tahoma;
using NsgHomeControl.Connectors.Toshiba;
using NsgHomeControl.Probe;

namespace NsgHomeControl.Tests;

/// <summary>A person at the keyboard: gives the answers in order and keeps everything the program printed.</summary>
public sealed class ScriptedScreen(params string[] answers) : IScreen
{
    private readonly Queue<string> _answers = new(answers);
    public List<string> Lines { get; } = [];
    public string All => string.Join('\n', Lines);

    public void Line(string text = "") => Lines.Add(text);

    /// <summary>Like a terminal: what is typed here stands on the screen afterwards.</summary>
    public string Ask(string question)
    {
        var answer = Next();
        Lines.Add(question + " " + answer);
        return answer;
    }

    public string AskSecret(string question)
    {
        Lines.Add(question);
        return Next();
    }

    private string Next() => _answers.Count > 0 ? _answers.Dequeue() : "";
}

public sealed record SentRequest(string Method, string Path, string Body, string? Authorization, bool HasUserAgent, string? DeviceId);

/// <summary>The web interfaces of both vendors, as far as the test program uses them.</summary>
public sealed class FakeClouds : HttpMessageHandler
{
    public const string SomfyToken = "somfy-token-1234567890", ToshibaToken = "toshiba-token-1234567890";
    public const string Mail = "person@example.org", Password = "Geheim!42";
    public const string Execution = "exec-1";
    public const string SasToken = "SharedAccessSignature sr=hub.example%2Fdevices%2Fperson%40example.org_abc&sig=c2lnbmF0dXI%3D&se=1893456000";

    private int _fetches;

    public List<SentRequest> Requests { get; } = [];
    public int ToshibaRejections { get; set; }
    public bool ToshibaBrakes { get; set; }
    public string ExecutionEnd { get; set; } = """{"name":"ExecutionStateChangedEvent","execId":"exec-1","newState":"COMPLETED"}""";
    public string ToshibaState { get; set; } = ToshibaTests.Cooling22;

    /// <summary>The refresh token that works right now; each use replaces it, as Somfy does.</summary>
    public string RefreshToken => $"refresh-{_signIns}";
    /// <summary>Tokens the clouds do not accept any more.</summary>
    public HashSet<string> Expired { get; } = [];
    /// <summary>What the event feed says next, one answer per call; when it is empty the feed plays the script of the test program.</summary>
    public Queue<string> Events { get; } = new();
    public bool QuietFeed { get; set; }
    public bool ListenerGone { get; set; }
    public bool BoxAlive { get; set; } = true;
    public bool Down { get; set; }
    /// <summary>What the cloud answers about a running execution, and its list of past ones.</summary>
    public string Current { get; set; } = "";
    public string History { get; set; } = "[]";
    /// <summary>Where the shutter says it is, 124 meaning that its motor does not know; after it was asked it says <see cref="ShutterAsked"/>.</summary>
    public int ShutterClosure { get; set; } = 124;
    public int? ShutterAsked { get; set; }
    public string CurrentSomfyToken => _signIns < 2 ? SomfyToken : $"{SomfyToken}-{_signIns}";
    private int _signIns;

    public HttpClient Client() => new(this, disposeHandler: false);
    public TahomaCloud Tahoma() => new(Client(), new TahomaEndpoints(new Uri("https://account.test/"), new Uri("https://overkiz.test/api/")));
    public ToshibaCloud Toshiba() => new(Client(), new Uri("https://toshiba.test/"), [TimeSpan.Zero, TimeSpan.Zero]);

    public IEnumerable<SentRequest> Commands => Requests.Where(r => r.Path.EndsWith("exec/apply", StringComparison.Ordinal));

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
        var deviceId = request.Headers.TryGetValues("Device-ID", out var ids) ? ids.Single() : null;
        lock (Requests)
        {
            Requests.Add(new SentRequest(request.Method.Method, request.RequestUri!.AbsolutePath, body, request.Headers.Authorization?.ToString(),
                request.Headers.UserAgent.Count > 0, deviceId));
        }

        if (Down) throw new HttpRequestException("no route");
        var token = request.Headers.Authorization?.Parameter;
        var (status, json) = token is not null && Expired.Contains(token)
            ? (HttpStatusCode.Unauthorized, """{"errorCode":"RESOURCE_ACCESS_DENIED","error":"Not authenticated"}""")
            : Answer(request.RequestUri!.Host, request.RequestUri.AbsolutePath, body, deviceId);
        return new HttpResponseMessage(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private (HttpStatusCode, string) Answer(string host, string path, string body, string? deviceId) => host switch
    {
        "account.test" => Somfy(body),
        "overkiz.test" => Overkiz(Uri.UnescapeDataString(path["/api/".Length..])),
        _ => Toshiba(path, body, deviceId),
    };

    private (HttpStatusCode, string) Somfy(string body)
    {
        var good = body.Contains("grant_type=refresh_token", StringComparison.Ordinal)
            ? _signIns > 0 && body.Contains($"refresh_token={RefreshToken}&", StringComparison.Ordinal)
            : body.Contains("password=" + Uri.EscapeDataString(Password), StringComparison.Ordinal);
        if (!good) return (HttpStatusCode.BadRequest, """{"message":"error.invalid.grant"}""");
        _signIns++;
        return (HttpStatusCode.OK, $$"""{"access_token":"{{CurrentSomfyToken}}","expires_in":3600,"refresh_token":"{{RefreshToken}}"}""");
    }

    private (HttpStatusCode, string) Feed()
    {
        if (ListenerGone)
        {
            ListenerGone = false;
            return (HttpStatusCode.BadRequest, """{"errorCode":"UNSPECIFIED_ERROR","error":"No registered event listener"}""");
        }

        lock (Events) if (Events.TryDequeue(out var next)) return (HttpStatusCode.OK, next);
        return (HttpStatusCode.OK, QuietFeed || _fetches++ < 2 ? "[]" : $"[{ExecutionEnd}]");
    }

    private (HttpStatusCode, string) Overkiz(string path) => path switch
    {
        "setup/gateways" => (HttpStatusCode.OK, $$"""[{"gatewayId":"1234-5678-9012","alive":{{(BoxAlive ? "true" : "false")}}}]"""),
        "setup/devices" => (HttpStatusCode.OK, $$"""
            [
              {"deviceURL":"internal://1234-5678-9012/pod/0","label":"Box","uiClass":"Pod"},
              {"deviceURL":"io://1234-5678-9012/111","label":"Jalousie Wohnzimmer","available":true,
               "definition":{"uiClass":"ExteriorVenetianBlind","widgetName":"PositionableExteriorVenetianBlind",
                 "commands":[{"commandName":"up"},{"commandName":"down"},{"commandName":"identify"},{"commandName":"setClosureAndOrientation"}]},
               "states":[{"name":"core:ClosureState","type":1,"value":100},{"name":"core:SlateOrientationState","type":1,"value":50}]},
              {"deviceURL":"io://1234-5678-9012/222","label":"Fenster Bad","uiClass":"Window","available":true,
               "definition":{"commands":[{"commandName":"open"},{"commandName":"close"}]},"states":[]},
              {"deviceURL":"io://1234-5678-9012/333","label":"Rollladen Bad ","uiClass":"RollerShutter","available":true,
               "definition":{"commands":[{"commandName":"up"},{"commandName":"setClosure"},{"commandName":"my"},{"commandName":"setMemorized1Position"}]},
               "states":[{"name":"core:ClosureState","type":1,"value":{{ShutterClosure}}},{"name":"core:Memorized1PositionState","type":1,"value":70},{"name":"io:PriorityLockOriginatorState","type":3,"value":"unknown"}]},
              {"deviceURL":"ogp://1234-5678-9012/444","label":"OGP KNX Bridge","uiClass":"ProtocolGateway","available":true}
            ]
            """),
        "events/register" => (HttpStatusCode.OK, """{"id":"listener-1"}"""),
        "events/listener-1/fetch" => Feed(),
        "events/listener-1/unregister" => (HttpStatusCode.NoContent, ""),
        "exec/current/" + Execution => (HttpStatusCode.OK, Current),
        "history/executions" => (HttpStatusCode.OK, History),
        "setup/devices/io://1234-5678-9012/333/states/refresh" => (HttpStatusCode.OK, Asked()),
        "exec/apply" => (HttpStatusCode.OK, $$"""{"execId":"{{Execution}}"}"""),
        _ => (HttpStatusCode.NotFound, """{"errorCode":"INVALID_API_CALL","error":"No such resource"}"""),
    };

    private string Asked()
    {
        ShutterClosure = ShutterAsked ?? ShutterClosure;
        return "";
    }

    private (HttpStatusCode, string) Toshiba(string path, string body, string? deviceId)
    {
        if (deviceId is null || ToshibaBrakes)
            return (HttpStatusCode.TooManyRequests, """{"resObj":null,"isSuccess":false,"message":"Too many requests. Try again in 60 seconds.","statusCode":null}""");

        if (ToshibaRejections > 0)
        {
            ToshibaRejections--;
            return (HttpStatusCode.Forbidden, "<html>Forbidden</html>");
        }

        return path switch
        {
            "/api/Consumer/Login" => body.Contains(Password, StringComparison.Ordinal)
                ? Good($$"""{"access_token":"{{ToshibaToken}}","token_type":"bearer","consumerId":"consumer-1"}""")
                : (HttpStatusCode.OK, """{"IsSuccess":false,"StatusCode":"InvalidUserNameorPassword","Message":"x"}"""),
            "/api/AC/GetConsumerACMapping" => Good(
                $$"""[{"ACList":[{"Id":"ac-1","DeviceUniqueId":"unit-1","Name":"Schlafzimmer","ACStateData":"{{ToshibaState}}","FirmwareVersion":"3.0","MeritFeature":"0000","ACModelId":"2"}]}]"""),
            "/api/AC/GetCurrentACState" => Good($$"""{"ACStateData":"{{ToshibaState}}"}"""),
            "/api/Consumer/RegisterMobileDevice" when !body.Contains($"\"{Mail}_{deviceId}\"", StringComparison.Ordinal)
                => (HttpStatusCode.OK, """{"IsSuccess":false,"StatusCode":"InvalidInput","Message":"Invalid Inputs"}"""),
            "/api/Consumer/RegisterMobileDevice" => Good($$"""{"SasToken":"{{SasToken}}"}"""),
            _ => (HttpStatusCode.NotFound, "{}"),
        };
    }

    private static (HttpStatusCode, string) Good(string result) => (HttpStatusCode.OK, $$"""{"IsSuccess":true,"StatusCode":"Success","ResObj":{{result}}}""");
}

/// <summary>Toshiba's Azure IoT Hub with one air conditioner behind it: checks the sign-in, takes commands and reports the new state.</summary>
public sealed class FakeHub : IAsyncDisposable
{
    private readonly MqttServer _server;
    private readonly FakeClouds _clouds;
    private readonly int _port;

    private FakeHub(FakeClouds clouds)
    {
        _clouds = clouds;
        using (var probe = new TcpListener(IPAddress.Loopback, 0))
        {
            probe.Start();
            _port = ((IPEndPoint)probe.LocalEndpoint).Port;
        }

        _server = new MqttServerFactory().CreateMqttServer(new MqttServerOptionsBuilder()
            .WithDefaultEndpoint().WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(_port).Build());
        _server.ValidatingConnectionAsync += e =>
        {
            SignIn = (e.ClientId, e.UserName, e.Password);
            return Task.CompletedTask;
        };
        _server.InterceptingPublishAsync += OnPublishAsync;
    }

    public (string Client, string User, string Password) SignIn { get; private set; }
    public List<(string Topic, string Body)> Messages { get; } = [];
    public List<string> Answers { get; } = [];

    /// <summary>False: the unit does what it is told but does not report it.</summary>
    public bool Reports { get; set; } = true;

    /// <summary>False: commands get lost.</summary>
    public bool Obeys { get; set; } = true;

    public IEnumerable<int?> Targets => Messages.Select(m =>
        ToshibaState.Parse(JsonDocument.Parse(m.Body).RootElement.GetProperty("payload").GetProperty("data").GetString()!).TargetTemperature);

    public static async Task<FakeHub> StartAsync(FakeClouds clouds)
    {
        var hub = new FakeHub(clouds);
        await hub._server.StartAsync();
        return hub;
    }

    public Task<ToshibaLink> OpenAsync(ToshibaLinkAccess access, CancellationToken ct)
        => ToshibaLink.OpenAsync(access, [("Test", o => o.WithTcpServer("127.0.0.1", _port))], ct);

    public async ValueTask DisposeAsync()
    {
        await _server.StopAsync();
        _server.Dispose();
    }

    private async Task OnPublishAsync(InterceptingPublishEventArgs e)
    {
        var topic = e.ApplicationMessage.Topic;
        if (topic.StartsWith("$iothub/methods/res/", StringComparison.Ordinal)) lock (Answers) Answers.Add(topic);
        if (!topic.StartsWith("devices/", StringComparison.Ordinal)) return;

        var body = Encoding.UTF8.GetString(e.ApplicationMessage.Payload.ToArray());
        lock (Messages) Messages.Add((topic, body));
        if (!Obeys) return;

        var command = ToshibaState.Parse(JsonDocument.Parse(body).RootElement.GetProperty("payload").GetProperty("data").GetString()!);
        _clouds.ToshibaState = ToshibaState.Parse(_clouds.ToshibaState).With(command).ToHex();
        if (!Reports) return;

        var report = $$$"""{"cmd":"CMD_FCU_FROM_AC","sourceId":"unit-1","messageId":"1","targetId":[],"timeStamp":"0","payload":{"data":"{{{_clouds.ToshibaState}}}"}}""";
        await _server.InjectApplicationMessage(new InjectedMqttApplicationMessage(new MqttApplicationMessageBuilder()
            .WithTopic("$iothub/methods/POST/smmobile/?$rid=7").WithPayload(report).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce).Build())
        { SenderClientId = "hub" });
    }
}
