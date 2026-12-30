using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Infrastructure;
using NsgHomeControl.Web.Rules;

namespace NsgHomeControl.Web.Home;

/// <summary>What a scene wants of one device, of a group or of all devices of a kind. Exactly one of the three is named.</summary>
public sealed record SceneStep
{
    public DeviceKind? Kind { get; init; }
    public int? Group { get; init; }
    public int? Device { get; init; }
    public Goal Goal { get; init; } = Goal.Off;
}

/// <summary>What a scene does, stored as JSON.</summary>
public sealed record SceneSpec
{
    public IReadOnlyList<SceneStep> Steps { get; init; } = [];
}

public sealed record HomeScene(int Id, string Name, string Icon, SceneSpec Spec)
{
    /// <summary>
    /// What it wants of this device; null: nothing. The closest step wins: the device itself, then a group, then its kind. So "all blinds down, but
    /// not that one" needs no list of devices.
    /// </summary>
    public Goal? For(Device device, DeviceFeatures can)
    {
        if (!can.Power && !can.UpDown && !can.Position) return null;
        // A group may hold blinds and air conditioners, with a step for each.
        var steps = Spec.Steps.Where(s => s.Goal.On is not null == can.Power).ToList();
        return (steps.FirstOrDefault(s => s.Device == device.Id)
            ?? steps.FirstOrDefault(s => s.Group is { } id && device.Groups.Any(g => g.Id == id))
            ?? steps.FirstOrDefault(s => s.Kind == device.Kind))?.Goal;
    }
}

/// <summary>Starting points for a scene; everything in them can be changed.</summary>
public static class SceneTemplates
{
    public sealed record Template(string Id, string Name, string Icon, string Description, SceneSpec Spec);

    private static SceneStep Drive(DeviceKind kind, int position, int? slats = null) => new() { Kind = kind, Goal = new Goal(position, slats) };
    private static readonly SceneStep AirOff = new() { Kind = DeviceKind.AirConditioner, Goal = Goal.Off };

    public static readonly IReadOnlyList<Template> All =
    [
        new("up", "Alles hoch", "arrow-up", "Jalousien und Rollläden fahren ganz hoch.", new SceneSpec { Steps = [Drive(DeviceKind.Blind, 0), Drive(DeviceKind.Shutter, 0)] }),
        new("film", "Filmabend", "tv", "Jalousien und Rollläden fahren herunter, die Lamellen schließen.", new SceneSpec { Steps = [Drive(DeviceKind.Blind, 100, 100), Drive(DeviceKind.Shutter, 100)] }),
        new("night", "Gute Nacht", "moon", "Rollläden herunter, Klimaanlage aus.", new SceneSpec { Steps = [Drive(DeviceKind.Shutter, 100), AirOff] }),
        new("away", "Aus dem Haus", "lock", "Jalousien hoch, damit der Wind ihnen nichts tut, Klimaanlage aus.", new SceneSpec { Steps = [Drive(DeviceKind.Blind, 0), AirOff] }),
        new("own", "Eigene Szene", "plus", "Leer: Geräte und Stellungen legst du selbst fest.", new SceneSpec()),
    ];

    /// <summary>What a scene can carry on its button.</summary>
    public static readonly IReadOnlyList<(string Icon, string Name)> Icons =
    [
        ("play", "Start"), ("arrow-up", "Hoch"), ("arrow-down", "Runter"), ("sun", "Sonne"), ("moon", "Mond"), ("tv", "Fernseher"), ("book", "Buch"), ("home", "Haus"), ("lock", "Schloss"),
        ("snow", "Schneeflocke"), ("flame", "Flamme"), ("heart", "Herz"), ("star", "Stern"),
    ];
}

/// <summary>Something a scene can name in its form.</summary>
/// <param name="Climate">The line is about the air conditioners among them, else about the blinds and shutters.</param>
/// <param name="Slats">One of them has slats that can be turned.</param>
public sealed record SceneTarget(DeviceKind? Kind, int? Group, int? Device, bool Climate, string Name, bool Slats)
{
    /// <summary>All there is: the kinds that occur, the groups, the devices.</summary>
    public static IReadOnlyList<SceneTarget> All(IReadOnlyList<Device> devices, IReadOnlyList<DeviceGroup> groups)
    {
        var order = StringComparer.Create(Ui.De, true);
        var seen = devices.Select(d => (Device: d, Can: HomeJson.Read<DeviceFeatures>(d.Features))).Where(d => d.Can.Power || d.Can.UpDown || d.Can.Position).OrderBy(d => d.Device.Name, order).ToList();
        var targets = new List<SceneTarget>();
        foreach (var kind in new[] { DeviceKind.Blind, DeviceKind.Shutter, DeviceKind.AirConditioner })
            if (seen.Where(d => d.Device.Kind == kind).ToList() is { Count: > 0 } of) targets.Add(new(kind, null, null, kind == DeviceKind.AirConditioner, Words.All(kind), of.Any(d => d.Can.Slats)));
        foreach (var group in groups.OrderBy(g => g.Name, order))
        {
            var members = seen.Where(d => d.Device.Groups.Any(g => g.Id == group.Id)).ToList();
            var both = members.Any(d => d.Can.Power) && members.Any(d => !d.Can.Power);
            foreach (var climate in new[] { false, true })
                if (members.Where(d => d.Can.Power == climate).ToList() is { Count: > 0 } of)
                    targets.Add(new(null, group.Id, null, climate, both ? $"{group.Name} ({(climate ? "Klimaanlagen" : "Jalousien und Rollläden")})" : group.Name, of.Any(d => d.Can.Slats)));
        }

        targets.AddRange(seen.Select(d => new SceneTarget(null, null, d.Device.Id, d.Can.Power, d.Device.Name, d.Can.Slats)));
        return targets;
    }
}

