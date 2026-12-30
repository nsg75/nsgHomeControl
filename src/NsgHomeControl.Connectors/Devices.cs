using System.Text.Json.Serialization;

namespace NsgHomeControl.Connectors;

/// <summary>What a device is. It only decides the symbol and the wording; what can be operated follows from <see cref="DeviceFeatures"/>.</summary>
public enum DeviceKind
{
    Other = 0,
    /// <summary>Exterior venetian blind: sensitive to wind.</summary>
    Blind = 1,
    /// <summary>Roller shutter.</summary>
    Shutter = 2,
    AirConditioner = 3,
}

public enum AcMode { Auto, Cool, Heat, Dry, Fan }

public enum FanLevel { Auto, Quiet, Low, MediumLow, Medium, MediumHigh, High }

/// <summary>Where the air goes: the louvres swing or stand still (at one of five heights on newer units).</summary>
public enum AirFlow { Still, Vertical, Horizontal, Both, Position1, Position2, Position3, Position4, Position5 }

public sealed record TemperatureRange(int Min, int Max);

/// <summary>What a device can do, the same words for every brand.</summary>
public sealed record DeviceFeatures
{
    /// <summary>Goes all the way up and down.</summary>
    public bool UpDown { get; init; }
    /// <summary>Goes to any position in between.</summary>
    public bool Position { get; init; }
    public bool Stop { get; init; }
    public bool Slats { get; init; }
    /// <summary>Goes to a position kept in the motor, like the "my" key of a Somfy switch.</summary>
    public bool My { get; init; }
    /// <summary>That position can be set anew from here, with <see cref="SetMySlats"/> also the angle of the slats.</summary>
    public bool SetMy { get; init; }
    public bool SetMySlats { get; init; }
    public bool Power { get; init; }
    public IReadOnlyList<AcMode> Modes { get; init; } = [];
    public TemperatureRange? Target { get; init; }
    public IReadOnlyList<FanLevel> Fans { get; init; } = [];
    public IReadOnlyList<AirFlow> AirFlows { get; init; } = [];
    /// <summary>False: the device never says what it does (RTS radio); what is shown was only sent.</summary>
    public bool Reports { get; init; } = true;
}

/// <summary>The state of a device; null means "not known", never "zero".</summary>
public sealed record DeviceState
{
    /// <summary>0 = all the way up, 100 = all the way down.</summary>
    public int? Position { get; init; }
    /// <summary>0 = open, 100 = closed.</summary>
    public int? Slats { get; init; }
    /// <summary>The device did not report this itself; it is where it was sent to last.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PositionAssumed { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SlatsAssumed { get; init; }
    /// <summary>The position kept in the motor.</summary>
    public int? MyPosition { get; init; }
    public int? MySlats { get; init; }
    public bool? On { get; init; }
    public AcMode? Mode { get; init; }
    public int? Target { get; init; }
    public FanLevel? Fan { get; init; }
    public AirFlow? Air { get; init; }
    public int? Indoor { get; init; }
    public int? Outdoor { get; init; }
    /// <summary>Who holds the motor right now, in words ("Windsensor"); null: nobody.</summary>
    public string? LockedBy { get; init; }

    public static readonly DeviceState Unknown = new();
}

/// <summary>What a device shall do. Everything in one command goes out together: position and slats one after the other would interrupt each other.</summary>
public sealed record DeviceCommand
{
    public int? Position { get; init; }
    public int? Slats { get; init; }
    public bool Stop { get; init; }
    /// <summary>Goes to the position kept in the motor.</summary>
    public bool My { get; init; }
    /// <summary>The position the motor shall keep from now on; nothing moves.</summary>
    public int? MyPosition { get; init; }
    public int? MySlats { get; init; }
    public bool? On { get; init; }
    public AcMode? Mode { get; init; }
    public int? Target { get; init; }
    public FanLevel? Fan { get; init; }
    public AirFlow? Air { get; init; }

    [JsonIgnore]
    public bool IsEmpty => this == new DeviceCommand();

    /// <summary>Only sets something in the motor instead of moving it.</summary>
    [JsonIgnore]
    public bool IsSetting => MyPosition is not null || MySlats is not null;

    /// <summary>Why the device cannot do this; null when it can.</summary>
    public string? Problem(DeviceFeatures can)
    {
        if (IsEmpty) return "Der Befehl ist leer.";
        if (Stop && this != new DeviceCommand { Stop = true }) return "Stopp geht nur allein.";
        if (Stop && !can.Stop) return "Das Gerät lässt sich nicht anhalten.";
        if (My && this != new DeviceCommand { My = true }) return "Die my-Position geht nur allein.";
        if (My && !can.My) return "Das Gerät hat keine my-Position.";
        if (IsSetting && this != new DeviceCommand { MyPosition = MyPosition, MySlats = MySlats }) return "Die my-Position lässt sich nur allein festlegen.";
        if (IsSetting && !can.SetMy) return "Die my-Position lässt sich bei diesem Gerät nicht festlegen.";
        if (MySlats is not null && !can.SetMySlats) return "Das Gerät merkt sich keine Lamellen zur my-Position.";
        if (Position is < 0 or > 100 || Slats is < 0 or > 100 || MyPosition is < 0 or > 100 || MySlats is < 0 or > 100) return "Der Wert muss zwischen 0 und 100 % liegen.";
        if (Position is 0 or 100 && !can.UpDown && !can.Position) return "Das Gerät lässt sich nicht fahren.";
        if (Position is > 0 and < 100 && !can.Position) return "Das Gerät kann nur ganz hoch und ganz herunter.";
        if (Slats is not null && !can.Slats) return "Das Gerät hat keine verstellbaren Lamellen.";
        if (On is not null && !can.Power) return "Das Gerät lässt sich nicht schalten.";
        if (Mode is { } mode && !can.Modes.Contains(mode)) return "Diese Betriebsart kennt das Gerät nicht.";
        if (Target is { } target && (can.Target is not { } range || target < range.Min || target > range.Max))
            return can.Target is { } r ? $"Die Temperatur muss zwischen {r.Min} und {r.Max} °C liegen." : "Das Gerät hat keine Zieltemperatur.";
        if (Fan is { } fan && !can.Fans.Contains(fan)) return "Diese Lüfterstufe kennt das Gerät nicht.";
        if (Air is { } air && !can.AirFlows.Contains(air)) return "Diese Luftrichtung kennt das Gerät nicht.";
        return null;
    }
}
