using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using NsgHome.Connectors;
using NsgHome.Web.Data;
using NsgHome.Web.Home;

namespace NsgHome.Tests;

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
        var file = Path.Combine(Path.GetTempPath(), $"nsghome-test-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<AppDbContext>().UseSqlite($"Data Source={file};Pooling=False").Options;
            await using (var db = new AppDbContext(options))
            {
                await db.Database.EnsureCreatedAsync();
                await db.Database.ExecuteSqlRawAsync("DROP TABLE \"Entries\";");
                db.Users.Add(new User { UserName = "admin", DisplayName = "Admin" });
                await db.SaveChangesAsync();
            }

            await using (var db = new AppDbContext(options))
            {
                Assert.Equal(["Entries"], await SchemaUpgrader.UpgradeAsync(db));
                db.Entries.Add(new Entry { Subject = "Test" });
                await db.SaveChangesAsync();
                Assert.Equal(1, await db.Users.CountAsync());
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