public enum SceneUse
{
    Off,
    Drive,
    SwitchOn,
    SwitchOff,
}

/// <summary>One line of the form; everything there is has exactly one, so nothing has to be added or removed.</summary>
public sealed class SceneLine
{
    public DeviceKind? Kind { get; set; }
    public int? Group { get; set; }
    public int? Device { get; set; }
    public bool Climate { get; set; }
    public SceneUse Use { get; set; }
    public int? Position { get; set; } = 100;
    public int? Slats { get; set; }
    public AcMode? Mode { get; set; } = AcMode.Cool;
    public int? Target { get; set; } = 24;
    public FanLevel? Fan { get; set; }

    public bool Is(SceneTarget target) => (Kind, Group, Device, Climate) == (target.Kind, target.Group, target.Device, target.Climate);
}

/// <summary>A scene as the form shows it, and back.</summary>
public sealed class SceneForm
{
    public string? Name { get; set; }
    public string Icon { get; set; } = "play";
    public List<SceneLine> Lines { get; set; } = [];

    public static SceneForm Of(string? name, string icon, SceneSpec spec, IReadOnlyList<SceneTarget> targets) => new()
    {
        Name = name, Icon = icon,
        Lines = [.. targets.Select(t =>
        {
            var line = new SceneLine { Kind = t.Kind, Group = t.Group, Device = t.Device, Climate = t.Climate };
            if (spec.Steps.FirstOrDefault(s => (s.Kind, s.Group, s.Device, s.Goal.On is not null) == (t.Kind, t.Group, t.Device, t.Climate)) is not { Goal: var goal }) return line;
            if (goal.On is null) (line.Use, line.Position, line.Slats) = (SceneUse.Drive, goal.Position, goal.Slats);
            else if (goal.On == false) line.Use = SceneUse.SwitchOff;
            else (line.Use, line.Mode, line.Target, line.Fan) = (SceneUse.SwitchOn, goal.Mode, goal.Target, goal.Fan);
            return line;
        })],
    };

    /// <summary>What was entered as a scene; <paramref name="problems"/> says what does not work. What is no target any more is left out.</summary>
    public SceneSpec Read(IReadOnlyList<SceneTarget> targets, out IReadOnlyList<string> problems)
    {
        var wrong = new List<string>();
        if (string.IsNullOrWhiteSpace(Name) || Name.Trim().Length > 40) wrong.Add("Bitte gib einen Namen mit höchstens 40 Zeichen ein.");
        if (SceneTemplates.Icons.All(i => i.Icon != Icon)) Icon = "play";
        var steps = new List<SceneStep>();
        foreach (var target in targets)
        {
            if (Lines.FirstOrDefault(l => l.Is(target)) is not { Use: not SceneUse.Off } line) continue;
            void Range(int? value, int min, int max, string what) { if (value is null || value < min || value > max) wrong.Add($"{target.Name}, {what}: Bitte gib eine Zahl zwischen {min} und {max} ein."); }

            Goal goal;
            if (!target.Climate)
            {
                Range(line.Position, 0, 100, "Höhe");
                // Slats have no angle at the top.
                var slats = target.Slats && line.Position is not 0 ? line.Slats : null;
                if (slats is not null) Range(slats, 0, 100, "Lamellen");
                goal = new Goal(line.Position, slats);
            }
            else if (line.Use == SceneUse.SwitchOn)
            {
                if (line.Mode is null) wrong.Add($"{target.Name}: Bitte wähl eine Betriebsart.");
                var warm = ClimateGoal.HasTarget(line.Mode);
                if (warm) Range(line.Target, 10, 32, "Zieltemperatur");
                goal = new Goal((int?)null) { On = true, Mode = line.Mode, Target = warm ? line.Target : null, Fan = line.Fan };
            }
            else goal = Goal.Off;

            steps.Add(new SceneStep { Kind = target.Kind, Group = target.Group, Device = target.Device, Goal = goal });
        }

        if (steps.Count == 0) wrong.Add("Eine Szene braucht mindestens ein Gerät, das etwas tun soll.");
        problems = wrong;
        return new SceneSpec { Steps = steps };
    }
}
