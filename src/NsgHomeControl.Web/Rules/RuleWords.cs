using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;
using NsgHomeControl.Web.Infrastructure;

namespace NsgHomeControl.Web.Rules;

/// <summary>The rules in German, and what is still missing for them to work.</summary>
public static class RuleWords
{
    public static string Of(RuleMode mode) => mode switch { RuleMode.Active => "Aktiv", RuleMode.Observe => "Beobachtet", _ => "Aus" };

    public static string Of(RuleLevel level) => level == RuleLevel.Protection ? "Schutz" : "Komfort";

    public static string Of(ConditionKind kind) => kind switch
    {
        ConditionKind.Gust => "Böen", ConditionKind.Alert => "Amtliche Warnung vor Wind, Sturm oder Gewitter", ConditionKind.Sun => "Sonne auf dem Fenster",
        ConditionKind.Temperature => "Temperatur draußen", ConditionKind.MaxToday => "Höchstwert heute", ConditionKind.Indoor => "Temperatur im Raum",
        ConditionKind.Chilly => "Zu kühl im Raum", ConditionKind.Running => "Läuft schon länger", ConditionKind.Shaded => "Erst beschatten", _ => "Nacht",
    };

    public static string Unit(ConditionKind kind) => kind switch
    {
        ConditionKind.Gust => "km/h", ConditionKind.Sun => "W/m²", ConditionKind.Running => "Stunden", ConditionKind.Alert or ConditionKind.Night or ConditionKind.Shaded => "", _ => "°C",
    };

    public static readonly IReadOnlyList<(int Degrees, string Name)> Directions =
        [(0, "Norden"), (45, "Nordosten"), (90, "Osten"), (135, "Südosten"), (180, "Süden"), (225, "Südwesten"), (270, "Westen"), (315, "Nordwesten")];

    /// <summary>"Böen ab 35 km/h oder amtliche Warnung vor Wind → ganz hoch".</summary>
    public static string Summary(RuleSpec spec)
    {
        var must = spec.When.Where(c => c.Must).Select(Of).ToList();
        var any = spec.When.Where(c => !c.Must).Select(Of).ToList();
        if (any.Count > 0) must.Add(any.Count > 1 && must.Count > 0 ? $"({string.Join(" oder ", any)})" : string.Join(" oder ", any));
        var then = new List<string>();
        if (spec.Goal is { } goal) then.Add(Then(goal));
        if (spec.Tell) then.Add("Nachricht");
        return $"{(must.Count == 0 ? "Ohne Bedingung" : string.Join(" und ", must))} → {string.Join(", ", then)}";
    }

    /// <summary>What a goal does, as something to do: "ganz herunter, Lamellen 50 %", "auf 24 °C kühlen".</summary>
    public static string Then(Goal goal) => goal.On switch
    {
        true => Words.Doing(goal), false => "ausschalten",
        _ => goal.Position switch { 0 => "ganz hoch", 100 => "ganz herunter", var p => $"auf {p} %" } + (goal.Slats is { } slats && goal.Position > 0 ? $", Lamellen {slats} %" : ""),
    };

    private static string Of(RuleCondition c) => c.Kind switch
    {
        ConditionKind.Gust => $"Böen ab {c.Limit:0} km/h",
        ConditionKind.Alert => "Warnung vor Wind oder Gewitter",
        ConditionKind.Sun => $"Sonne ab {c.Limit:0} W/m²",
        ConditionKind.Temperature => $"draußen ab {c.Limit:0} °C",
        ConditionKind.MaxToday => $"heute ab {c.Limit:0} °C",
        ConditionKind.Indoor => $"Raum ab {c.Limit:0} °C",
        ConditionKind.Chilly => $"Raum bis {c.Limit:0} °C",
        ConditionKind.Running => $"läuft seit {c.Limit:0} Std.",
        ConditionKind.Shaded => "Raum beschattet",
        _ => "Nacht",
    };

    public static string Targets(RuleSpec spec, IReadOnlyList<Device> devices, IReadOnlyList<DeviceGroup> groups)
    {
        var parts = spec.Kinds.Select(Words.All).ToList();
        parts.AddRange(groups.Where(g => spec.Groups.Contains(g.Id)).Select(g => g.Name));
        parts.AddRange(devices.Where(d => spec.Devices.Contains(d.Id) && !spec.Kinds.Contains(d.Kind)).Select(d => d.Name));
        return parts.Count == 0 ? "Kein Gerät" : string.Join(", ", parts);
    }

