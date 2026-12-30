using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;

namespace NsgHomeControl.Web.Home;

/// <summary>The German words for devices, their states and commands: the same in the overview, in the history and in messages.</summary>
public static class Words
{
    public static string Of(DeviceKind kind) => kind switch
    {
        DeviceKind.Blind => "Außenjalousie", DeviceKind.Shutter => "Rollladen", DeviceKind.AirConditioner => "Klimaanlage", _ => "Sonstiges",
    };

    public static string All(DeviceKind kind) => kind switch
    {
        DeviceKind.Blind => "Alle Außenjalousien", DeviceKind.Shutter => "Alle Rollläden", DeviceKind.AirConditioner => "Alle Klimaanlagen", _ => "Alles Sonstige",
    };

    public static string Icon(DeviceKind kind) => kind switch
    {
        DeviceKind.Blind => "blind", DeviceKind.Shutter => "shutter", DeviceKind.AirConditioner => "ac", _ => "sliders",
    };

    public static string Of(AcMode mode) => mode switch
    {
        AcMode.Auto => "Automatik", AcMode.Cool => "Kühlen", AcMode.Heat => "Heizen", AcMode.Dry => "Trocknen", _ => "Lüften",
    };

    public static string Icon(AcMode mode) => mode switch
    {
        AcMode.Auto => "refresh", AcMode.Cool => "snow", AcMode.Heat => "flame", AcMode.Dry => "drop", _ => "wind",
    };

    public static string Of(FanLevel fan) => fan switch
    {
        FanLevel.Auto => "Automatik", FanLevel.Quiet => "Leise", FanLevel.Low => "Stufe 1", FanLevel.MediumLow => "Stufe 2",
        FanLevel.Medium => "Stufe 3", FanLevel.MediumHigh => "Stufe 4", _ => "Stufe 5",
    };

    public static string Of(AirFlow air) => air switch
    {
        AirFlow.Still => "Steht still", AirFlow.Vertical => "Schwenkt auf und ab", AirFlow.Horizontal => "Schwenkt seitlich", AirFlow.Both => "Schwenkt rundum",
        _ => $"Feste Stellung {air - AirFlow.Position1 + 1}",
    };

    public static string Of(EntrySource source) => source switch
    {
        EntrySource.App => "In nsgHomeControl", EntrySource.Outside => "Wandschalter oder Hersteller-App", EntrySource.Rule => "Regel", EntrySource.Scene => "Szene", _ => "nsgHomeControl selbst",
    };

    /// <summary>What a device can do, for the administrator.</summary>
    public static string Of(DeviceFeatures can)
    {
        var parts = new List<string>();
        if (can.UpDown) parts.Add("hoch und runter");
        if (can.Position) parts.Add("jede Höhe");
        if (can.Stop) parts.Add("Stopp");
        if (can.Slats) parts.Add("Lamellen");
        if (can.My) parts.Add("my-Position");
        if (can.Power) parts.Add("ein und aus");
        if (can.Modes.Count > 0) parts.Add(string.Join(", ", can.Modes.Select(Of)));
        if (can.Target is { } r) parts.Add($"{r.Min} bis {r.Max} °C");
        if (can.Fans.Count > 0) parts.Add($"{can.Fans.Count} Lüfterstufen");
        if (can.AirFlows.Count > 0) parts.Add("Luftrichtung");
        return parts.Count == 0 ? "nichts, was nsgHomeControl bedienen kann" : string.Join(", ", parts);
    }

    /// <summary>A command as the history names it: "Ganz hoch", "Auf 60 %, Lamellen 50 %", "Kühlen, 22 °C".</summary>
    public static string Of(DeviceCommand command)
    {
        if (command.Stop) return "Stopp";
        if (command.My) return "my-Position";
        if (command.IsSetting) return $"my-Position neu festgelegt: {My(command.MyPosition, command.MySlats)}";
        var parts = new List<string>();
        if (command.Position is { } position) parts.Add(position switch { 0 => "Ganz hoch", 100 => "Ganz herunter", _ => $"Auf {position} %" });
        if (command.Slats is { } slats && command.Position != 0) parts.Add($"Lamellen {slats} %");
        AddClimate(parts, command.On, command.Mode, command.Target, command.Fan, command.Air);
        return string.Join(", ", parts);
    }

    /// <summary>What a device is doing right now: "Fährt auf 50 % …".</summary>
    public static string Doing(DeviceCommand command) => command switch
    {
        { Stop: true } => "Hält an …",
        { My: true } => "Fährt zur my-Position …",
        { IsSetting: true } => "Legt die my-Position fest …",
        { Position: 0 } => "Fährt ganz hoch …",
        { Position: 100 } => "Fährt ganz herunter …",
        { Position: { } position } => $"Fährt auf {position} % …",
        { Slats: not null } => "Dreht die Lamellen …",
        _ => "Wird übernommen …",
    };

