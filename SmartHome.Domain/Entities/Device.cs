using SmartHome.Domain.Enums;

namespace SmartHome.Domain.Entities;

public class Room
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Floor { get; set; } = 1;
    public string Description { get; set; } = string.Empty;
    public string Icon { get; set; } = "home";

    public ICollection<Device> Devices { get; set; } = new List<Device>();
    public ICollection<Sensor> Sensors { get; set; } = new List<Sensor>();
}

public class Device
{
    public long Id { get; set; }
    public long RoomId { get; set; }
    public string Name { get; set; } = string.Empty;
    public DeviceCategory Category { get; set; }
    public DeviceStatus Status { get; set; } = DeviceStatus.Off;
    public bool IsOnline { get; set; } = true;

    // Lighting parameters
    public int? Brightness { get; set; }          // 0..100
    public int? ColorTemperature { get; set; }    // 2700..6500 K
    public string? ColorHex { get; set; }         // #RRGGBB
    public bool SupportsDimming { get; set; }
    public bool SupportsColor { get; set; }

    // Climate parameters
    public decimal? TargetTemperature { get; set; } // 10..35 °C
    public ClimateMode? ClimateMode { get; set; }
    public bool AutoClimateEnabled { get; set; }

    // Security / Lock parameters
    public bool? IsLocked { get; set; }

    // Power & protocol metadata
    public decimal RatedPowerWatts { get; set; } = 15m;
    public decimal CurrentPowerWatts { get; set; } = 0m;
    public string Protocol { get; set; } = "MQTT";
    public string EndpointAddress { get; set; } = string.Empty;
    public string SettingsJson { get; set; } = "{}";
    public string? ScheduleJson { get; set; }

    public DateTimeOffset LastSeenAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public Room Room { get; set; } = null!;
    public ICollection<UserDevicePermission> UserPermissions { get; set; } = new List<UserDevicePermission>();
    public ICollection<EnergyMetric> EnergyMetrics { get; set; } = new List<EnergyMetric>();
    public ICollection<SystemEvent> SystemEvents { get; set; } = new List<SystemEvent>();
}

public class LightGroup
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public string DeviceIdsJson { get; set; } = "[]";
    public bool IsOn { get; set; }
    public int Brightness { get; set; } = 80;
    public int ColorTemperature { get; set; } = 4000;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
