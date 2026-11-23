using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using SmartHome.Application.DTOs;
using SmartHome.DAL;
using SmartHome.Domain.Entities;
using SmartHome.Domain.Enums;
using SmartHome.Domain.Interfaces;

namespace SmartHome.Application.Services;

public class SensorService
{
    private readonly SmartHomeDbContext _db;
    private readonly EventAndNotificationService _events;
    private readonly VisualFlowEngineService _flowEngine;
    private readonly DeviceService _devices;
    private readonly IDeviceGateway _gateway;
    private readonly IMqttHubManager _mqtt;
    private readonly IRealtimeNotifier _realtime;

    public SensorService(
        SmartHomeDbContext db,
        EventAndNotificationService events,
        VisualFlowEngineService flowEngine,
        DeviceService devices,
        IDeviceGateway gateway,
        IMqttHubManager mqtt,
        IRealtimeNotifier realtime)
    {
        _db = db;
        _events = events;
        _flowEngine = flowEngine;
        _devices = devices;
        _gateway = gateway;
        _mqtt = mqtt;
        _realtime = realtime;
    }

    public async Task<List<Sensor>> GetSensorsAsync(long? roomId = null, SensorType? type = null, CancellationToken ct = default)
    {
        var q = _db.Sensors.Include(s => s.Room).AsNoTracking().AsQueryable();
        if (roomId.HasValue) q = q.Where(s => s.RoomId == roomId.Value);
        if (type.HasValue) q = q.Where(s => s.Type == type.Value);
        return await q.OrderBy(s => s.RoomId).ThenBy(s => s.Type).ToListAsync(ct);
    }

    public async Task<Sensor?> GetByIdAsync(long id, CancellationToken ct = default) =>
        await _db.Sensors.Include(s => s.Room).FirstOrDefaultAsync(s => s.Id == id, ct);

    public async Task<List<SensorReading>> GetReadingsHistoryAsync(long sensorId, int hours = 24, CancellationToken ct = default)
    {
        var since = DateTimeOffset.UtcNow.AddHours(-Math.Clamp(hours, 1, 168));
        return await _db.SensorReadings
            .AsNoTracking()
            .Where(r => r.SensorId == sensorId && r.RecordedAt >= since)
            .OrderBy(r => r.RecordedAt)
            .Take(250)
            .ToListAsync(ct);
    }

    public async Task<Sensor> CreateSensorAsync(SensorCreateUpdateDto dto, long? actorUserId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(dto.Name))
            throw new ArgumentException("Укажите название датчика.");
        if (dto.RoomId <= 0 || !await _db.Rooms.AnyAsync(r => r.Id == dto.RoomId, ct))
            throw new ArgumentException("Сначала создайте комнату и выберите её для датчика.");

        var proto = string.IsNullOrWhiteSpace(dto.SourceProtocol) ? "Webhook" : dto.SourceProtocol.Trim();
        if ((proto.Equals("MQTT", StringComparison.OrdinalIgnoreCase) || proto.Equals("HttpPoll", StringComparison.OrdinalIgnoreCase))
            && string.IsNullOrWhiteSpace(dto.SourceAddress))
        {
            throw new ArgumentException(proto == "MQTT"
                ? "Укажите MQTT-топик датчика (например, zigbee2mqtt/temp_living)."
                : "Укажите HTTP/HTTPS URL источника JSON-данных.");
        }

