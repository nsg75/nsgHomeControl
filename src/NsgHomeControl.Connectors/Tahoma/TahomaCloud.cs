using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NsgHomeControl.Connectors.Tahoma;

/// <summary>The addresses of the Somfy cloud for Europe; a test puts its own here.</summary>
public sealed record TahomaEndpoints(Uri Account, Uri Api)
{
    public static readonly TahomaEndpoints Europe = new(
        new Uri("https://accounts.somfy.com/"),
        new Uri("https://ha101-1.overkiz.com/enduser-mobile-web/enduserAPI/"));
}

public sealed record TahomaDevice(
    string Url,
    string Label,
    string UiClass,
    string Widget,
    bool Available,
    IReadOnlySet<string> Commands,
    IReadOnlyDictionary<string, string> States)
{
    /// <summary>The radio of the device: <c>io</c>, <c>rts</c>, <c>internal</c> ...</summary>
    public string Protocol => Url.Split(':', 2)[0];

    public string? State(string name) => States.GetValueOrDefault(name);
}

public sealed record TahomaCommand(string Name, params object[] Parameters);

/// <summary>What the cloud says about an execution when it is asked.</summary>
/// <param name="State">COMPLETED, FAILED or what it is doing; null: the cloud does not know it.</param>
/// <param name="Running">It is still on the list of those that run.</param>
public sealed record TahomaExecution(string? State, string? FailureType, bool Running);

