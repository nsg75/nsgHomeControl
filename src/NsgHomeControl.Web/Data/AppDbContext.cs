using Microsoft.EntityFrameworkCore;

namespace NsgHomeControl.Web.Data;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<UserSession> Sessions => Set<UserSession>();
    public DbSet<HomeSettings> Settings => Set<HomeSettings>();
    public DbSet<Place> Places => Set<Place>();
    public DbSet<Room> Rooms => Set<Room>();
    public DbSet<HomeSystem> Systems => Set<HomeSystem>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<DeviceGroup> Groups => Set<DeviceGroup>();
    public DbSet<Rule> Rules => Set<Rule>();
    public DbSet<Scene> Scenes => Set<Scene>();
    public DbSet<Entry> Entries => Set<Entry>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(e =>
        {
            e.HasIndex(u => u.UserName).IsUnique();
            e.HasIndex(u => u.ExternalSubject);
        });

        modelBuilder.Entity<UserSession>(e =>
        {
            e.HasIndex(s => s.IdentitySessionId);
            e.HasOne(s => s.User).WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<HomeSettings>(e => e.Property(s => s.Id).ValueGeneratedNever());

        modelBuilder.Entity<Room>(e => e.HasOne(r => r.Place).WithMany(p => p.Rooms).HasForeignKey(r => r.PlaceId).OnDelete(DeleteBehavior.Cascade));

        modelBuilder.Entity<Device>(e =>
        {
            e.HasIndex(d => new { d.SystemId, d.Key }).IsUnique();
            e.HasOne(d => d.System).WithMany().HasForeignKey(d => d.SystemId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(d => d.Room).WithMany().HasForeignKey(d => d.RoomId).OnDelete(DeleteBehavior.SetNull);
            e.Ignore(d => d.Name).Ignore(d => d.Kind);
        });

        modelBuilder.Entity<DeviceGroup>(e => e.HasMany(g => g.Devices).WithMany(d => d.Groups).UsingEntity(j => j.ToTable("GroupDevices")));

        modelBuilder.Entity<Entry>(e =>
        {
            e.HasIndex(x => x.AtUtc);
            e.HasIndex(x => x.OrderId);
            // The history outlives the device it is about.
            e.HasOne(x => x.Device).WithMany().HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.SetNull);
        });
    }
}
