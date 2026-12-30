using System.Text.Json.Serialization;
using NsgHome.Connectors;

namespace NsgHome.Web.Rules;

public enum RuleLevel
{
    /// <summary>Against damage: goes before everything but a lock, also before a hand at the switch, and always means "all the way up".</summary>
    Protection = 0,
    /// <summary>Shade, night: gives way to protection and to people.</summary>
    Comfort = 1,
}

public enum RuleMode
{
    Off = 0,
    /// <summary>Only writes down what it would do.</summary>
    Observe = 1,
    Active = 2,
}

public enum ConditionKind
{
    /// <summary>Gusts, measured or expected within the next hours (km/h).</summary>
    Gust,
    /// <summary>An official warning of wind, storm or thunderstorm.</summary>
    Alert,
    /// <summary>The sun on the window, by the direction the device faces (W/m²).</summary>
    Sun,
    /// <summary>Outside now (°C).</summary>
    Temperature,
    /// <summary>The highest temperature expected today (°C).</summary>
    MaxToday,
    /// <summary>From sunset until a time in the morning.</summary>
    Night,
}

/// <summary>Where a shutter goes when its rule is over. A blind always goes up: that is where the wind does no harm.</summary>
public enum BackTo { Up, Before }

public sealed record RuleCondition
{
    public ConditionKind Kind { get; init; }
    /// <summary>True: has to be met. False: one of those is enough.</summary>
    public bool Must { get; init; }
    /// <summary>Met from here on.</summary>
    public double? Limit { get; init; }
    /// <summary>Over below this value; null: only counts for the start.</summary>
    public double? Release { get; init; }
    /// <summary>How many hours ahead forecast and warnings count.</summary>
    public int Hours { get; init; }
    /// <summary>Minutes after sunset (negative: before).</summary>
    public int AfterSunset { get; init; }
    /// <summary>Until then on a working day and on Saturday and Sunday; null: until sunrise.</summary>
    public TimeOnly? Until { get; init; }
    public TimeOnly? UntilWeekend { get; init; }
}

/// <summary>What a rule says, stored as JSON: when, what then, when it is over, for which devices and at which times.</summary>
public sealed record RuleSpec
{
    public IReadOnlyList<RuleCondition> When { get; init; } = [];
    public int Position { get; init; }
    public int? Slats { get; init; }
    /// <summary>For so many minutes the conditions have to be met before it begins.</summary>
    public int After { get; init; }
    /// <summary>For so many minutes they have to be over before it ends.</summary>
    public int Release { get; init; }
    public BackTo Back { get; init; }

    /// <summary>All devices of these kinds, also those that are added later, and single ones.</summary>
    public IReadOnlyList<DeviceKind> Kinds { get; init; } = [];
    public IReadOnlyList<int> Devices { get; init; } = [];

    /// <summary>Only at these times (comfort rules); nothing named: always.</summary>
    public TimeOnly? From { get; init; }
    public TimeOnly? To { get; init; }
    public IReadOnlyList<DayOfWeek> Days { get; init; } = [];
    public IReadOnlyList<int> Months { get; init; } = [];

    [JsonIgnore]
    public bool IsNight => When.Any(c => c.Kind == ConditionKind.Night);

    [JsonIgnore]
    public bool WatchesWind => When.Any(c => c.Kind is ConditionKind.Gust or ConditionKind.Alert);

    public bool IsTime(DateTime local)
    {
        if (Days.Count > 0 && !Days.Contains(local.DayOfWeek) || Months.Count > 0 && !Months.Contains(local.Month)) return false;
        var time = TimeOnly.FromDateTime(local);
        return (From, To) switch
        {
            (null, null) => true,
            ({ } from, null) => time >= from,
            (null, { } to) => time < to,
            // IsBetween also understands "from 22:00 to 6:00".
            ({ } from, { } to) => time.IsBetween(from, to),
        };
    }
}

/// <summary>A rule as the engine reads it; the order of the list is their rank.</summary>
public sealed record HomeRule(int Id, string Name, RuleLevel Level, RuleMode Mode, RuleSpec Spec)
{
    public bool Covers(RuleDevice device) => Spec.Kinds.Contains(device.Kind) || Spec.Devices.Contains(device.Id);
}

/// <summary>The templates; their numbers are starting values, all of them can be changed.</summary>
public static class RuleTemplates
{
    public sealed record Template(string Id, string Name, string Icon, string Description, RuleLevel Level, RuleSpec Spec);

    private static readonly IReadOnlyList<RuleCondition> Heat =
    [
        new() { Kind = ConditionKind.Sun, Must = true, Limit = 300, Release = 150 },
        new() { Kind = ConditionKind.Temperature, Limit = 24 },
        new() { Kind = ConditionKind.MaxToday, Limit = 26 },
    ];

    public static readonly IReadOnlyList<Template> All =
    [
        new("wind", "Windschutz", "wind", "Jalousien fahren bei Böen, Sturm- und Gewitterwarnung ganz hoch und bleiben oben.", RuleLevel.Protection, new RuleSpec
        {
            When = [new() { Kind = ConditionKind.Gust, Limit = 35, Release = 25, Hours = 3 }, new() { Kind = ConditionKind.Alert, Hours = 3 }],
            Release = 60,
            Kinds = [DeviceKind.Blind],
        }),
        new("sun", "Sonne und Hitze", "sun", "Jalousien beschatten jedes Fenster, solange an einem warmen Tag die Sonne darauf scheint.", RuleLevel.Comfort, new RuleSpec
        {
            When = Heat, Position = 100, Slats = 50, After = 10, Release = 30, Kinds = [DeviceKind.Blind],
        }),
        new("shutter-heat", "Hitze: Rollläden", "sun", "Rollläden schließen bei Sonne und Hitze zum größten Teil, damit noch Licht hereinkommt.", RuleLevel.Comfort, new RuleSpec
        {
            When = Heat, Position = 70, After = 10, Release = 30, Back = BackTo.Before, Kinds = [DeviceKind.Shutter],
        }),
        new("shutter-night", "Nacht: Rollläden", "moon", "Rollläden schließen nach Sonnenuntergang und öffnen morgens, am Wochenende später.", RuleLevel.Comfort, new RuleSpec
        {
            When = [new() { Kind = ConditionKind.Night, Must = true, AfterSunset = 15, Until = new TimeOnly(7, 0), UntilWeekend = new TimeOnly(9, 0) }],
            Position = 100, Kinds = [DeviceKind.Shutter],
        }),
        new("own", "Eigene Regel", "plus", "Leer: Bedingungen, Ziel und Geräte legst du selbst fest.", RuleLevel.Comfort, new RuleSpec { Position = 100, After = 10, Release = 30 }),
    ];
}
