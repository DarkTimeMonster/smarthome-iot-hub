using Microsoft.EntityFrameworkCore;
using SmartHome.Domain.Entities;

namespace SmartHome.DAL;

public class SmartHomeDbContext : DbContext
{
    public SmartHomeDbContext(DbContextOptions<SmartHomeDbContext> options) : base(options) { }

    public DbSet<User> Users => Set<User>();
    public DbSet<UserDevicePermission> UserDevicePermissions => Set<UserDevicePermission>();
    public DbSet<Room> Rooms => Set<Room>();
    public DbSet<Device> Devices => Set<Device>();
    public DbSet<LightGroup> LightGroups => Set<LightGroup>();
    public DbSet<Sensor> Sensors => Set<Sensor>();
    public DbSet<SensorReading> SensorReadings => Set<SensorReading>();
    public DbSet<AutomationScenario> AutomationScenarios => Set<AutomationScenario>();
    public DbSet<EnergyMetric> EnergyMetrics => Set<EnergyMetric>();
    public DbSet<SystemEvent> SystemEvents => Set<SystemEvent>();
    public DbSet<SecurityState> SecurityStates => Set<SecurityState>();
    public DbSet<HubSettings> HubSettings => Set<HubSettings>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        var isPostgres = Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;

        modelBuilder.Entity<User>(e =>
        {
            e.ToTable("users");
            e.HasKey(x => x.Id);
            e.Property(x => x.Login).HasMaxLength(64).IsRequired();
            e.Property(x => x.PasswordHash).HasMaxLength(256).IsRequired();
            e.Property(x => x.FullName).HasMaxLength(150).IsRequired();
            e.Property(x => x.Email).HasMaxLength(150);
            e.HasIndex(x => x.Login).IsUnique();
        });

        modelBuilder.Entity<UserDevicePermission>(e =>
        {
            e.ToTable("user_device_permissions");
            e.HasKey(x => x.Id);
            e.HasIndex(x => new { x.UserId, x.DeviceId }).IsUnique();
            e.HasIndex(x => x.DeviceId);
            e.HasOne(x => x.User).WithMany(u => u.DevicePermissions).HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Device).WithMany(d => d.UserPermissions).HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Room>(e =>
        {
            e.ToTable("rooms");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Description).HasMaxLength(300);
            e.Property(x => x.Icon).HasMaxLength(50);
        });

