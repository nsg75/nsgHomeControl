using System.Globalization;
using System.Text.Json;

namespace NsgHome.Connectors.Weather;

/// <summary>What the model says: now and for the coming hours.</summary>
/// <param name="Hours">The gusts hour by hour from now on (km/h).</param>
public sealed record Forecast(double? Temperature, int? Code, bool IsDay, double? Wind, double? Gust, double? MaxToday, double? MinToday,
    DateTimeOffset? Sunrise, DateTimeOffset? Sunset, IReadOnlyList<(DateTimeOffset At, double Gust)> Hours);

/// <summary>What the nearest station of the DWD measured.</summary>
public sealed record Measurement(string Station, double DistanceKm, DateTimeOffset At, double? Temperature, double? Wind, double? Gust);

/// <summary>An official warning of the DWD.</summary>
public sealed record WeatherAlert(string Id, string Event, string Headline, string? Text, string Severity, DateTimeOffset? From, DateTimeOffset? Until);

public sealed record PlaceHit(string Name, string Region, double Latitude, double Longitude);

/// <summary>Coordinates as the weather services get them: rounded to about a kilometre, so they do not name the house.</summary>
internal static class Coordinates
{
    public static string Rounded(double value) => Math.Round(value, 2).ToString("0.00", CultureInfo.InvariantCulture);
}

/// <summary>Open-Meteo with the DWD's ICON model (free for private use, to be named as the source; https://open-meteo.com).</summary>
public sealed class OpenMeteo(HttpClient http, Uri? forecast = null, Uri? search = null)
{
    private readonly Uri _forecast = forecast ?? new Uri("https://api.open-meteo.com/v1/dwd-icon");
    private readonly Uri _search = search ?? new Uri("https://geocoding-api.open-meteo.com/v1/search");

    public async Task<Forecast> GetForecastAsync(double latitude, double longitude, DateTimeOffset now, CancellationToken ct)
    {
        var json = await Web.GetAsync(http, new Uri(_forecast, $"?latitude={Coordinates.Rounded(latitude)}&longitude={Coordinates.Rounded(longitude)}"
            + "&current=temperature_2m,weather_code,is_day,wind_speed_10m,wind_gusts_10m&hourly=wind_gusts_10m"
            + "&daily=temperature_2m_max,temperature_2m_min,sunrise,sunset&timezone=auto&timeformat=unixtime&forecast_days=2"), "Open-Meteo", ct);
        var current = json.Get("current") ?? throw Web.Strange("Open-Meteo");
        var daily = json.Get("daily") ?? default;
        var hourly = json.Get("hourly") ?? default;
        var gusts = hourly.Get("wind_gusts_10m").Items().ToList();
        var hours = hourly.Get("time").Items().Select((t, i) => (At: Web.Unix(t), Gust: i < gusts.Count ? Web.Number(gusts[i]) : null))
            // The value of an hour is the strongest gust of the hour before it.
            .Where(h => h.At is { } at && h.Gust is not null && at > now && at <= now.AddHours(24)).Select(h => (h.At!.Value, h.Gust!.Value)).ToList();
        return new Forecast(current.Number("temperature_2m"), (int?)current.Number("weather_code"), current.Number("is_day") != 0,
            current.Number("wind_speed_10m"), current.Number("wind_gusts_10m"), First(daily, "temperature_2m_max"), First(daily, "temperature_2m_min"),
            FirstTime(daily, "sunrise"), FirstTime(daily, "sunset"), hours);
    }

    /// <summary>Places in Germany by name or postal code (the warnings come from the DWD, so nothing else makes sense).</summary>
    public async Task<IReadOnlyList<PlaceHit>> SearchAsync(string text, CancellationToken ct)
    {
        var json = await Web.GetAsync(http, new Uri(_search, $"?name={Uri.EscapeDataString(text)}&count=8&language=de&format=json&countryCode=DE"), "Open-Meteo", ct);
        return [.. json.Get("results").Items().Where(r => r.Number("latitude") is not null && r.Number("longitude") is not null).Select(r => new PlaceHit(
            r.Text("name") ?? text,
            string.Join(", ", new[] { r.Text("admin3"), r.Text("admin1") }.Where(p => !string.IsNullOrEmpty(p)).Distinct()),
            r.Number("latitude")!.Value, r.Number("longitude")!.Value))];
    }

