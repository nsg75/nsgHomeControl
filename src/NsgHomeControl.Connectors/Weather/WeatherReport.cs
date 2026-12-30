namespace NsgHomeControl.Connectors.Weather;

/// <summary>
/// The weather of a place, put together from what the two services said. A part that failed is missing (null) and named in
/// <see cref="Problems"/>; the rest still counts.
/// </summary>
public sealed record WeatherReport(DateTimeOffset At, Forecast? Forecast, Measurement? Measurement, IReadOnlyList<WeatherAlert>? Alerts, IReadOnlyList<string> Problems)
{
    /// <summary>A measurement older than this says nothing about now.</summary>
    public static readonly TimeSpan MeasurementAge = TimeSpan.FromMinutes(90);

    /// <summary>When the forecast was read; one that is half an hour old is better than none.</summary>
    public DateTimeOffset? ForecastRead { get; init; }

    /// <summary>When the warnings were read; they are kept for a while when the service does not answer.</summary>
    public DateTimeOffset? AlertsRead { get; init; }

    private Measurement? Fresh => Measurement is { } m && At - m.At <= MeasurementAge ? m : null;

    /// <summary>Measured when there is a fresh measurement, else from the model.</summary>
    public double? Temperature => Fresh?.Temperature ?? Forecast?.Temperature;

    /// <summary>The gusts now: the highest of measurement and model, since neither sees the own front.</summary>
    public double? Gust => Highest(Fresh?.Gust, Forecast?.Gust);

    /// <summary>The strongest gust from now until <paramref name="hours"/> hours ahead.</summary>
    public double? GustWithin(int hours) => Highest(Gust, Forecast?.Hours.Where(h => h.At < At.AddHours(hours + 1)).Select(h => (double?)h.Gust).Max());

    /// <summary>The warnings that count at a moment, also those that only begin later.</summary>
    public IReadOnlyList<WeatherAlert> AlertsAt(DateTimeOffset now) => [.. (Alerts ?? []).Where(a => a.Until is null || a.Until > now).OrderBy(a => a.From)];

    /// <summary>
    /// Takes over what a service still said a moment ago when it does not answer this time: the forecast for half an hour, a warning for two
    /// hours, since it must not vanish because a request failed.
    /// </summary>
    public WeatherReport FillFrom(WeatherReport? before)
    {
        if (before is null) return this;
        var filled = this with { Measurement = Measurement ?? before.Measurement };
        if (Forecast is null && At - before.ForecastRead <= TimeSpan.FromMinutes(30)) filled = filled with { Forecast = before.Forecast, ForecastRead = before.ForecastRead };
        return Alerts is null && At - before.AlertsRead <= TimeSpan.FromHours(2) ? filled with { Alerts = before.Alerts, AlertsRead = before.AlertsRead } : filled;
    }

    private static double? Highest(double? a, double? b) => a is null ? b : b is null ? a : Math.Max(a.Value, b.Value);

    /// <summary>The weather code of the WMO in a word or two.</summary>
    public static string Describe(int? code) => code switch
    {
        0 => "Klar",
        1 => "Meist klar",
        2 => "Teils bewölkt",
        3 => "Bedeckt",
        45 or 48 => "Nebel",
        51 or 53 or 55 => "Nieselregen",
        56 or 57 => "Gefrierender Niesel",
        61 => "Leichter Regen",
        63 => "Regen",
        65 => "Starker Regen",
        66 or 67 => "Gefrierender Regen",
        71 => "Leichter Schneefall",
        73 => "Schneefall",
        75 => "Starker Schneefall",
        77 => "Schneegriesel",
        80 or 81 => "Regenschauer",
        82 => "Heftige Schauer",
        85 or 86 => "Schneeschauer",
        95 => "Gewitter",
        96 or 99 => "Gewitter mit Hagel",
        _ => "",
    };
}
