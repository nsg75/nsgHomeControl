using System.Net;
using System.Text;
using NsgHome.Connectors;
using NsgHome.Connectors.Weather;

namespace NsgHome.Tests;

/// <summary>Answers every request with the text for its path and keeps the addresses.</summary>
public sealed class CannedWeb(Dictionary<string, string> answers, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
{
    public List<Uri> Addresses { get; } = [];

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        lock (Addresses) Addresses.Add(request.RequestUri!);
        var found = answers.FirstOrDefault(a => request.RequestUri!.AbsolutePath.EndsWith(a.Key, StringComparison.Ordinal)).Value;
        return Task.FromResult(new HttpResponseMessage(found is null ? HttpStatusCode.NotFound : status) { Content = new StringContent(found ?? "", Encoding.UTF8, "application/json") });
    }
}

public class WeatherTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.FromUnixTimeSeconds(1_800_000_000);

    private const string Alerts = """
        {"alerts":[
          {"id":1,"alert_id":"a","status":"actual","severity":"severe","event_de":"STURMBÖEN","headline_de":"Amtliche WARNUNG vor STURMBÖEN","description_de":"Böen bis 80 km/h.","onset":"2027-01-15T09:00:00+00:00","expires":"2027-01-15T18:00:00+00:00"},
          {"id":2,"alert_id":"b","status":"test","headline_de":"Probe"}]}
        """;

    private static WeatherReport Report(DateTimeOffset at, double? model = null, double? measured = null, TimeSpan? age = null, params double[] hours) => new(at,
        new Forecast(10, 3, true, 5, model, 12, 4, null, null, [.. hours.Select((g, i) => (at.AddHours(i + 1), g))]),
        measured is null ? null : new Measurement("Station", 3, at - (age ?? TimeSpan.Zero), 11, 5, measured), [], []);

    [Fact]
    public async Task Reads_the_forecast_and_tells_only_the_rough_position()
    {
        var web = new CannedWeb(new() { ["dwd-icon"] = $$$"""
            {"current":{"time":1800000000,"temperature_2m":7.6,"weather_code":61,"is_day":0,"wind_speed_10m":12.1,"wind_gusts_10m":31.0},
             "hourly":{"time":[{{{Now.ToUnixTimeSeconds() - 3600}}},{{{Now.ToUnixTimeSeconds() + 3600}}},{{{Now.ToUnixTimeSeconds() + 7200}}}],"wind_gusts_10m":[99,40.5,null]},
             "daily":{"time":[1799971200],"temperature_2m_max":[9.1],"temperature_2m_min":[-1.4],"sunrise":[1799996400],"sunset":[1800025200]}}
            """ });
        var forecast = await new OpenMeteo(new HttpClient(web)).GetForecastAsync(52.516274, 13.377704, Now, CancellationToken.None);
        Assert.Equal((7.6, 61, false, 31.0), (forecast.Temperature, forecast.Code, forecast.IsDay, forecast.Gust));
        Assert.Equal([(Now.AddHours(1), 40.5)], forecast.Hours);
        Assert.Equal(-1.4, forecast.MinToday);
        Assert.Contains("latitude=52.52&longitude=13.38", web.Addresses.Single().Query);
    }

    [Fact]
    public async Task Reads_warnings_and_leaves_out_tests()
    {
        var alerts = await new BrightSky(new HttpClient(new CannedWeb(new() { ["alerts"] = Alerts }))).GetAlertsAsync(52.5, 13.4, CancellationToken.None);
        Assert.Equal(("Amtliche WARNUNG vor STURMBÖEN", "severe"), (alerts.Single().Headline, alerts.Single().Severity));
    }

    [Fact]
    public async Task No_warnings_and_no_answer_are_two_different_things()
    {
        Assert.Empty(await new BrightSky(new HttpClient(new CannedWeb(new() { ["alerts"] = """{"alerts":[]}""" }))).GetAlertsAsync(52.5, 13.4, CancellationToken.None));
        foreach (var web in new[] { new CannedWeb(new() { ["alerts"] = "{}" }), new CannedWeb(new() { ["alerts"] = "{}" }, HttpStatusCode.BadGateway), new CannedWeb([]) })
            await Assert.ThrowsAsync<CloudException>(() => new BrightSky(new HttpClient(web)).GetAlertsAsync(52.5, 13.4, CancellationToken.None));
    }

    [Fact]
    public void The_highest_gust_counts_and_an_old_measurement_does_not()
    {
        Assert.Equal(50, Report(Now, model: 30, measured: 50).Gust);
        Assert.Equal(30, Report(Now, model: 30, measured: 50, age: TimeSpan.FromHours(3)).Gust);
        Assert.Equal(50, Report(Now, measured: 50).Gust);
        Assert.Null(Report(Now).Gust);
        Assert.Equal(70, Report(Now, 30, 50, null, 40, 70, 90).GustWithin(2));
    }

    [Fact]
    public void A_warning_survives_a_failed_request_for_two_hours_even_when_every_request_fails()
    {
        WeatherAlert[] alerts = [new("a", "STURM", "Sturm", null, "severe", Now, null)];
        var report = Report(Now) with { Alerts = alerts, AlertsRead = Now };
        for (var minutes = 10; minutes <= 120; minutes += 10)
        {
            report = (Report(Now.AddMinutes(minutes)) with { Alerts = null }).FillFrom(report);
            Assert.Single(report.Alerts!);
        }

        Assert.Null((Report(Now.AddMinutes(130)) with { Alerts = null }).FillFrom(report).Alerts);
    }

    [Fact]
    public void A_warning_that_is_over_is_not_shown()
    {
        var report = Report(Now) with { Alerts = [new("a", "x", "alt", null, "minor", null, Now.AddMinutes(-1)), new("b", "x", "neu", null, "minor", Now.AddHours(3), Now.AddHours(5))] };
        Assert.Equal("neu", report.AlertsAt(Now).Single().Headline);
    }
}