    private static double? First(JsonElement daily, string name) => daily.Get(name).Items().Select(e => Web.Number(e)).FirstOrDefault();

    private static DateTimeOffset? FirstTime(JsonElement daily, string name) => daily.Get(name).Items().Select(e => Web.Unix(e)).FirstOrDefault();
}

/// <summary>Bright Sky: the open data of the DWD, measurements and official warnings (https://brightsky.dev).</summary>
public sealed class BrightSky(HttpClient http, Uri? address = null)
{
    private readonly Uri _address = address ?? new Uri("https://api.brightsky.dev/");

    public async Task<Measurement?> GetCurrentAsync(double latitude, double longitude, CancellationToken ct)
    {
        var json = await Web.GetAsync(http, new Uri(_address, $"current_weather?lat={Coordinates.Rounded(latitude)}&lon={Coordinates.Rounded(longitude)}"), "Bright Sky", ct);
        if (json.Get("weather") is not { } weather || !Web.Time(weather, "timestamp", out var at)) return null;
        var source = json.Get("sources").Items().FirstOrDefault(s => s.Text("id") == weather.Text("source_id"));
        // The strongest gust of the last ten to sixty minutes.
        var gust = new[] { "wind_gust_speed_10", "wind_gust_speed_30", "wind_gust_speed_60" }.Select(n => weather.Number(n)).Max();
        return new Measurement(source.Text("station_name") ?? "Station des DWD", (source.Number("distance") ?? 0) / 1000, at,
            weather.Number("temperature"), weather.Number("wind_speed_10"), gust);
    }

    public async Task<IReadOnlyList<WeatherAlert>> GetAlertsAsync(double latitude, double longitude, CancellationToken ct)
    {
        var json = await Web.GetAsync(http, new Uri(_address, $"alerts?lat={Coordinates.Rounded(latitude)}&lon={Coordinates.Rounded(longitude)}"), "Bright Sky", ct);
        if (json.Get("alerts") is not { ValueKind: JsonValueKind.Array }) throw Web.Strange("Bright Sky");
        return [.. json.Get("alerts").Items().Where(a => a.Text("status") is null or "actual").Select(a => new WeatherAlert(
            a.Text("alert_id") ?? a.Text("id") ?? "",
            a.Text("event_de") ?? a.Text("event_en") ?? "Warnung",
            a.Text("headline_de") ?? a.Text("headline_en") ?? "Amtliche Warnung",
            a.Text("description_de") ?? a.Text("description_en"),
            a.Text("severity") ?? "minor",
            Web.Time(a, "onset", out var from) ? from : null,
            Web.Time(a, "expires", out var until) ? until : null))];
    }
}

/// <summary>What both services share.</summary>
internal static class Web
{
    public static async Task<JsonElement> GetAsync(HttpClient http, Uri address, string name, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(address, ct);
            if (!response.IsSuccessStatusCode)
            {
                throw new CloudException((int)response.StatusCode == 429 ? CloudFailure.Rejected : CloudFailure.Unavailable,
                    $"{name} antwortet mit einem Fehler (HTTP {(int)response.StatusCode}).");
            }

            return Json.TryParse(await response.Content.ReadAsStringAsync(ct)) ?? throw Strange(name);
        }
        catch (Exception ex) when (ex is HttpRequestException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            throw new CloudException(CloudFailure.Unavailable, $"{name} antwortet nicht.", ex);
        }
    }

    public static CloudException Strange(string name) => new(CloudFailure.Unexpected, $"{name} antwortet nicht wie erwartet.");

    public static double? Number(this JsonElement element, string name) => element.Get(name) is { } value ? Number(value) : null;

    public static double? Number(JsonElement value) => value.ValueKind == JsonValueKind.Number ? value.GetDouble() : null;

    public static DateTimeOffset? Unix(JsonElement value) => Number(value) is { } seconds ? DateTimeOffset.FromUnixTimeSeconds((long)seconds) : null;

    public static bool Time(JsonElement element, string name, out DateTimeOffset value)
        => DateTimeOffset.TryParse(element.Text(name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out value);
}
