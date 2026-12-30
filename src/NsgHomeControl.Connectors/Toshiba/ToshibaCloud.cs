using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NsgHomeControl.Connectors.Toshiba;

public sealed record ToshibaDevice(string Id, string UniqueId, string Name, string Firmware, string Model, ToshibaState State)
{
    /// <summary>Which extras the unit has: 16 bits as four hex digits.</summary>
    public string Merit { get; init; } = "0000";
}

/// <summary>A sign-in that can be used again; Toshiba's token lives long, and signing in too often is what gets an account turned away.</summary>
public sealed record ToshibaSession(string TokenType, string Token, string ConsumerId);

/// <summary>
/// The web interface behind the app "Toshiba Home AC Control": sign-in, units, states. Commands and live changes go through
/// <see cref="ToshibaLink"/>. Unofficial, learned from Toshiba-AC-control (Apache 2.0, https://github.com/KaSroka/Toshiba-AC-control).
/// </summary>
public sealed class ToshibaCloud(HttpClient http, Uri? address = null, IReadOnlyList<TimeSpan>? waits = null)
{
    // Toshiba's firewall answers 403 now and then and more often to whoever keeps asking: few attempts, growing pauses.
    // No User-Agent on purpose: the firewall turned away requests that posed as a browser (December 2026).
    private readonly IReadOnlyList<TimeSpan> _waits = waits ?? [TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];
    private readonly Uri _address = address ?? new Uri("https://mobileapi.toshibahomeaccontrols.com/");
    private AuthenticationHeaderValue? _authorization;
    private string? _consumerId;
    private string? _user;

    // Since July 2026 Toshiba answers 429 to every sign-in without a Device-ID. nsgHomeControl sends one of its own, always the same for an account,
    // and registers under it: the account sees one more device, not a new one with every start.
    private string? _deviceId;

    /// <summary>How often the firewall turned a request away in this session.</summary>
    public int Rejections { get; private set; }

    public async Task SignInAsync(string user, string password, CancellationToken ct)
    {
        Name(user);
        _authorization = null;
        var result = await CallAsync(HttpMethod.Post, "api/Consumer/Login", new JsonObject { ["Username"] = user, ["Password"] = password }, ct);
        _authorization = new AuthenticationHeaderValue(result.Text("token_type") ?? "Bearer", result.Text("access_token") ?? throw Missing("Token"));
        _consumerId = result.Text("consumerId") ?? throw Missing("Kontokennung");
    }

    /// <summary>Goes on with an earlier sign-in; whether it still counts shows with the first request (<see cref="CloudFailure.SignedOut"/>).</summary>
    public void Resume(string user, ToshibaSession session)
    {
        Name(user);
        _authorization = new AuthenticationHeaderValue(session.TokenType, session.Token);
        _consumerId = session.ConsumerId;
    }

    public ToshibaSession Session => new(_authorization!.Scheme, _authorization.Parameter!, _consumerId!);