    /// <summary>What keeps the rules from working as one would expect, each as a sentence.</summary>
    public static IReadOnlyList<string> Gaps(IReadOnlyList<HomeRule> rules, IReadOnlyList<Device> devices, int places)
    {
        var gaps = new List<string>();
        var used = rules.Where(r => r.Mode != RuleMode.Off).ToList();
        var all = devices.Where(d => !d.Gone).Select(d => (Device: d, Can: HomeJson.Read<DeviceFeatures>(d.Features))).Select(d => (d.Device, d.Can, Rules: used.Where(r => r.Spec.Covers(d.Device.Id, d.Device.Kind, d.Can, d.Device.Groups.Select(g => g.Id))).ToList())).ToList();
        var seen = all.Where(d => d.Rules.Count > 0).ToList();
        void Add(IEnumerable<Device> found, Func<string, string> sentence) { if (Names(found) is { Length: > 0 } names) gaps.Add(sentence(names)); }

        Add(seen.Where(d => d.Device.Kind == DeviceKind.Blind && d.Rules.Any(r => r is { Level: RuleLevel.Comfort, Mode: RuleMode.Active })
                && !d.Rules.Any(r => r is { Level: RuleLevel.Protection, Mode: RuleMode.Active } && r.Spec.WatchesWind)).Select(d => d.Device),
            names => $"Kein aktiver Windschutz für {names}. Ohne ihn fährt nsgHomeControl keine Jalousie von selbst herunter.");
        Add(seen.Where(d => d.Device.Facing is null && d.Rules.Any(r => r.Spec.When.Any(c => c.Kind == ConditionKind.Sun))).Select(d => d.Device),
            names => $"Himmelsrichtung fehlt bei {names}. Ohne sie weiß nsgHomeControl nicht, wann die Sonne aufs Fenster scheint. Du trägst sie unter Geräte ein.");
        bool Asks(IEnumerable<HomeRule> of, ConditionKind kind) => of.Any(r => r.Spec.When.Any(c => c.Kind == kind));
        Add(seen.Where(d => !d.Can.Power && Asks(d.Rules, ConditionKind.Indoor) && (d.Device.RoomId is null || !all.Any(o => o.Can.Power && o.Device.RoomId == d.Device.RoomId))).Select(d => d.Device),
            names => $"Im Raum von {names} misst kein Gerät die Temperatur. Eine Regel, die danach fragt, tut dort nichts. Messen kann eine Klimaanlage im selben Raum.");
        // What observes may count on what observes, what is active only on what is active.
        Add(seen.Where(d => d.Rules.Any(r => Asks([r], ConditionKind.Shaded) && (d.Device.RoomId is null || !all.Any(o => o.Device.RoomId == d.Device.RoomId
                && o.Rules.Any(s => s is { Level: RuleLevel.Comfort, Spec: { IsClimate: false, Position: >= 50 } } && s.Mode >= r.Mode))))).Select(d => d.Device),
            names => $"{names}: Im selben Raum fährt keine passende Regel eine Jalousie oder einen Rollladen herunter. Auf Schatten wartet die Klimaanlage dort deshalb nicht.");
        foreach (var (device, can, of) in seen)
            foreach (var mode in of.Select(r => r.Spec.Climate).Where(c => c is { Act: ClimateAct.On, Mode: { } m } && !can.Modes.Contains(m)).Select(c => c!.Mode!.Value).Distinct())
                gaps.Add($"{device.Name} kennt die Betriebsart „{Words.Of(mode)}“ nicht. Die Regel dafür tut dort nichts.");
        if (places == 0) gaps.Add("Es gibt noch keinen Ort. Ohne ihn fehlt den Regeln das Wetter.");
        else if (places > 1) Add(seen.Where(d => d.Device.RoomId is null).Select(d => d.Device), names => $"{names}: Kein Raum gewählt. Bei mehreren Orten weiß nsgHomeControl sonst nicht, welches Wetter gilt.");
        foreach (var rule in used.Where(r => seen.All(d => !d.Rules.Contains(r)))) gaps.Add($"Die Regel „{rule.Name}“ gilt gerade für kein Gerät.");
        return gaps;
    }

    private static string Names(IEnumerable<Device> devices) => Words.List(devices.Select(d => d.Name).Order(StringComparer.Create(Ui.De, true)));
}
