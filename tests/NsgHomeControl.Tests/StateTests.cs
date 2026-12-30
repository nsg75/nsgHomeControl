using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NsgHomeControl.Connectors;
using NsgHomeControl.Web.Data;
using NsgHomeControl.Web.Home;

namespace NsgHomeControl.Tests;

public class StateTests
{
    [Fact]
    public async Task A_report_never_loses_the_order_that_is_being_sent()
    {
        var state = new HomeState();
        state.Report(1, DeviceState.Unknown, true);
        using var stop = new CancellationTokenSource();
        var reports = Task.Run(() => { for (var i = 0; !stop.IsCancellationRequested; i++) state.Report(1, new DeviceState { Position = i % 100 }, true); });
        for (var i = 0; i < 20_000; i++)
        {
            var order = i.ToString();
            state.Update(1, d => d with { OrderId = order });
            Assert.Equal(order, state.Device(1)!.OrderId);
        }

        await stop.CancelAsync();
        await reports;
        Assert.Equal("19999", state.Device(1)!.OrderId);
    }

    private static readonly DeviceState Silent = new() { MyPosition = 70, MySlats = 40 };

    [Fact]
    public void What_a_device_does_not_say_is_assumed_from_its_last_order()
    {
        var there = Assumption.After(Silent, new DeviceCommand { Position = 50, Slats = 30 });
        Assert.True(there is { Position: 50, PositionAssumed: true, Slats: 30, SlatsAssumed: true });
        // The slats alone leave the height, a height alone turns the slats somehow.
        Assert.True(Assumption.After(there, new DeviceCommand { Slats = 90 }) is { Position: 50, Slats: 90 });
        Assert.True(Assumption.After(there, new DeviceCommand { Position = 80 }) is { Position: 80, Slats: null, SlatsAssumed: false });
        Assert.True(Assumption.After(there, new DeviceCommand { My = true }) is { Position: 70, PositionAssumed: true, Slats: 40 });
        Assert.Equal(there, Assumption.After(there, new DeviceCommand { Stop = true }));
        Assert.True(Assumption.After(there, new DeviceCommand { MyPosition = 20 }) is { Position: 50, MyPosition: 20, MySlats: 40 });
        // Without a known my position nobody knows where it went.
        Assert.True(Assumption.After(there with { MyPosition = null }, new DeviceCommand { My = true }) is { Position: null, PositionAssumed: false });
        // Broken off on the way it is anywhere; the slats alone do not change the height.
        Assert.Equal(Silent, Assumption.Lost(there, new DeviceCommand { Position = 0 }));
        Assert.True(Assumption.Lost(there, new DeviceCommand { Slats = 0 }) is { Position: 50, Slats: null });
    }

    [Fact]
    public void What_a_device_says_itself_always_counts_more()
    {
        var known = new DeviceState { Position = 48, Slats = 20 };
        Assert.Equal(known, Assumption.After(known, new DeviceCommand { Position = 50, Slats = 30 }));
        Assert.Equal(known, Assumption.Lost(known, new DeviceCommand { Position = 50 }));
        Assert.Equal(known, Assumption.Keep(new DeviceState { Position = 50, PositionAssumed = true, Slats = 30, SlatsAssumed = true }, known));
        // It says nothing any more: what was known stays, but nobody vouches for it.
        Assert.Equal(known with { PositionAssumed = true, SlatsAssumed = true }, Assumption.Keep(known, new DeviceState()));
        // An air conditioner has nothing to assume.
        var air = new DeviceState { On = true, Target = 22 };
        Assert.Equal(air, Assumption.After(air, new DeviceCommand { Target = 24 }));
        Assert.Equal(air with { On = false }, Assumption.Keep(air, air with { On = false }));
    }

    [Fact]
    public void An_order_that_is_broken_off_leaves_the_position_open()
    {
        var state = new HomeState();
        state.Set(1, new LiveDevice(new DeviceState { Position = 0, PositionAssumed = true }, true, null, null));
        state.Begin(1, "a", new DeviceCommand { Position = 100 });
        Assert.Equal(0, state.Device(1)!.State.Position);
        state.Begin(1, "b", new DeviceCommand { Stop = true });
        state.End(1, "a", false, Assumption.After);
        Assert.Equal("b", state.Device(1)!.OrderId);
        state.End(1, "b", true, Assumption.After);
        Assert.Null(state.Device(1)!.State.Position);
    }

