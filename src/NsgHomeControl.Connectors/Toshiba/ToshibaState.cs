namespace NsgHomeControl.Connectors.Toshiba;

/// <summary>
/// The state of an indoor unit as Toshiba sends it: 19 bytes in hex, 0xFF means "not said". A command is the same block with only the
/// fields to change. Learned from Toshiba-AC-control (Apache 2.0, https://github.com/KaSroka/Toshiba-AC-control).
/// </summary>
public sealed class ToshibaState
{
    public const int MinTarget = 17;
    public const int MaxTarget = 30;

    private const int Length = 19;
    private const byte NotSaid = 0xFF;
    private const int Power = 0, ModeByte = 1, Target = 2, FanByte = 3, Louvre = 4, Merit = 6, Indoor = 8, Outdoor = 9, SelfCleaning = 14;
    private const byte On = 0x30, Off = 0x31, CleaningOn = 0x18, CleaningOff = 0x10;

    // The extras in the lower half of the merit byte.
    private const int HighPower = 1, Quiet1 = 2, Eco = 3, FrostGuard = 4, SleepCare = 5, Floor = 6, Quiet2 = 10;

    private static readonly byte[] Modes = [0x41, 0x42, 0x43, 0x44, 0x45];
    private static readonly byte[] Fans = [0x41, 0x31, 0x32, 0x33, 0x34, 0x35, 0x36];
    private static readonly byte[] Flows = [0x31, 0x41, 0x42, 0x43, 0x50, 0x51, 0x52, 0x53, 0x54];

    private readonly byte[] _bytes;

    private ToshibaState(byte[] bytes) => _bytes = bytes;

    /// <summary>Reads a block; bytes a newer unit adds at the end are ignored.</summary>
    public static ToshibaState Parse(string hex)
    {
        if (hex.Length < Length * 2) throw new FormatException("The state of the air conditioner is too short.");
        return new ToshibaState(Convert.FromHexString(hex[..(Length * 2)]));
    }

    /// <summary>A command that changes the target temperature and leaves everything else as it is.</summary>
    public static ToshibaState OnlyTarget(int celsius)
    {
        if (celsius is < MinTarget or > MaxTarget) throw new ArgumentOutOfRangeException(nameof(celsius));
        var bytes = Nothing();
        bytes[Target] = (byte)celsius;
        return new ToshibaState(bytes);
    }

    /// <summary>What a heartbeat says: the two temperatures, one byte in hex each.</summary>
    public static ToshibaState Temperatures(string? indoor, string? outdoor)
    {
        var bytes = Nothing();
        if (indoor is not null) bytes[Indoor] = Convert.FromHexString(indoor)[0];
        if (outdoor is not null) bytes[Outdoor] = Convert.FromHexString(outdoor)[0];
        return new ToshibaState(bytes);
    }

    /// <summary>The block that carries out a command on a unit that is in this state now.</summary>
    public ToshibaState CommandFor(DeviceCommand command)
    {
        var bytes = Nothing();
        if (command.On is { } on) bytes[Power] = on ? On : Off;
        if (command.Mode is { } mode) bytes[ModeByte] = Modes[(int)mode];
        if (command.Target is { } target) bytes[Target] = OnlyTarget(target)._bytes[Target];
        if (command.Fan is { } fan) bytes[FanByte] = Fans[(int)fan];
        if (command.Air is { } air) bytes[Louvre] = Flows[(int)air];

        // A unit that cleans itself after switching off only starts when it is told to stop cleaning.
        if (command.On == true && _bytes[SelfCleaning] == CleaningOn) bytes[SelfCleaning] = CleaningOff;

        // An extra that does not exist in the new mode is switched off along with it, like Toshiba's own app does. The same for the frost
        // guard (8 °C) when somebody asks for a normal temperature.
        var then = With(new ToshibaState(bytes));
        var (fireplace, extra) = (then._bytes[Merit] >> 4, then._bytes[Merit] & 0xF);
        var dropExtra = then._bytes[ModeByte] switch
        {
            0x43 => extra == FrostGuard && command.Target is not null,
            0x44 or 0x45 => extra is HighPower or Quiet1 or Eco or FrostGuard or SleepCare or Floor or Quiet2,
            _ => extra is FrostGuard or SleepCare or Floor,
        };
        var dropFireplace = then._bytes[ModeByte] != 0x43 && fireplace is 2 or 3;
        if (dropExtra || dropFireplace) bytes[Merit] = (byte)((dropFireplace ? 0x00 : 0xF0) | (dropExtra ? 0x0 : 0xF));
        return new ToshibaState(bytes);
    }

