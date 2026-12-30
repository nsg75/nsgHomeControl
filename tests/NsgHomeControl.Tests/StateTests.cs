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
                await db.Database.ExecuteSqlRawAsync("DROP TABLE \"GroupDevices\"; DROP TABLE \"Groups\"; DROP TABLE \"Scenes\"; DROP TABLE \"Entries\";");
                db.Users.Add(new User { UserName = "admin", DisplayName = "Admin" });
                db.Devices.Add(new Device { Key = "k1", VendorName = "Tür", System = new HomeSystem { Type = "fake", Name = "Test" } });
                await db.SaveChangesAsync();
            }

            await using (var db = new AppDbContext(options))
            {
                Assert.Equal(["Entries", "GroupDevices", "Groups", "Scenes"], (await SchemaUpgrader.UpgradeAsync(db)).Order());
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
