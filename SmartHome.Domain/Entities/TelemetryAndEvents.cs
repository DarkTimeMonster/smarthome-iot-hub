using SmartHome.Domain.Enums;

namespace SmartHome.Domain.Entities;

public class EnergyMetric
{
    public long Id { get; set; }
    public long DeviceId { get; set; }
    public decimal PowerWatts { get; set; }
    public decimal ConsumedKwh { get; set; }
    public DateTimeOffset RecordedAt { get; set; } = DateTimeOffset.UtcNow;

    public Device Device { get; set; } = null!;
}

public class SystemEvent
{
    public long Id { get; set; }
    public long? UserId { get; set; }
    public long? DeviceId { get; set; }
    public long? SensorId { get; set; }
    public long? ScenarioId { get; set; }
    public EventType EventType { get; set; }
    public EventSeverity Severity { get; set; } = EventSeverity.Info;
    public bool IsAlert { get; set; } = false; // Surfacing alerts directly from SystemEvents avoids duplicating rows per user
    public string Title { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public User? User { get; set; }
    public Device? Device { get; set; }
    public Sensor? Sensor { get; set; }
    public AutomationScenario? Scenario { get; set; }
}

public class SecurityState
{
    public long Id { get; set; }
    public bool IsArmed { get; set; } = false;
    public string Mode { get; set; } = "Снято с охраны";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public string? UpdatedBy { get; set; }
}

/// <summary>
/// Single-row real hub integration & database retention configuration (like Home Assistant Recorder + MQTT config).
/// </summary>
public class HubSettings
{
    public long Id { get; set; } = 1;
    public bool MqttEnabled { get; set; } = false;
    public string MqttHost { get; set; } = "localhost";
    public int MqttPort { get; set; } = 1883;
    public string? MqttUsername { get; set; }
    public string? MqttPassword { get; set; }
    public bool MqttUseTls { get; set; } = false;

    // Tuya / Smart Life Cloud OpenAPI integration (real Wi-Fi smart plugs, bulbs, switches)
    public bool TuyaEnabled { get; set; } = false;
    public string TuyaRegion { get; set; } = "eu"; // eu, eu-west, us, us-east, cn, in
    public string? TuyaClientId { get; set; }
    public string? TuyaClientSecret { get; set; }
    public string? TuyaUserUid { get; set; }

    // Tuya / Smart Life QR Device Sharing session (Home Assistant protocol — ZERO iot.tuya.com developer keys needed!)
    public string? TuyaSharingUserCode { get; set; }
    public string? TuyaSharingEndpoint { get; set; }
    public string? TuyaSharingAccessToken { get; set; }
    public string? TuyaSharingRefreshToken { get; set; }
    public string? TuyaSharingUid { get; set; }
    public DateTimeOffset? TuyaSharingExpireAtUtc { get; set; }

    // Recorder retention policy to keep PostgreSQL compact
    public int ReadingsRetentionDays { get; set; } = 10;
    public int EventsRetentionDays { get; set; } = 30;
    public int EnergyRetentionDays { get; set; } = 30;

    // User's local UTC offset in minutes (auto-synced from browser so Render UTC servers run schedules on user's local clock)
    public int TimeZoneOffsetMinutes { get; set; } = 120;

    // Electricity tariff & currency for accurate local cost calculations (default: 1.40 руб. ПМР / kWh, editable in UI)
    public decimal ElectricityTariff { get; set; } = 1.40m;
    public string CurrencyLabel { get; set; } = "руб. ПМР";
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