        var s = new Sensor
        {
            Name = dto.Name.Trim(),
            RoomId = dto.RoomId,
            Type = dto.Type,
            Unit = string.IsNullOrWhiteSpace(dto.Unit) ? DefaultUnit(dto.Type) : dto.Unit.Trim(),
            MinThreshold = dto.MinThreshold,
            MaxThreshold = dto.MaxThreshold,
            IsSecuritySensor = dto.IsSecuritySensor || dto.Type is SensorType.Motion or SensorType.DoorContact or SensorType.WindowContact,
            SourceProtocol = proto,
            SourceAddress = dto.SourceAddress?.Trim() ?? string.Empty,
            JsonPath = string.IsNullOrWhiteSpace(dto.JsonPath) ? null : dto.JsonPath.Trim(),
            ApiKey = GenerateApiKey(),
            PollIntervalSeconds = Math.Clamp(dto.PollIntervalSeconds, 10, 3600),
            IsOnline = false,
            LastUpdatedAt = null
        };
        _db.Sensors.Add(s);
        await _db.SaveChangesAsync(ct);
        await _db.Entry(s).Reference(x => x.Room).LoadAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
            $"Подключен реальный датчик «{s.Name}»",
            $"Источник: {s.SourceProtocol} ({(string.IsNullOrWhiteSpace(s.SourceAddress) ? "HTTP Push API Key" : s.SourceAddress)}).",
            userId: actorUserId, sensorId: s.Id, ct: ct);

        if (s.SourceProtocol.Equals("MQTT", StringComparison.OrdinalIgnoreCase))
            await SyncMqttTopicsAsync(ct);

        if (s.SourceProtocol.Equals("HttpPoll", StringComparison.OrdinalIgnoreCase))
            await PollHttpSensorNowAsync(s.Id, ct);

        return s;
    }

    public async Task<Sensor?> UpdateSensorAsync(long id, SensorCreateUpdateDto dto, long? actorUserId, CancellationToken ct = default)
    {
        var s = await _db.Sensors.Include(x => x.Room).FirstOrDefaultAsync(x => x.Id == id, ct);
        if (s == null) return null;

        s.Name = dto.Name.Trim();
        s.RoomId = dto.RoomId;
        s.Type = dto.Type;
        s.Unit = string.IsNullOrWhiteSpace(dto.Unit) ? DefaultUnit(dto.Type) : dto.Unit.Trim();
        s.MinThreshold = dto.MinThreshold;
        s.MaxThreshold = dto.MaxThreshold;
        s.IsSecuritySensor = dto.IsSecuritySensor;
        s.SourceProtocol = string.IsNullOrWhiteSpace(dto.SourceProtocol) ? s.SourceProtocol : dto.SourceProtocol.Trim();
        s.SourceAddress = dto.SourceAddress?.Trim() ?? string.Empty;
        s.JsonPath = string.IsNullOrWhiteSpace(dto.JsonPath) ? null : dto.JsonPath.Trim();
        s.PollIntervalSeconds = Math.Clamp(dto.PollIntervalSeconds, 10, 3600);
        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
            $"Обновлены настройки датчика «{s.Name}»",
            $"Источник: {s.SourceProtocol}, пределы: {s.MinThreshold?.ToString() ?? "—"}..{s.MaxThreshold?.ToString() ?? "—"} {s.Unit}.",
            userId: actorUserId, sensorId: s.Id, ct: ct);

        await SyncMqttTopicsAsync(ct);
        return s;
    }

    public async Task<bool> DeleteSensorAsync(long id, long? actorUserId, CancellationToken ct = default)
    {
        var s = await _db.Sensors.FindAsync([id], ct);
        if (s == null) return false;
        var name = s.Name;
        _db.Sensors.Remove(s);
        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Warning,
            $"Удален датчик «{name}»", $"Датчик #{id} удален из каталога.", userId: actorUserId, ct: ct);

        await SyncMqttTopicsAsync(ct);
        return true;
    }

    public async Task<(bool Ok, string Message, Sensor? Sensor)> PollHttpSensorNowAsync(long sensorId, CancellationToken ct = default)
    {
        var sensor = await _db.Sensors.Include(s => s.Room).FirstOrDefaultAsync(s => s.Id == sensorId, ct);
        if (sensor == null) return (false, "Датчик не найден.", null);
        if (!sensor.SourceProtocol.Equals("HttpPoll", StringComparison.OrdinalIgnoreCase))
            return (false, "Опрос по HTTP доступен только для датчиков с источником HttpPoll.", sensor);

        var (ok, val, msg) = await _gateway.PollHttpSensorAsync(sensor.SourceAddress, sensor.JsonPath, null, ct);
        if (!ok || !val.HasValue)
        {
            sensor.IsOnline = false;
            await _db.SaveChangesAsync(ct);
            return (false, msg, sensor);
        }

        await RecordReadingAsync(sensor.Id, val.Value, triggerScenarios: true, ct);
        var refreshed = await GetByIdAsync(sensor.Id, ct);
        return (true, $"Получено значение: {val.Value} {sensor.Unit}", refreshed);
    }

    public async Task<(Sensor? Sensor, bool ThresholdExceeded, List<FlowExecutionResultDto> TriggeredFlows)> RecordReadingByApiKeyAsync(
        string apiKey, decimal value, bool triggerScenarios = true, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey)) return (null, false, new());
        var sensor = await _db.Sensors.AsNoTracking().FirstOrDefaultAsync(s => s.ApiKey == apiKey.Trim(), ct);
        if (sensor == null) return (null, false, new());
        return await RecordReadingAsync(sensor.Id, value, triggerScenarios, ct);
    }

    /// <summary>
    /// Records real incoming telemetry with Recorder deduplication:
    /// avoids writing identical unchanged values to PostgreSQL within 5 minutes.
    /// </summary>
    public async Task<(Sensor? Sensor, bool ThresholdExceeded, List<FlowExecutionResultDto> TriggeredFlows)> RecordReadingAsync(
        long sensorId,
        decimal value,
        bool triggerScenarios = true,
        CancellationToken ct = default)
    {
        var sensor = await _db.Sensors.Include(s => s.Room).FirstOrDefaultAsync(s => s.Id == sensorId, ct);
        if (sensor == null) return (null, false, new());

        var now = DateTimeOffset.UtcNow;
        var prevVal = sensor.CurrentValue;
        var prevTs = sensor.LastUpdatedAt;

        sensor.CurrentValue = value;
        sensor.IsOnline = true;
        sensor.LastUpdatedAt = now;

        bool outOfBounds =
            (sensor.MinThreshold.HasValue && value < sensor.MinThreshold.Value) ||
            (sensor.MaxThreshold.HasValue && value > sensor.MaxThreshold.Value);

        sensor.IsTriggered = outOfBounds || (sensor.IsSecuritySensor && value >= 1m);

        // Home Assistant Recorder-style deduplication to prevent DB bloat
        bool shouldPersistReading = prevTs == null || prevVal != value || (now - prevTs.Value) >= TimeSpan.FromMinutes(5);
        if (shouldPersistReading)
        {
            _db.SensorReadings.Add(new SensorReading
            {
                SensorId = sensor.Id,
                Value = value,
                RecordedAt = now
            });
        }
        await _db.SaveChangesAsync(ct);

        // Security alarm check
        if (sensor.IsSecuritySensor && value >= 1m)
        {
            var sec = await _devices.GetSecurityStateAsync(ct);
            var sev = sec.IsArmed ? EventSeverity.Critical : EventSeverity.Info;
            var title = sec.IsArmed
                ? $"ТРЕВОГА БЕЗОПАСНОСТИ: {sensor.Name}"
                : $"Срабатывание датчика: {sensor.Name}";
            var msg = sec.IsArmed
                ? $"Обнаружена активность в режиме «{sec.Mode}» (помещение: {sensor.Room.Name})."
                : $"Зафиксировано срабатывание датчика в помещении «{sensor.Room.Name}».";

            await _events.LogEventAsync(EventType.SecurityAlert, sev, title, msg,
                sensorId: sensor.Id, createNotifications: sec.IsArmed, ct: ct);

            if (sec.IsArmed)
            {
                var siren = await _db.Devices.FirstOrDefaultAsync(d => d.Category == DeviceCategory.Security && d.IsOnline, ct);
                if (siren != null && siren.Status != DeviceStatus.On)
                {
                    await _devices.ExecuteCommandAsync(siren.Id, new DeviceCommandDto("turn_on"), ct: ct);
                }
            }
        }
        else if (outOfBounds)
        {
            await _events.LogEventAsync(EventType.SensorThresholdExceeded, EventSeverity.Warning,
                $"Отклонение параметра: {sensor.Name}",
                $"Значение {value} {sensor.Unit} вышло за пределы [{sensor.MinThreshold?.ToString() ?? "—"} .. {sensor.MaxThreshold?.ToString() ?? "—"}].",
                sensorId: sensor.Id, createNotifications: true, ct: ct);
        }

        // Auto-climate response when temperature deviates
        if (sensor.Type == SensorType.Temperature)
        {
            var autoClimateDevices = await _db.Devices
                .Where(d => d.RoomId == sensor.RoomId && d.Category == DeviceCategory.Climate && d.AutoClimateEnabled && d.IsOnline && d.TargetTemperature.HasValue)
                .ToListAsync(ct);

            foreach (var ac in autoClimateDevices)
            {
                var diff = value - ac.TargetTemperature!.Value;
                if (diff > 1.5m && ac.ClimateMode != ClimateMode.Cool)
                {
                    await _devices.ExecuteCommandAsync(ac.Id, new DeviceCommandDto("set_climate", TargetTemperature: ac.TargetTemperature, ClimateMode: ClimateMode.Cool), ct: ct);
                }
                else if (diff < -1.5m && ac.ClimateMode != ClimateMode.Heat)
                {
                    await _devices.ExecuteCommandAsync(ac.Id, new DeviceCommandDto("set_climate", TargetTemperature: ac.TargetTemperature, ClimateMode: ClimateMode.Heat), ct: ct);
                }
            }
        }

        await _realtime.NotifySensorUpdatedAsync(new
        {
            sensor.Id,
            sensor.Name,
            sensor.RoomId,
            RoomName = sensor.Room.Name,
            Type = sensor.Type.ToString(),
            sensor.Unit,
            sensor.CurrentValue,
            sensor.MinThreshold,
            sensor.MaxThreshold,
            sensor.IsOnline,
            sensor.IsTriggered,
            sensor.IsSecuritySensor,
            sensor.SourceProtocol,
            sensor.LastUpdatedAt
        }, ct);

        var flows = triggerScenarios
            ? await _flowEngine.TriggerBySensorAsync(sensor.Id, value, ct)
            : new List<FlowExecutionResultDto>();

        return (sensor, outOfBounds, flows);
    }

    public async Task SyncMqttTopicsAsync(CancellationToken ct = default)
    {
        var topics = await _db.Sensors
            .AsNoTracking()
            .Where(s => s.SourceProtocol == "MQTT" && s.SourceAddress != "")
            .Select(s => s.SourceAddress)
            .Distinct()
            .ToListAsync(ct);
        await _mqtt.ResubscribeTopicsAsync(topics, ct);
    }

    private static string GenerateApiKey() =>
        Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();

    private static string DefaultUnit(SensorType type) => type switch
    {
        SensorType.Temperature => "°C",
        SensorType.Humidity => "%",
        SensorType.Luminance => "лк",
        SensorType.PowerMeter => "Вт",
        _ => "сост."
    };
}
