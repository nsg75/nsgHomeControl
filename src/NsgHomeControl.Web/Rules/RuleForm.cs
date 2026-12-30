using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Infrastructure;

namespace NsgHomeControl.Web.Rules;

/// <summary>How much a condition counts in the form.</summary>
public enum ConditionUse { Off, Must, Any }

/// <summary>One line of the form; every kind of condition has exactly one, so nothing has to be added or removed.</summary>
public sealed class ConditionForm
{
    public ConditionKind Kind { get; set; }
    public ConditionUse Use { get; set; }
    public int? Limit { get; set; }
    public int? Release { get; set; }
    public int? Hours { get; set; }
    public int? AfterSunset { get; set; }
    public TimeOnly? Until { get; set; }
    public TimeOnly? UntilWeekend { get; set; }
}

/// <summary>A rule as the form shows it, and back.</summary>
public sealed class RuleForm
{
    public string? Name { get; set; }
    public RuleLevel Level { get; set; } = RuleLevel.Comfort;
    public RuleMode Mode { get; set; } = RuleMode.Observe;
    public List<ConditionForm> When { get; set; } = [];
    public int? Position { get; set; }
    public int? Slats { get; set; }
    /// <summary>For air conditioners; then what follows counts instead of the height.</summary>
    public bool Climate { get; set; }
    public ClimateAct Act { get; set; }
    public AcMode? AcMode { get; set; }
    public int? Target { get; set; }
    public FanLevel? Fan { get; set; }
    public bool Tell { get; set; }
    public int? After { get; set; }
    public int? Release { get; set; }
    public BackTo Back { get; set; }
    public List<DeviceKind> Kinds { get; set; } = [];
    public List<int> Groups { get; set; } = [];
    public List<int> Devices { get; set; } = [];
    public TimeOnly? From { get; set; }
    public TimeOnly? To { get; set; }
    public List<DayOfWeek> Days { get; set; } = [];
    public List<int> Months { get; set; } = [];

    public static RuleForm Of(string? name, RuleLevel level, RuleMode mode, RuleSpec spec) => new()
    {
        Name = name, Level = level, Mode = mode, Position = spec.Position, Slats = spec.Slats, After = spec.After, Release = spec.Release, Back = spec.Back,
        Climate = spec.IsClimate, Act = spec.Climate?.Act ?? ClimateAct.On, AcMode = spec.Climate?.Mode, Target = spec.Climate?.Target, Fan = spec.Climate?.Fan, Tell = spec.Tell,
        Kinds = [.. spec.Kinds], Groups = [.. spec.Groups], Devices = [.. spec.Devices], From = spec.From, To = spec.To, Days = [.. spec.Days], Months = [.. spec.Months],
        When = [.. RuleSpec.Conditions(spec.IsClimate).Select(kind => spec.When.FirstOrDefault(c => c.Kind == kind) is not { } c ? Fresh(kind) : new ConditionForm
        {
            Kind = kind, Use = c.Must ? ConditionUse.Must : ConditionUse.Any, Limit = (int?)c.Limit, Release = (int?)c.Release, Hours = c.Hours, AfterSunset = c.AfterSunset,
            Until = c.Until, UntilWeekend = c.UntilWeekend,
        })],
    };

    /// <summary>An unused line already holds sensible values, for the moment it is switched on.</summary>
    private static ConditionForm Fresh(ConditionKind kind) => kind switch
    {
        ConditionKind.Gust => new() { Kind = kind, Limit = 35, Release = 25, Hours = 3 },
        ConditionKind.Alert => new() { Kind = kind, Hours = 3 },
        ConditionKind.Sun => new() { Kind = kind, Limit = 300, Release = 150 },
        ConditionKind.Temperature => new() { Kind = kind, Limit = 24 },
        ConditionKind.MaxToday => new() { Kind = kind, Limit = 26 },
        ConditionKind.Indoor => new() { Kind = kind, Limit = 26, Release = 24 },
        ConditionKind.Chilly => new() { Kind = kind, Limit = 18, Release = 20 },
        ConditionKind.Running => new() { Kind = kind, Limit = 6 },
        ConditionKind.Shaded => new() { Kind = kind },
        _ => new() { Kind = kind, AfterSunset = 15, Until = new TimeOnly(7, 0), UntilWeekend = new TimeOnly(9, 0) },
    };

    /// <summary>It has a value it is met from.</summary>
    public static bool HasLimit(ConditionKind kind) => kind is not (ConditionKind.Alert or ConditionKind.Night or ConditionKind.Shaded);
    /// <summary>It has another value at which it is over.</summary>
    public static bool HasRelease(ConditionKind kind) => HasLimit(kind) && kind != ConditionKind.Running;