    /// <summary>Whether this state fulfils a command: everything the command says is so.</summary>
    public bool Fulfils(ToshibaState command)
        => new[] { Power, ModeByte, Target, FanByte, Louvre }.All(i => command._bytes[i] == NotSaid || command._bytes[i] == _bytes[i]);

    /// <summary>The state in the words every brand shares.</summary>
    public DeviceState ToDeviceState() => new()
    {
        On = IsOn,
        Mode = Find(Modes, _bytes[ModeByte]) is { } mode ? (AcMode)mode : null,
        Fan = Find(Fans, _bytes[FanByte]) is { } fan ? (FanLevel)fan : null,
        Air = Find(Flows, _bytes[Louvre]) is { } flow ? (AirFlow)flow : null,
        // With the frost guard the unit counts 16 degrees more than it keeps.
        Target = _bytes[ModeByte] == 0x43 && (_bytes[Merit] & 0xF) == FrostGuard ? TargetTemperature - 16 : TargetTemperature,
        Indoor = IndoorTemperature,
        Outdoor = OutdoorTemperature,
    };

    private static byte[] Nothing() => [.. Enumerable.Repeat(NotSaid, Length)];

    private static int? Find(byte[] codes, byte code) => Array.IndexOf(codes, code) is >= 0 and var i ? i : null;

    public string ToHex() => Convert.ToHexStringLower(_bytes);

    public bool? IsOn => _bytes[Power] switch { On => true, Off => false, _ => null };

    public string? Mode => _bytes[ModeByte] switch
    {
        0x41 => "Auto", 0x42 => "Kühlen", 0x43 => "Heizen", 0x44 => "Trocknen", 0x45 => "Lüften", _ => null,
    };

    public string? Fan => _bytes[FanByte] switch
    {
        0x41 => "Auto", 0x31 => "Leise", 0x32 => "1", 0x33 => "2", 0x34 => "3", 0x35 => "4", 0x36 => "5", _ => null,
    };

    public int? TargetTemperature => Temperature(_bytes[Target]);
    public int? IndoorTemperature => Temperature(_bytes[Indoor]);
    public int? OutdoorTemperature => Temperature(_bytes[Outdoor]);

    /// <summary>Takes over what an update says and keeps the rest.</summary>
    public ToshibaState With(ToshibaState update)
    {
        var bytes = (byte[])_bytes.Clone();
        for (var i = 0; i < Length; i++)
        {
            if (i == Merit)
            {
                // Two features share this byte, each says "not said" with 0xF.
                var high = update._bytes[i] >> 4 == 0xF ? bytes[i] >> 4 : update._bytes[i] >> 4;
                var low = (update._bytes[i] & 0xF) == 0xF ? bytes[i] & 0xF : update._bytes[i] & 0xF;
                bytes[i] = (byte)(high << 4 | low);
            }
            else if (update._bytes[i] != NotSaid)
            {
                bytes[i] = update._bytes[i];
            }
        }

        return new ToshibaState(bytes);
    }

    // Signed; -1 would look like "not said" and is sent as 126, 127 and -128 mean "no sensor value".
    private static int? Temperature(byte raw) => (sbyte)raw switch { -1 or 127 or -128 => null, 126 => -1, var t => t };
}
