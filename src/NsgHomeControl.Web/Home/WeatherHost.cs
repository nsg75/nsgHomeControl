using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Connectors.Weather;
using NsgHomeControl.Web.Data;

namespace NsgHomeControl.Web.Home;

/// <summary>Reads the weather and the official warnings of every place, every ten minutes.</summary>
public sealed class WeatherHost(IServiceScopeFactory scopes, OpenMeteo openMeteo, BrightSky brightSky, HomeState state, ILogger<WeatherHost> logger) : BackgroundService
{
    private static readonly TimeSpan Pause = TimeSpan.FromMinutes(10), AfterProblem = TimeSpan.FromMinutes(3);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var good = true;
            try
            {
                List<Place> places;
                await using (var scope = scopes.CreateAsyncScope())
                {
                    places = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Places.AsNoTracking().ToListAsync(ct);
                }

                foreach (var place in places) good &= (await ReadAsync(place, ct)).Problems.Count == 0;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Reading the weather failed");
                good = false;
            }

            await Task.Delay(good ? Pause : AfterProblem, ct);
        }
    }

    /// <summary>Reads the weather of one place now. A service that does not answer leaves its part out and is named.</summary>
    public async Task<WeatherReport> ReadAsync(Place place, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var forecast = TryAsync<Forecast>(async () => await openMeteo.GetForecastAsync(place.Latitude, place.Longitude, now, ct));
        var measurement = TryAsync(() => brightSky.GetCurrentAsync(place.Latitude, place.Longitude, ct));
        var alerts = TryAsync<IReadOnlyList<WeatherAlert>>(async () => await brightSky.GetAlertsAsync(place.Latitude, place.Longitude, ct));
        await Task.WhenAll(forecast, measurement, alerts);

        var problems = new[] { forecast.Result.Problem, measurement.Result.Problem, alerts.Result.Problem }.OfType<string>().Distinct().ToList();
        var report = new WeatherReport(now, forecast.Result.Value, measurement.Result.Value, alerts.Result.Value, problems)
        {
            ForecastRead = forecast.Result.Value is null ? null : now,
            AlertsRead = alerts.Result.Value is null ? null : now,
        }.FillFrom(state.Weather(place.Id));
        state.Set(place.Id, report);
        foreach (var problem in problems) logger.LogWarning("Weather of place {Id}: {Problem}", place.Id, problem);
        return report;
    }

    private async Task<(T? Value, string? Problem)> TryAsync<T>(Func<Task<T?>> read) where T : class
    {
        try
        {
            return (await read(), null);
        }
        catch (CloudException ex)
        {
            return (null, ex.Message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "A weather service answered in an unknown way");
            return (null, "Ein Wetterdienst antwortet nicht wie erwartet.");
        }
    }
}

/// <summary>Deletes old lines of the history, once a day.</summary>
public sealed class Janitor(Journal journal, ILogger<Janitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var deleted = await journal.CleanAsync(ct);
                if (deleted > 0) logger.LogInformation("Deleted {Count} old line(s) of the history", deleted);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError(ex, "Cleaning the history failed");
            }

            await Task.Delay(TimeSpan.FromHours(24), ct);
        }
    }
}