/// <summary>One line of the event feed; only the fields nsgHomeControl uses.</summary>
public sealed record TahomaEvent(string Name, string? ExecutionId, string? NewState, string? FailureType, string? DeviceUrl)
{
    /// <summary>The values a device reports with this line; empty for every other kind of line.</summary>
    public IReadOnlyDictionary<string, string> States { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// The cloud behind the TaHoma app (Overkiz), the way Home Assistant uses it. Unofficial: the calls and the client id were learned from
/// python-overkiz-api (MIT, https://github.com/iMicknl/python-overkiz-api).
/// </summary>
public sealed class TahomaCloud(HttpClient http, TahomaEndpoints? endpoints = null, TimeProvider? time = null)
{
    /// <summary>The event feed is gone (it ends after ten minutes without a call): open a new one and read the states again.</summary>
    public const string ListenerGone = "listener-gone";

    // The TaHoma app carries this pair for every user; it says which app is asking and protects nothing.
    private const string ClientId = "0d8e920c-1478-11e7-a377-02dd59bd3041_1ewvaqmclfogo4kcsoo0c8k4kso884owg08sg8c40sk4go4ksg";
    private const string ClientSecret = "12k73w1n540g8o4cokg0cw84cog840k84cwggscwg884004kgk";

    private readonly TahomaEndpoints _endpoints = endpoints ?? TahomaEndpoints.Europe;
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly SemaphoreSlim _renewing = new(1, 1);
    private string? _token;
    private string? _refreshToken;
    private DateTimeOffset _expires = DateTimeOffset.MaxValue;

    /// <summary>
    /// Told every new refresh token. With it the next start needs no password; Somfy hands out a new one each time and the old one is dead,
    /// so it has to be kept at once.
    /// </summary>
    public Action<string?>? RefreshTokenChanged { get; set; }

    /// <summary>Signs in once. Never repeated here: several wrong attempts lock the account.</summary>
    public Task SignInAsync(string user, string password, CancellationToken ct) => TokenAsync(new Dictionary<string, string>
    {
        ["grant_type"] = "password",
        ["username"] = user,
        ["password"] = password,
    }, new CloudException(CloudFailure.BadCredentials, "Somfy kennt diese Kombination aus E-Mail und Passwort nicht."), ct);

    /// <summary>Signs in with the token of an earlier session; <see cref="CloudFailure.SignedOut"/> when it ran out (after about 14 days).</summary>
    public Task ResumeAsync(string refreshToken, CancellationToken ct) => TokenAsync(new Dictionary<string, string>
    {
        ["grant_type"] = "refresh_token",
        ["refresh_token"] = refreshToken,
    }, new CloudException(CloudFailure.SignedOut, "Die gespeicherte Somfy-Anmeldung ist abgelaufen."), ct);

    private async Task TokenAsync(Dictionary<string, string> form, CloudException refused, CancellationToken ct)
    {
        form["client_id"] = ClientId;
        form["client_secret"] = ClientSecret;
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_endpoints.Account, "oauth/oauth/v2/token/jwt"));
        request.Content = new FormUrlEncodedContent(form);
        var (status, body) = await SendAsync(request, ct);
        var json = Json.TryParse(body);
        if (json?.Text("access_token") is { Length: > 0 } token)
        {
            _token = token;
            _refreshToken = json?.Text("refresh_token");
            _expires = int.TryParse(json?.Text("expires_in"), out var seconds) ? _time.GetUtcNow().AddSeconds(seconds - 60) : DateTimeOffset.MaxValue;
            RefreshTokenChanged?.Invoke(_refreshToken);
            return;
        }

        if ((int)status >= 500) throw new CloudException(CloudFailure.Unavailable, $"Die Somfy-Anmeldung ist gestört (HTTP {(int)status}).");
        if (json?.Text("message") == "error.invalid.grant") throw refused;
        if (status is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            throw new CloudException(CloudFailure.Rejected, $"Somfy weist die Anmeldung ab (HTTP {(int)status}).");
        throw new CloudException(CloudFailure.Unexpected, $"Unerwartete Antwort der Somfy-Anmeldung (HTTP {(int)status}).");
    }

    public async Task<int> CountGatewaysAsync(CancellationToken ct) => ((JsonElement?)await CallAsync(HttpMethod.Get, "setup/gateways", null, ct)).Items().Count();

    /// <summary>Whether a box at home is connected to the cloud. Without one the cloud still answers, but nothing moves.</summary>
    public async Task<bool> IsBoxOnlineAsync(CancellationToken ct)
        => ((JsonElement?)await CallAsync(HttpMethod.Get, "setup/gateways", null, ct)).Items().Any(g => g.Get("alive") is not { ValueKind: JsonValueKind.False });

    public async Task<IReadOnlyList<TahomaDevice>> GetDevicesAsync(CancellationToken ct)
        => [.. ((JsonElement?)await CallAsync(HttpMethod.Get, "setup/devices", null, ct)).Items().Select(ReadDevice)];

    /// <summary>Opens the event feed; the id belongs to this session.</summary>
    public async Task<string> RegisterListenerAsync(CancellationToken ct)
        => (await CallAsync(HttpMethod.Post, "events/register", null, ct)).Text("id")
           ?? throw new CloudException(CloudFailure.Unexpected, "TaHoma hat keine Kennung für den Ereignis-Abruf geliefert.");

    /// <summary>What happened since the last call. The cloud allows one call per second.</summary>
    public async Task<IReadOnlyList<TahomaEvent>> FetchEventsAsync(string listenerId, CancellationToken ct)
        => [.. ((JsonElement?)await CallAsync(HttpMethod.Post, $"events/{Uri.EscapeDataString(listenerId)}/fetch", null, ct)).Items().Select(e => new TahomaEvent(
            e.Text("name") ?? "", e.Text("execId"), e.Text("newState"), e.Text("failureType"), e.Text("deviceURL"))
        {
            States = ReadStates(e.Get("deviceStates")),
        })];

    public Task UnregisterListenerAsync(string listenerId, CancellationToken ct)
        => CallAsync(HttpMethod.Post, $"events/{Uri.EscapeDataString(listenerId)}/unregister", null, ct);

    /// <summary>
    /// Sends the commands for one device and returns the id of the execution. Not repeated after a timeout: the cloud may have taken the
    /// command already.
    /// </summary>
    public Task<string> ExecuteAsync(string label, string deviceUrl, IEnumerable<TahomaCommand> commands, CancellationToken ct)
        => ExecuteAsync(label, [(deviceUrl, [.. commands])], ct);

    /// <summary>The same for several devices in one execution: the box takes only about ten executions at a time.</summary>
    public async Task<string> ExecuteAsync(string label, IReadOnlyList<(string DeviceUrl, IReadOnlyList<TahomaCommand> Commands)> actions, CancellationToken ct)
    {
        var body = new JsonObject
        {
            ["label"] = label,
            ["actions"] = new JsonArray([.. actions.Select(a => (JsonNode)new JsonObject
            {
                ["deviceURL"] = a.DeviceUrl,
                ["commands"] = new JsonArray([.. a.Commands.Select(c => (JsonNode)new JsonObject
                {
                    ["name"] = c.Name,
                    ["parameters"] = new JsonArray([.. c.Parameters.Select(p => JsonSerializer.SerializeToNode(p))]),
                })]),
            })]),
        };
        return (await CallAsync(HttpMethod.Post, "exec/apply", body, ct)).Text("execId")
               ?? throw new CloudException(CloudFailure.Unexpected, "TaHoma hat den Befehl nicht bestätigt.");
    }

    /// <summary>Asks the motor how it stands. The answer comes with the events, if the motor gives one.</summary>
    public Task RefreshDeviceAsync(string deviceUrl, CancellationToken ct)
        => CallAsync(HttpMethod.Post, $"setup/devices/{Uri.EscapeDataString(deviceUrl)}/states/refresh", null, ct);

    /// <summary>How an execution stands or ended, for when the event feed does not say it.</summary>
    public async Task<TahomaExecution> FindExecutionAsync(string id, CancellationToken ct)
    {
        CloudException? refused = null;
        try
        {
            var running = await CallAsync(HttpMethod.Get, $"exec/current/{Uri.EscapeDataString(id)}", null, ct);
            if ((running.Text("state") ?? running.Text("id")) is { } state) return new TahomaExecution(state, null, true);
        }
        catch (CloudException ex) when (ex.Failure == CloudFailure.Unexpected)
        {
            refused = ex;
        }

        var past = ((JsonElement?)await CallAsync(HttpMethod.Get, "history/executions", null, ct)).Items().FirstOrDefault(e => e.Text("id") == id);
        if (past.Text("state") is null && refused is not null) throw refused;
        return new TahomaExecution(past.Text("state"), past.Text("failureType"), false);
    }

    private async Task<JsonElement> CallAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        for (var renewed = false; ; renewed = true)
        {
            var token = _token ?? throw new InvalidOperationException("Sign in first.");
            if (_time.GetUtcNow() >= _expires) token = await RenewAsync(token, ct);

            using var request = new HttpRequestMessage(method, new Uri(_endpoints.Api, path));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            var (status, text) = await SendAsync(request, ct);
            var json = Json.TryParse(text);
            if (status is HttpStatusCode.OK or HttpStatusCode.NoContent) return json ?? default;

            var failure = Failure(status, json);
            if (failure.Failure != CloudFailure.SignedOut || renewed) throw failure;
            // Turned away at the door, so nothing was carried out: the same request once more with a new token.
            await RenewAsync(token, ct);
        }
    }

