using SmartHome.Domain.Enums;

namespace SmartHome.Domain.Entities;

public class Sensor
{
    public long Id { get; set; }
    public long RoomId { get; set; }
    public string Name { get; set; } = string.Empty;
    public SensorType Type { get; set; }
    public string Unit { get; set; } = string.Empty;
    public decimal CurrentValue { get; set; }
    public decimal? MinThreshold { get; set; }
    public decimal? MaxThreshold { get; set; }
    public bool IsOnline { get; set; } = false;
    public bool IsTriggered { get; set; } = false;
    public bool IsSecuritySensor { get; set; } = false;

    // Real hardware ingestion source: "Webhook" (ESP32/Push API), "MQTT" (broker topic), or "HttpPoll" (Shelly/Tasmota/REST JSON)
    public string SourceProtocol { get; set; } = "Webhook";
    public string SourceAddress { get; set; } = string.Empty; // MQTT topic or HTTP URL
    public string? JsonPath { get; set; }                     // e.g. "temperature", "AM2301.Temperature", "current.temperature_2m"
    public string ApiKey { get; set; } = string.Empty;        // Secret push key for POST /api/ingest/telemetry
    public int PollIntervalSeconds { get; set; } = 60;        // For HttpPoll sensors
    public DateTimeOffset? LastUpdatedAt { get; set; }

    public Room Room { get; set; } = null!;
    public ICollection<SensorReading> Readings { get; set; } = new List<SensorReading>();
}

public class SensorReading
{
    public long Id { get; set; }
    public long SensorId { get; set; }
    public decimal Value { get; set; }
    public DateTimeOffset RecordedAt { get; set; } = DateTimeOffset.UtcNow;

    public Sensor Sensor { get; set; } = null!;
}