    /// <summary>What was entered as a rule; <paramref name="problems"/> says what does not work.</summary>
    public RuleSpec Read(out IReadOnlyList<string> problems)
    {
        var wrong = new List<string>();
        void Range(int? value, int min, int max, string what) { if (value is { } v && (v < min || v > max)) wrong.Add($"{what}: Bitte gib eine Zahl zwischen {min} und {max} ein."); }

        var order = RuleSpec.Conditions(Climate).ToList();
        var used = When.Where(c => c.Use != ConditionUse.Off && order.Contains(c.Kind)).DistinctBy(c => c.Kind).OrderBy(c => order.IndexOf(c.Kind)).ToList();
        if (string.IsNullOrWhiteSpace(Name) || Name.Trim().Length > 60) wrong.Add("Bitte gib einen Namen mit höchstens 60 Zeichen ein.");
        if (used.Count == 0) wrong.Add("Eine Regel braucht mindestens eine Bedingung.");
        foreach (var c in used)
        {
            var name = RuleWords.Of(c.Kind);
            if (HasLimit(c.Kind) && c.Limit is null) wrong.Add($"{name}: Bitte trag ein, ab welchem Wert die Bedingung gilt.");
            if (c.Kind is ConditionKind.Gust or ConditionKind.Sun && c.Release is null) wrong.Add($"{name}: Bitte trag ein, unter welchem Wert sie vorbei ist.");
            if (c.Kind == ConditionKind.Chilly && c.Release < c.Limit) wrong.Add($"{name}: „Vorbei über“ darf nicht niedriger sein als „bis“.");
            if (c.Kind != ConditionKind.Chilly && HasRelease(c.Kind) && c.Release > c.Limit) wrong.Add($"{name}: „Vorbei unter“ darf nicht höher sein als „ab“.");
            var (low, high) = c.Kind switch
            {
                ConditionKind.Gust => (10, 150), ConditionKind.Sun => (20, 1200), ConditionKind.Indoor or ConditionKind.Chilly => (5, 45), ConditionKind.Running => (0, 72), _ => (-30, 50),
            };
            if (HasLimit(c.Kind)) Range(c.Limit, low, high, name);
            if (HasRelease(c.Kind)) Range(c.Release, low == 10 ? 5 : low, high, name);
            if (c.Kind is ConditionKind.Gust or ConditionKind.Alert) Range(c.Hours, 0, 12, name + ", Vorlauf");
            if (c.Kind == ConditionKind.Night) Range(c.AfterSunset, -120, 240, "Nacht, Minuten nach Sonnenuntergang");
            if (c.Kind == ConditionKind.Night && (c.Until >= new TimeOnly(12, 0) || c.UntilWeekend >= new TimeOnly(12, 0))) wrong.Add("Nacht: Die Zeit am Morgen muss vor 12 Uhr liegen.");
        }

        // Protection means "up": there is nothing like it for an air conditioner.
        var protection = Level == RuleLevel.Protection && !Climate;
        if (Climate && Act == ClimateAct.On)
        {
            if (AcMode is null) wrong.Add("Bitte wähl eine Betriebsart.");
            if (ClimateGoal.HasTarget(AcMode) && Target is null) wrong.Add("Bitte trag eine Zieltemperatur ein.");
            if (ClimateGoal.HasTarget(AcMode)) Range(Target, 10, 32, "Zieltemperatur");
        }

        if (!protection && From is not null && From == To) wrong.Add("Von und bis sind gleich. Lass beide leer, wenn die Regel immer gelten soll.");
        if (!protection && !Climate)
        {
            if (Position is null) wrong.Add("Bitte trag ein, wie weit die Geräte herunterfahren.");
            Range(Position, 0, 100, "Höhe");
            Range(Slats, 0, 100, "Lamellen");
        }

        Range(After, 0, 240, "Dauer vor dem Start");
        Range(Release, 0, 480, "Wartezeit am Ende");
        if (Kinds.Count == 0 && Groups.Count == 0 && Devices.Count == 0) wrong.Add("Bitte wähl mindestens ein Gerät oder eine Gruppe aus.");

        problems = wrong;
        return new RuleSpec
        {
            When = [.. used.Select(c => new RuleCondition
            {
                Kind = c.Kind, Must = c.Use == ConditionUse.Must || c.Kind == ConditionKind.Shaded,
                Limit = HasLimit(c.Kind) ? c.Limit : null, Release = HasRelease(c.Kind) ? c.Release : null,
                Hours = c.Kind is ConditionKind.Gust or ConditionKind.Alert ? c.Hours ?? 0 : 0,
                AfterSunset = c.Kind == ConditionKind.Night ? c.AfterSunset ?? 0 : 0,
                Until = c.Kind == ConditionKind.Night ? c.Until : null, UntilWeekend = c.Kind == ConditionKind.Night ? c.UntilWeekend ?? c.Until : null,
            })],
            // Protection means up, at any time.
            Position = protection || Climate ? 0 : Position ?? 0, Slats = protection || Climate ? null : Slats, After = After ?? 0, Release = Release ?? 0,
            // Whoever switches off does not want it to come on again in the end.
            Back = protection || Climate && Act != ClimateAct.On ? BackTo.Up : Back,
            Climate = !Climate ? null : Act != ClimateAct.On ? new ClimateGoal(Act) : new ClimateGoal(Act) { Mode = AcMode, Target = ClimateGoal.HasTarget(AcMode) ? Target : null, Fan = Fan },
            // A rule that neither switches nor tells would do nothing.
            Tell = !protection && (Tell || Climate && Act == ClimateAct.Nothing),
            Kinds = [.. Kinds.Where(k => Climate ? k == DeviceKind.AirConditioner : k is DeviceKind.Blind or DeviceKind.Shutter).Distinct()], Groups = [.. Groups.Distinct()], Devices = [.. Devices.Distinct()],
            From = protection ? null : From, To = protection ? null : To,
            Days = protection || Days.Distinct().Count() == 7 ? [] : [.. Days.Distinct()], Months = protection || Months.Distinct().Count() == 12 ? [] : [.. Months.Where(m => m is >= 1 and <= 12).Distinct().Order()],
        };
    }

    public static readonly IReadOnlyList<(DayOfWeek Day, string Name)> Week =
        [.. Enumerable.Range(1, 7).Select(d => (DayOfWeek)(d % 7)).Select(d => (d, Ui.De.DateTimeFormat.GetAbbreviatedDayName(d)))];

    public static readonly IReadOnlyList<(int Month, string Name)> Year = [.. Enumerable.Range(1, 12).Select(m => (m, Ui.De.DateTimeFormat.GetMonthName(m)))];
}
