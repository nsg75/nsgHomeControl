namespace NsgHomeControl.Connectors.Weather;

/// <summary>What the sun sends, in W/m².</summary>
/// <param name="Direct">The beam, on a surface that faces the sun.</param>
/// <param name="Diffuse">From the whole sky, on the ground.</param>
/// <param name="Global">Both together, on the ground.</param>
public sealed record Radiation(double Direct, double Diffuse, double Global);

/// <summary>
/// Where the sun stands and how much of it reaches a wall. Calculated here, so one answer of the weather service is enough for all windows and
/// nobody outside learns which way they face.
/// </summary>
public static class Sun
{
    /// <summary>With the upper edge at the horizon, as sunrise and sunset are defined.</summary>
    public const double Horizon = -0.833;

    /// <summary>How much the ground throws back (grass, paving).</summary>
    private const double Ground = 0.2;

    /// <summary>The height above the horizon and the direction (clockwise from north), in degrees; good to about a tenth of a degree.</summary>
    public static (double Elevation, double Azimuth) Position(DateTimeOffset at, double latitude, double longitude)
    {
        var days = (at.UtcDateTime - new DateTime(2000, 1, 1, 12, 0, 0, DateTimeKind.Utc)).TotalDays;
        var anomaly = Radians(357.529 + 0.98560028 * days);
        var ecliptic = Radians(280.459 + 0.98564736 * days + 1.915 * Math.Sin(anomaly) + 0.020 * Math.Sin(2 * anomaly));
        var tilt = Radians(23.439 - 0.00000036 * days);
        var ascension = Math.Atan2(Math.Cos(tilt) * Math.Sin(ecliptic), Math.Cos(ecliptic));
        var declination = Math.Asin(Math.Sin(tilt) * Math.Sin(ecliptic));
        var hour = Radians((18.697374558 + 24.06570982441908 * days) * 15 + longitude) - ascension;
        var phi = Radians(latitude);
        var elevation = Math.Asin(Math.Sin(phi) * Math.Sin(declination) + Math.Cos(phi) * Math.Cos(declination) * Math.Cos(hour));
        var azimuth = Math.Atan2(-Math.Sin(hour), Math.Tan(declination) * Math.Cos(phi) - Math.Sin(phi) * Math.Cos(hour));
        return (Degrees(elevation), (Degrees(azimuth) + 360) % 360);
    }

    public static bool IsUp(DateTimeOffset at, double latitude, double longitude) => Position(at, latitude, longitude).Elevation > Horizon;

    /// <summary>The sun stands in front of the wall, not behind the house.</summary>
    public static bool Reaches(DateTimeOffset at, double latitude, double longitude, double facing)
    {
        var (elevation, azimuth) = Position(at, latitude, longitude);
        return elevation > 0 && Math.Cos(Radians(azimuth - facing)) > 0;
    }

    /// <summary>The sun on an upright wall that faces <paramref name="facing"/> (degrees clockwise from north), in W/m².</summary>
    public static double OnWall(Radiation sun, DateTimeOffset at, double latitude, double longitude, double facing)
    {
        var (elevation, azimuth) = Position(at, latitude, longitude);
        var beam = elevation > 0 ? sun.Direct * Math.Max(0, Math.Cos(Radians(elevation)) * Math.Cos(Radians(azimuth - facing))) : 0;
        // A wall sees half of the sky and half of the ground.
        return beam + sun.Diffuse / 2 + sun.Global * Ground / 2;
    }

    private static double Radians(double degrees) => degrees * Math.PI / 180;
    private static double Degrees(double radians) => radians * 180 / Math.PI;
}