        modelBuilder.Entity<Device>(e =>
        {
            e.ToTable("devices");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(120).IsRequired();
            e.Property(x => x.ColorHex).HasMaxLength(16);
            e.Property(x => x.Protocol).HasMaxLength(32);
            e.Property(x => x.EndpointAddress).HasMaxLength(250);
            e.Property(x => x.TargetTemperature).HasPrecision(5, 2);
            e.Property(x => x.RatedPowerWatts).HasPrecision(10, 2);
            e.Property(x => x.CurrentPowerWatts).HasPrecision(10, 2);
            if (isPostgres)
            {
                e.Property(x => x.SettingsJson).HasColumnType("jsonb");
                e.Property(x => x.ScheduleJson).HasColumnType("jsonb");
            }
            e.HasIndex(x => x.RoomId);
            e.HasIndex(x => x.Category);
            e.HasOne(x => x.Room).WithMany(r => r.Devices).HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<LightGroup>(e =>
        {
            e.ToTable("light_groups");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(100).IsRequired();
            e.Property(x => x.Description).HasMaxLength(250);
            if (isPostgres) e.Property(x => x.DeviceIdsJson).HasColumnType("jsonb");
        });

        modelBuilder.Entity<Sensor>(e =>
        {
            e.ToTable("sensors");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(120).IsRequired();
            e.Property(x => x.Unit).HasMaxLength(24);
            e.Property(x => x.SourceProtocol).HasMaxLength(32);
            e.Property(x => x.SourceAddress).HasMaxLength(300);
            e.Property(x => x.JsonPath).HasMaxLength(150);
            e.Property(x => x.ApiKey).HasMaxLength(80);
            e.Property(x => x.CurrentValue).HasPrecision(12, 3);
            e.Property(x => x.MinThreshold).HasPrecision(12, 3);
            e.Property(x => x.MaxThreshold).HasPrecision(12, 3);
            e.HasIndex(x => x.RoomId);
            e.HasIndex(x => x.Type);
            e.HasIndex(x => x.ApiKey).IsUnique();
            e.HasOne(x => x.Room).WithMany(r => r.Sensors).HasForeignKey(x => x.RoomId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<SensorReading>(e =>
        {
            e.ToTable("sensor_readings");
            e.HasKey(x => x.Id);
            e.Property(x => x.Value).HasPrecision(12, 3);
            e.HasIndex(x => new { x.SensorId, x.RecordedAt });
            e.HasOne(x => x.Sensor).WithMany(s => s.Readings).HasForeignKey(x => x.SensorId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AutomationScenario>(e =>
        {
            e.ToTable("automation_scenarios");
            e.HasKey(x => x.Id);
            e.Property(x => x.Name).HasMaxLength(120).IsRequired();
            e.Property(x => x.Description).HasMaxLength(400);
            e.Property(x => x.ScheduleTime).HasMaxLength(16);
            e.Property(x => x.LastStatus).HasMaxLength(250);
            if (isPostgres) e.Property(x => x.FlowGraphJson).HasColumnType("jsonb");
            e.HasIndex(x => x.IsEnabled);
        });

        modelBuilder.Entity<EnergyMetric>(e =>
        {
            e.ToTable("energy_metrics");
            e.HasKey(x => x.Id);
            e.Property(x => x.PowerWatts).HasPrecision(10, 2);
            e.Property(x => x.ConsumedKwh).HasPrecision(12, 4);
            e.HasIndex(x => new { x.DeviceId, x.RecordedAt });
            e.HasIndex(x => x.RecordedAt);
            e.HasOne(x => x.Device).WithMany(d => d.EnergyMetrics).HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<SystemEvent>(e =>
        {
            e.ToTable("system_events");
            e.HasKey(x => x.Id);
            e.Property(x => x.Title).HasMaxLength(200).IsRequired();
            e.Property(x => x.Message).HasMaxLength(1000);
            e.HasIndex(x => x.CreatedAt);
            e.HasIndex(x => new { x.EventType, x.CreatedAt });
            e.HasIndex(x => new { x.IsAlert, x.CreatedAt });
            e.HasOne(x => x.User).WithMany(u => u.SystemEvents).HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Device).WithMany(d => d.SystemEvents).HasForeignKey(x => x.DeviceId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Sensor).WithMany().HasForeignKey(x => x.SensorId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Scenario).WithMany().HasForeignKey(x => x.ScenarioId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<SecurityState>(e =>
        {
            e.ToTable("security_states");
            e.HasKey(x => x.Id);
            e.Property(x => x.Mode).HasMaxLength(64);
            e.Property(x => x.UpdatedBy).HasMaxLength(120);
        });

        modelBuilder.Entity<HubSettings>(e =>
        {
            e.ToTable("hub_settings");
            e.HasKey(x => x.Id);
            e.Property(x => x.MqttHost).HasMaxLength(150);
            e.Property(x => x.MqttUsername).HasMaxLength(100);
            e.Property(x => x.MqttPassword).HasMaxLength(200);
            e.Property(x => x.TuyaRegion).HasMaxLength(24);
            e.Property(x => x.TuyaClientId).HasMaxLength(120);
            e.Property(x => x.TuyaClientSecret).HasMaxLength(160);
            e.Property(x => x.TuyaUserUid).HasMaxLength(120);
            e.Property(x => x.TuyaSharingUserCode).HasMaxLength(64);
            e.Property(x => x.TuyaSharingEndpoint).HasMaxLength(120);
            e.Property(x => x.TuyaSharingAccessToken).HasMaxLength(256);
            e.Property(x => x.TuyaSharingRefreshToken).HasMaxLength(256);
            e.Property(x => x.TuyaSharingUid).HasMaxLength(120);
            e.Property(x => x.CurrencyLabel).HasMaxLength(24);
        });
    }
}