    /// <summary>What is different now, in the same words; null when nothing one could operate has changed.</summary>
    public static string? Change(DeviceState before, DeviceState now)
    {
        var parts = new List<string>();
        // A percent or two is the motor's rounding, not a hand. And whoever only guessed before does not know whether anything has changed.
        if (before is { Position: { } p, PositionAssumed: false } && now is { Position: { } q, PositionAssumed: false } && Math.Abs(p - q) > 2) parts.Add(q switch { 0 => "Jetzt oben", 100 => "Jetzt unten", _ => $"Jetzt {q} % unten" });
        if (before is { Slats: { } s, SlatsAssumed: false } && now is { Slats: { } r, SlatsAssumed: false } && Math.Abs(s - r) > 2 && now.Position != 0) parts.Add($"Lamellen {r} %");
        AddClimate(parts, Changed(before.On, now.On), Changed(before.Mode, now.Mode), Changed(before.Target, now.Target), Changed(before.Fan, now.Fan),
            Changed(before.Air, now.Air));
        return parts.Count == 0 ? null : string.Join(", ", parts);
    }

    /// <summary>The state in one line for the overview.</summary>
    public static string State(DeviceFeatures can, DeviceState state)
    {
        if (can.Power) return Climate(state.On, state.Mode, state.Target);

        if (!can.UpDown && !can.Position) return "";
        var place = state.Position switch { null => can.Reports ? "Position unbekannt" : "Meldet keine Position", var p when state.PositionAssumed => "Vermutlich " + Low(Place(p.Value)), var p => Place(p.Value) };
        return can.Slats && state.Slats is { } slats && state.Position is > 0 ? $"{place}, Lamellen {(state is { SlatsAssumed: true, PositionAssumed: false } ? "vermutlich " : "")}{slats} %" : place;
    }

    /// <summary>The position kept in the motor: "60 % unten, Lamellen 40 %"; null when it is not known.</summary>
    public static string? My(int? position, int? slats)
        => position is null && slats is null ? null : string.Join(", ", new[] { position is { } p ? Low(Place(p)) : null, slats is { } s && position != 0 ? $"Lamellen {s} %" : null }.OfType<string>());

    private static string Climate(bool? on, AcMode? mode, int? target)
    {
        if (on is null) return "Zustand unbekannt";
        if (on == false) return "Aus";
        var to = target is { } t ? $" auf {t} °C" : "";
        return mode switch
        {
            AcMode.Cool => "Kühlt" + to, AcMode.Heat => "Heizt" + to, AcMode.Dry => "Trocknet", AcMode.Fan => "Lüftet",
            AcMode.Auto => "Automatik" + (target is { } a ? $", {a} °C" : ""), _ => "Ein",
        };
    }

    /// <summary>Where something is: "Oben", "Unten", "70 % unten".</summary>
    public static string Place(int position) => position switch { 0 => "Oben", 100 => "Unten", _ => $"{position} % unten" };

    /// <summary>What something shall be, in the words of <see cref="State"/>: "Unten", "Kühlt auf 24 °C", "Aus".</summary>
    public static string Of(Rules.Goal goal) => goal.Position is { } position ? Place(position) : Climate(goal.On, goal.Mode, goal.Target);

    /// <summary>What an air conditioner would do: "auf 24 °C kühlen".</summary>
    public static string Doing(Rules.Goal goal)
    {
        var target = goal.Target is { } t ? $"auf {t} °C " : "";
        return goal.Mode switch { AcMode.Cool => target + "kühlen", AcMode.Heat => target + "heizen", AcMode.Dry => "trocknen", AcMode.Fan => "lüften", _ => "laufen" };
    }

    /// <summary>A sentence that goes on after another word.</summary>
    public static string Low(string sentence) => sentence.Length == 0 ? sentence : char.ToLower(sentence[0], Infrastructure.Ui.De) + sentence[1..];

    /// <summary>"a", "a und b", "a, b und c".</summary>
    public static string List(IEnumerable<string> parts)
    {
        var all = parts.Where(p => p.Length > 0).Distinct().ToList();
        return all.Count < 2 ? string.Concat(all) : string.Join(", ", all.SkipLast(1)) + " und " + all[^1];
    }

    /// <summary>The DWD shouts: "SCHWERE STURMBÖEN" becomes "Schwere Sturmböen".</summary>
    public static string Warning(string name) => name.Any(char.IsLower) ? name : Infrastructure.Ui.De.TextInfo.ToTitleCase(name.ToLower(Infrastructure.Ui.De));

    private static T? Changed<T>(T? before, T? now) where T : struct => before is not null && now is not null && !before.Equals(now) ? now : null;

    private static void AddClimate(List<string> parts, bool? on, AcMode? mode, int? target, FanLevel? fan, AirFlow? air)
    {
        if (on is { } power) parts.Add(power ? "Ein" : "Aus");
        if (mode is { } m) parts.Add(Of(m));
        if (target is { } t) parts.Add($"{t} °C");
        if (fan is { } f) parts.Add($"Lüfter {Of(f)}");
        if (air is { } a) parts.Add($"Luftrichtung: {Of(a).ToLower(Infrastructure.Ui.De)}");
    }
}