    [Fact]
    public void A_command_that_says_where_to_go_loses_nothing_of_the_one_before()
    {
        var there = Silent with { Position = 20, PositionAssumed = true, Slats = 30, SlatsAssumed = true };
        DeviceCommand down = new() { Position = 100 }, slats = new() { Slats = 80 }, my = new() { My = true }, stop = new() { Stop = true };
        foreach (var running in new[] { down, slats, my }) foreach (var next in new[] { down, my }) Assert.Equal(there, Assumption.BrokenOff(there, running, next));
        Assert.Equal(there, Assumption.BrokenOff(there, slats, slats));
        // Stopped halfway, or sent to a my position nobody knows and then only told about its slats.
        Assert.Null(Assumption.BrokenOff(there, down, stop).Position);
        Assert.Null(Assumption.BrokenOff(there, my, slats).Position);
        Assert.True(Assumption.BrokenOff(there, slats, stop) is { Position: 20, Slats: null });
    }

    [Fact]
    public void Slats_turned_on_the_way_do_not_stop_the_blind()
    {
        static (string? Problem, DeviceCommand Command) Ask(DeviceCommand? running, DeviceCommand next, DeviceState? state = null)
        {
            var problem = Assumption.OnTheWay(new LiveDevice(state ?? Silent, true, null, running is null ? null : "a") { Command = running }, ref next);
            return (problem, next);
        }

        var slats = new DeviceCommand { Slats = 30 };
        Assert.Equal((null, new DeviceCommand { Position = 60, Slats = 30 }), Ask(new DeviceCommand { Position = 60, Slats = 90 }, slats));
        Assert.Equal((null, new DeviceCommand { Position = 70, Slats = 30 }), Ask(new DeviceCommand { My = true }, slats));
        Assert.Equal((null, slats), Ask(new DeviceCommand { My = true }, slats, DeviceState.Unknown));
        Assert.Equal((null, slats), Ask(new DeviceCommand { Slats = 90 }, slats));
        Assert.Equal((null, slats), Ask(new DeviceCommand { Stop = true }, slats));
        Assert.Equal((null, slats), Ask(null, slats));
        Assert.Contains("fährt gerade hoch", Ask(new DeviceCommand { Position = 0 }, slats).Problem);
        // Everything else goes out as it is.
        Assert.Equal((null, new DeviceCommand { Position = 10, Slats = 5 }), Ask(new DeviceCommand { Position = 0 }, new DeviceCommand { Position = 10, Slats = 5 }));
        Assert.Equal((null, new DeviceCommand { Stop = true }), Ask(new DeviceCommand { Position = 0 }, new DeviceCommand { Stop = true }));
    }

    [Fact]
    public void An_order_that_never_went_out_leaves_the_one_before_unknown()
    {
        var there = new DeviceState { Position = 0, PositionAssumed = true };
        var state = new HomeState();
        state.Set(1, new LiveDevice(there, true, null, null));
        // Nothing was under way: it still stands where it stood.
        state.Begin(1, "a", new DeviceCommand { Position = 50 });
        state.End(1, "a", false);
        Assert.Equal(there, state.Device(1)!.State);
        state.Begin(1, "b", new DeviceCommand { Position = 100 });
        state.Begin(1, "c", new DeviceCommand { Position = 50 });
        state.End(1, "c", false);
        Assert.Null(state.Device(1)!.State.Position);
        Assert.Null(state.Device(1)!.Overtaken);
    }

    [Fact]
    public async Task A_newer_version_adds_its_tables_and_keeps_the_data()
    {
        var file = Path.Combine(Path.GetTempPath(), $"nsghomecontrol-test-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options;
            await using (var db = new AppDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                // As it was before groups and scenes.
                await db.Database.ExecuteSqlRawAsync("DROP TABLE \"GroupDevices\"; DROP TABLE \"Groups\"; DROP TABLE \"Scenes\"; DROP TABLE \"Entries\"; ALTER TABLE \"Rooms\" DROP COLUMN \"Rank\";");
                db.Users.Add(new User { UserName = "admin", DisplayName = "Admin" });
                db.Devices.Add(new Device { Key = "k1", VendorName = "Tür", System = new HomeSystem { Type = "fake", Name = "Test" } });
                await db.SaveChangesAsync();
            }

            await using (var db = new AppDbContext(options))
            {
                Assert.Equal(["Entries", "GroupDevices", "Groups", "Rooms.Rank", "Scenes"], (await SchemaUpgrader.UpgradeAsync(db)).Order());
                db.Entries.Add(new Entry { Subject = "Test" });
                db.Scenes.Add(new Scene { Name = "Hell" });
                db.Groups.Add(new DeviceGroup { Name = "Ostseite", Devices = await db.Devices.ToListAsync() });
                await db.SaveChangesAsync();
                Assert.Equal(1, await db.Users.CountAsync());
                // The end of a device takes it out of its groups, nothing more.
                await db.Devices.ExecuteDeleteAsync();
                Assert.Empty((await db.Groups.AsNoTracking().Include(g => g.Devices).SingleAsync()).Devices);
                Assert.Empty(await SchemaUpgrader.UpgradeAsync(db));
            }
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            File.Delete(file);
        }
    }
}
