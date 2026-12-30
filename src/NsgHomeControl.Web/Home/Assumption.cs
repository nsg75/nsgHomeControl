using NsgHomeControl.Connectors;

namespace NsgHomeControl.Web.Home;

/// <summary>
/// Where a device probably is when it does not say so itself: where it was sent to last. Many motors behind a radio switch never report their
/// position. What is assumed is marked, so the page can say "vermutlich" and the wind protection does not rely on it.
/// </summary>
public static class Assumption
{
    /// <summary>What a report leaves out stays as it was, but only as an assumption: the device does not vouch for it any more.</summary>
    public static DeviceState Keep(DeviceState before, DeviceState now) => now with
    {
        Position = now.Position ?? before.Position, PositionAssumed = now.Position is null && before.Position is not null,
        Slats = now.Slats ?? before.Slats, SlatsAssumed = now.Slats is null && before.Slats is not null,
        MyPosition = now.MyPosition ?? before.MyPosition, MySlats = now.MySlats ?? before.MySlats,
    };

    /// <summary>After an order that was carried out, as far as anybody knows. What the device reports itself always counts more.</summary>
    public static DeviceState After(DeviceState state, DeviceCommand command)
    {
        if (command.IsSetting) return state with { MyPosition = command.MyPosition ?? state.MyPosition, MySlats = command.MySlats ?? state.MySlats };
        if (command.Stop) return state;
        var position = command.My ? state.MyPosition : command.Position;
        if (Moves(command) && IsOpen(state.Position, state.PositionAssumed)) state = state with { Position = position, PositionAssumed = position is not null };
        if ((Moves(command) || command.Slats is not null) && IsOpen(state.Slats, state.SlatsAssumed))
        {
            // All the way up there are no slats to speak of, and on its way a blind turns them without being asked.
            var slats = position == 0 ? null : command.My ? state.MySlats : command.Slats;
            state = state with { Slats = slats, SlatsAssumed = slats is not null };
        }

        return state;
    }

    /// <summary>After an order that was broken off: whatever it moved is somewhere now.</summary>
    public static DeviceState Lost(DeviceState state, DeviceCommand command)
    {
        if (Moves(command) && state.PositionAssumed) state = state with { Position = null, PositionAssumed = false };
        if ((Moves(command) || command.Slats is not null) && state.SlatsAssumed) state = state with { Slats = null, SlatsAssumed = false };
        return state;
    }

    /// <summary>
    /// When another command comes before the last one is done. If it says itself where everything shall be, nothing is lost: what was known stays
    /// until then. A stop in between leaves the device anywhere.
    /// </summary>
    public static DeviceState BrokenOff(DeviceState state, DeviceCommand running, DeviceCommand next)
        => Moves(next) || next.Slats is not null && !Moves(running) ? state : Lost(state, running);

    /// <summary>
    /// Slats turned while the blind is still on its way. Alone, that command would stop it halfway, so it is told both: go on, and turn them at the
    /// end. Answers why that is not possible, or null.
    /// </summary>
    public static string? OnTheWay(LiveDevice? live, ref DeviceCommand command)
    {
        if (command.Slats is null || command.Position is not null || live is not { OrderId: not null, Command: { } running }) return null;
        var target = running.My ? live.State.MyPosition : running.Position;
        if (target == 0) return "Die Jalousie fährt gerade hoch. Die Lamellen lassen sich danach verstellen.";
        if (target is not null) command = command with { Position = target };
        return null;
    }

    public static bool Moves(DeviceCommand command) => command.Position is not null || command.My;

    private static bool IsOpen(int? value, bool assumed) => value is null || assumed;
}