    private void Name(string user)
    {
        _user = user;
        _deviceId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("nsgHomeControl:" + user.ToLowerInvariant())))[..16];
    }

    public async Task<IReadOnlyList<ToshibaDevice>> GetDevicesAsync(CancellationToken ct)
    {
        JsonElement? groups = await CallAsync(HttpMethod.Get, $"api/AC/GetConsumerACMapping?consumerId={Uri.EscapeDataString(_consumerId!)}", null, ct);
        return [.. groups.Items().SelectMany(g => g.Get("ACList").Items()).Select(d => new ToshibaDevice(
            d.Text("Id") ?? throw Missing("Gerätekennung"),
            d.Text("DeviceUniqueId") ?? throw Missing("Gerätekennung"),
            d.Text("Name") ?? "(ohne Namen)",
            d.Text("FirmwareVersion") ?? "?",
            d.Text("ACModelId") ?? "?",
            ReadState(d))
        {
            Merit = d.Text("MeritFeature") ?? "0000",
        })];
    }

    public async Task<ToshibaState> GetStateAsync(string deviceId, CancellationToken ct)
        => ReadState(await CallAsync(HttpMethod.Get,
            $"api/AC/GetCurrentACState?ACId={Uri.EscapeDataString(deviceId)}&consumerId={Uri.EscapeDataString(_consumerId!)}", null, ct));

    /// <summary>
    /// Registers nsgHomeControl like one more phone of the account and returns the access to the live connection. The same name every time, so no
    /// list of dead phones grows in the account.
    /// </summary>
    public async Task<ToshibaLinkAccess> RegisterAsync(CancellationToken ct)
    {
        var result = await CallAsync(HttpMethod.Post, "api/Consumer/RegisterMobileDevice",
            new JsonObject { ["DeviceID"] = $"{_user}_{_deviceId}", ["DeviceType"] = "1", ["Username"] = _user }, ct);
        return ToshibaLinkAccess.FromToken(result.Text("SasToken") ?? throw Missing("Zugang zur Live-Verbindung"));
    }

    private async Task<JsonElement> CallAsync(HttpMethod method, string path, JsonNode? body, CancellationToken ct)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, new Uri(_address, path));
            request.Headers.Authorization = _authorization;
            request.Headers.Add("Device-ID", _deviceId);
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            var (status, text) = await SendAsync(request, ct);
            if (status == HttpStatusCode.Forbidden)
            {
                Rejections++;
                if (attempt >= _waits.Count)
                    throw new CloudException(CloudFailure.Rejected, $"Toshiba weist die Anfragen dieses Rechners ab (HTTP 403, {attempt + 1} Versuche).");
                await Task.Delay(_waits[attempt], ct);
                continue;
            }

            if (status == HttpStatusCode.Unauthorized && _authorization is not null)
                throw new CloudException(CloudFailure.SignedOut, "Die gespeicherte Toshiba-Anmeldung ist abgelaufen.");
            if ((int)status >= 500) throw new CloudException(CloudFailure.Unavailable, $"Die Toshiba-Cloud ist gestört (HTTP {(int)status}).");
            if (status == HttpStatusCode.TooManyRequests)
                throw new CloudException(CloudFailure.Rejected, $"Toshiba nimmt die Anfrage nicht an (HTTP 429{Reason(Json.TryParse(text))}).");
            if (Json.TryParse(text) is not { ValueKind: JsonValueKind.Object } json)
                throw new CloudException(CloudFailure.Unexpected, $"Toshiba antwortet nicht wie erwartet (HTTP {(int)status}).");
            if (json.Get("IsSuccess") is { ValueKind: JsonValueKind.True } && json.Get("ResObj") is { } result) return result;
            if (json.Text("StatusCode") == "InvalidUserNameorPassword")
                throw new CloudException(CloudFailure.BadCredentials, "Toshiba kennt diese Kombination aus Benutzername und Passwort nicht.");
            throw new CloudException(CloudFailure.Unexpected,
                $"Toshiba lehnt die Anfrage ab (HTTP {(int)status}, {json.Text("StatusCode") ?? json.Text("errorCode") ?? "ohne Angabe"}{Reason(json)}).");
        }
    }

    /// <summary>What Toshiba itself says about a refusal; the firewall writes its names in lower case.</summary>
    private static string Reason(JsonElement? json)
    {
        var text = json is { ValueKind: JsonValueKind.Object } j ? j.Text("Message") ?? j.Text("message") : null;
        return string.IsNullOrWhiteSpace(text) ? "" : ": " + (text.Length > 120 ? text[..120] + " …" : text).Trim();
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

    private static ToshibaState ReadState(JsonElement element)
    {
        try
        {
            return ToshibaState.Parse(element.Text("ACStateData") ?? throw Missing("Gerätezustand"));
        }
        catch (FormatException ex)
        {
            throw new CloudException(CloudFailure.Unexpected, "Toshiba liefert den Gerätezustand in einem unbekannten Format.", ex);
        }
    }

    private static CloudException Missing(string what) => new(CloudFailure.Unexpected, $"In der Antwort von Toshiba fehlt: {what}.");
}