    /// <summary>Exchanges a token that ran out, once, also when several calls notice it at the same time.</summary>
    private async Task<string> RenewAsync(string expired, CancellationToken ct)
    {
        await _renewing.WaitAsync(ct);
        try
        {
            if (_token != expired) return _token!;
            await ResumeAsync(_refreshToken ?? throw new CloudException(CloudFailure.SignedOut, "Die Somfy-Anmeldung ist abgelaufen."), ct);
            return _token;
        }
        finally
        {
            _renewing.Release();
        }
    }

    private static CloudException Failure(HttpStatusCode status, JsonElement? json)
    {
        var code = json?.Text("errorCode") ?? "";
        var error = json?.Text("error") ?? "";
        var detail = code.Length > 0 ? $"{code}: {error}" : $"HTTP {(int)status}";
        if (code is "QUOTA_EXCEEDED" or "EXEC_QUEUE_FULL" || error.Contains("Too many", StringComparison.OrdinalIgnoreCase)
            || status == HttpStatusCode.TooManyRequests)
        {
            return new CloudException(CloudFailure.Rejected, $"TaHoma bremst die Anfragen ({detail}).");
        }

        if (error.Contains("No such user account", StringComparison.OrdinalIgnoreCase))
            return new CloudException(CloudFailure.Unexpected, "Die Anmeldung klappt, aber zu diesem Somfy-Konto gehört keine TaHoma-Box in Europa.");
        if (error.Contains("Not authenticated", StringComparison.OrdinalIgnoreCase) || status == HttpStatusCode.Unauthorized)
            return new CloudException(CloudFailure.SignedOut, "Die Somfy-Anmeldung ist abgelaufen.");
        if (error.Contains("event listener", StringComparison.OrdinalIgnoreCase))
            return new CloudException(CloudFailure.Unexpected, "Der Ereignis-Abruf von TaHoma ist abgelaufen.") { Code = ListenerGone };
        return (int)status >= 500
            ? new CloudException(CloudFailure.Unavailable, $"Die TaHoma-Cloud ist gestört ({detail}).")
            : new CloudException(CloudFailure.Unexpected, $"TaHoma lehnt die Anfrage ab ({detail}).");
    }

    private async Task<(HttpStatusCode Status, string Body)> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        try
        {
            using var response = await http.SendAsync(request, ct);
            return (response.StatusCode, await response.Content.ReadAsStringAsync(ct));
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new CloudException(CloudFailure.Unavailable, $"{request.RequestUri!.Host} antwortet nicht.", ex);
        }
    }

    private static TahomaDevice ReadDevice(JsonElement device)
    {
        var definition = device.Get("definition") ?? default;
        return new TahomaDevice(
            device.Text("deviceURL") ?? "",
            device.Text("label") ?? "(ohne Namen)",
            device.Text("uiClass") ?? definition.Text("uiClass") ?? "?",
            device.Text("widget") ?? definition.Text("widgetName") ?? "?",
            device.Get("available") is not { ValueKind: JsonValueKind.False },
            definition.Get("commands").Items().Select(c => c.Text("commandName") ?? "").Where(n => n.Length > 0).ToHashSet(),
            ReadStates(device.Get("states")));
    }

    private static Dictionary<string, string> ReadStates(JsonElement? states)
        => states.Items().Where(s => s.Text("name") is not null).GroupBy(s => s.Text("name")!).ToDictionary(g => g.Key, g => g.Last().Text("value") ?? "");
}
