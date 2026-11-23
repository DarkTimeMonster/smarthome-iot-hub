using Microsoft.EntityFrameworkCore;
using SmartHome.Application.DTOs;
using SmartHome.DAL;
using SmartHome.Domain.Entities;
using SmartHome.Domain.Enums;
using SmartHome.Domain.Interfaces;

namespace SmartHome.Application.Services;

/// <summary>
/// Manages real MQTT broker integration settings, Home Assistant-style Recorder retention policies,
/// and transparent PostgreSQL storage diagnostics (table sizes & pruning).
/// </summary>
public class StorageAndHubService
{
    private readonly SmartHomeDbContext _db;
    private readonly IMqttHubManager _mqtt;
    private readonly EventAndNotificationService _events;

    public StorageAndHubService(
        SmartHomeDbContext db,
        IMqttHubManager mqtt,
        EventAndNotificationService events)
    {
        _db = db;
        _mqtt = mqtt;
        _events = events;
    }

    public async Task<HubSettings> GetSettingsAsync(CancellationToken ct = default)
    {
        var s = await _db.HubSettings.FirstOrDefaultAsync(ct);
        if (s == null)
        {
            s = new HubSettings { Id = 1, UpdatedAt = DateTimeOffset.UtcNow };
            _db.HubSettings.Add(s);
            await _db.SaveChangesAsync(ct);
        }
        return s;
    }

    public async Task<(HubSettings Settings, MqttStatusDto MqttStatus)> SaveSettingsAsync(
        HubSettingsUpdateDto dto,
        long? actorUserId,
        CancellationToken ct = default)
    {
        var s = await GetSettingsAsync(ct);
        s.MqttEnabled = dto.MqttEnabled;
        s.MqttHost = string.IsNullOrWhiteSpace(dto.MqttHost) ? "localhost" : dto.MqttHost.Trim();
        s.MqttPort = Math.Clamp(dto.MqttPort, 1, 65535);
        s.MqttUsername = string.IsNullOrWhiteSpace(dto.MqttUsername) ? null : dto.MqttUsername.Trim();
        if (!string.IsNullOrEmpty(dto.MqttPassword))
            s.MqttPassword = dto.MqttPassword;
        s.MqttUseTls = dto.MqttUseTls;
        s.ReadingsRetentionDays = Math.Clamp(dto.ReadingsRetentionDays, 1, 365);
        s.EventsRetentionDays = Math.Clamp(dto.EventsRetentionDays, 1, 365);
        s.EnergyRetentionDays = Math.Clamp(dto.EnergyRetentionDays, 1, 365);
        s.UpdatedAt = DateTimeOffset.UtcNow;

        await _db.SaveChangesAsync(ct);

        var topics = await _db.Sensors
            .AsNoTracking()
            .Where(x => x.SourceProtocol == "MQTT" && x.SourceAddress != "")
            .Select(x => x.SourceAddress)
            .Distinct()
            .ToListAsync(ct);

        await _mqtt.ConfigureAndConnectAsync(s, topics, ct);
        var status = _mqtt.GetStatus();

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
            "Обновлены настройки хаба и хранения",
            $"MQTT: {(s.MqttEnabled ? $"{s.MqttHost}:{s.MqttPort} ({(status.Connected ? "подключен" : "ошибка")})" : "отключен")}. Хранение БД: показания {s.ReadingsRetentionDays} дн., энергия {s.EnergyRetentionDays} дн., события {s.EventsRetentionDays} дн.",
            userId: actorUserId, ct: ct);

        return (s, status);
    }

    public async Task<PurgeResultDto> PurgeExpiredDataAsync(long? actorUserId = null, CancellationToken ct = default)
    {
        var s = await GetSettingsAsync(ct);
        var now = DateTimeOffset.UtcNow;
        var readingsCutoff = now.AddDays(-s.ReadingsRetentionDays);
        var energyCutoff = now.AddDays(-s.EnergyRetentionDays);
        var eventsCutoff = now.AddDays(-s.EventsRetentionDays);

        var oldReadings = await _db.SensorReadings.Where(r => r.RecordedAt < readingsCutoff).ToListAsync(ct);
        var oldEnergy = await _db.EnergyMetrics.Where(m => m.RecordedAt < energyCutoff).ToListAsync(ct);
        var oldEvents = await _db.SystemEvents.Where(e => e.CreatedAt < eventsCutoff).ToListAsync(ct);

        _db.SensorReadings.RemoveRange(oldReadings);
        _db.EnergyMetrics.RemoveRange(oldEnergy);
        _db.SystemEvents.RemoveRange(oldEvents);
        await _db.SaveChangesAsync(ct);

        var result = new PurgeResultDto(oldReadings.Count, oldEnergy.Count, oldEvents.Count);
        if (actorUserId.HasValue)
        {
            await _events.LogEventAsync(EventType.SystemBackup, EventSeverity.Info,
                "Очистка устаревших записей БД (Recorder Purge)",
                $"Удалено: показаний датчиков — {result.DeletedReadings}, энергометрик — {result.DeletedEnergyMetrics}, событий — {result.DeletedEvents}.",
                userId: actorUserId, ct: ct);
        }
        return result;
    }

    public async Task<List<TableStorageStatDto>> GetStorageStatsAsync(CancellationToken ct = default)
    {
        var isPostgres = _db.Database.ProviderName?.Contains("Npgsql", StringComparison.OrdinalIgnoreCase) == true;
        var counts = new (string Table, string Purpose, long Count)[]
        {
            ("users", "Учетные записи и роли RBAC", await _db.Users.LongCountAsync(ct)),
            ("rooms", "Помещения / зоны дома", await _db.Rooms.LongCountAsync(ct)),
            ("devices", "Реальные подключенные устройства", await _db.Devices.LongCountAsync(ct)),
            ("sensors", "Реальные датчики (HTTP/MQTT/Webhook)", await _db.Sensors.LongCountAsync(ct)),
            ("sensor_readings", "История телеметрии (с дедупликацией и TTL)", await _db.SensorReadings.LongCountAsync(ct)),
            ("energy_metrics", "Реальные замеры мощности (с TTL)", await _db.EnergyMetrics.LongCountAsync(ct)),
            ("automation_scenarios", "Графы Node-RED автоматизации", await _db.AutomationScenarios.LongCountAsync(ct)),
            ("system_events", "Журнал событий и тревог (единая таблица)", await _db.SystemEvents.LongCountAsync(ct)),
            ("light_groups", "Группы освещения", await _db.LightGroups.LongCountAsync(ct)),
            ("user_device_permissions", "Индивидуальные права на устройства", await _db.UserDevicePermissions.LongCountAsync(ct))
        };

        var sizes = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
        if (isPostgres)
        {
            try
            {
                var conn = _db.Database.GetDbConnection();
                if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync(ct);
                await using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT relname, pg_total_relation_size(relid) FROM pg_catalog.pg_statio_user_tables;";
                await using var reader = await cmd.ExecuteReaderAsync(ct);
                while (await reader.ReadAsync(ct))
                {
                    sizes[reader.GetString(0)] = reader.GetInt64(1);
                }
            }
            catch { }
        }

        return counts.Select(c => new TableStorageStatDto(
            c.Table,
            c.Purpose,
            c.Count,
            sizes.TryGetValue(c.Table, out var sz) ? sz : c.Count * 128)).ToList();
    }
}
