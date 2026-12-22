using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SmartHome.Application.DTOs;
using SmartHome.DAL;
using SmartHome.Domain.Entities;
using SmartHome.Domain.Enums;
using SmartHome.Domain.Interfaces;

namespace SmartHome.Application.Services;

/// <summary>
/// Manages real MQTT broker & Tuya / Smart Life Cloud integration settings,
/// Home Assistant-style Recorder retention policies, and transparent PostgreSQL storage diagnostics.
/// </summary>
public class StorageAndHubService
{
    private readonly SmartHomeDbContext _db;
    private readonly IMqttHubManager _mqtt;
    private readonly EventAndNotificationService _events;
    private readonly ITuyaCloudClient? _tuya;
    private readonly IServiceScopeFactory? _scopeFactory;

    public StorageAndHubService(
        SmartHomeDbContext db,
        IMqttHubManager mqtt,
        EventAndNotificationService events,
        ITuyaCloudClient? tuya = null,
        IServiceScopeFactory? scopeFactory = null)
    {
        _db = db;
        _mqtt = mqtt;
        _events = events;
        _tuya = tuya;
        _scopeFactory = scopeFactory;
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

    // --- Real Tuya / Smart Life Cloud OpenAPI integration ---

    private static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var v in values)
            if (!string.IsNullOrWhiteSpace(v)) return v.Trim();
        return null;
    }

    private static (string Region, string? ClientId, string? ClientSecret, string? UserUid, bool FromEnv) ResolveTuyaCredentials(
        HubSettings? s,
        TuyaConnectRequestDto? dto = null)
    {
        var envRegion = Environment.GetEnvironmentVariable("TUYA_REGION");
        var envId = Environment.GetEnvironmentVariable("TUYA_CLIENT_ID");
        var envSecret = Environment.GetEnvironmentVariable("TUYA_CLIENT_SECRET");
        var envUid = Environment.GetEnvironmentVariable("TUYA_USER_UID");

        var region = FirstNonEmpty(dto?.Region, s?.TuyaRegion, envRegion) ?? "eu";
        var clientId = FirstNonEmpty(dto?.ClientId, s?.TuyaClientId, envId);
        var secret = FirstNonEmpty(dto?.ClientSecret, s?.TuyaClientSecret, envSecret);
        var uid = FirstNonEmpty(dto?.UserUid, s?.TuyaUserUid, envUid);

        var fromEnv = !string.IsNullOrWhiteSpace(envId) && !string.IsNullOrWhiteSpace(envSecret);
        return (region, clientId, secret, uid, fromEnv);
    }

    private static bool HasStoredSharing(HubSettings? s) =>
        s != null &&
        !string.IsNullOrWhiteSpace(s.TuyaSharingEndpoint) &&
        !string.IsNullOrWhiteSpace(s.TuyaSharingAccessToken) &&
        !string.IsNullOrWhiteSpace(s.TuyaSharingRefreshToken);

    private Func<TuyaSharingSession, Task> BuildSharingPersistCallback() => async updated =>
    {
        if (_scopeFactory == null) return;
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
            var row = await db.HubSettings.FirstOrDefaultAsync();
            if (row == null) return;
            row.TuyaSharingUserCode = updated.UserCode;
            row.TuyaSharingEndpoint = updated.Endpoint;
            row.TuyaSharingAccessToken = updated.AccessToken;
            row.TuyaSharingRefreshToken = updated.RefreshToken;
            row.TuyaSharingUid = updated.Uid;
            row.TuyaSharingExpireAtUtc = updated.ExpireAtUtc;
            row.UpdatedAt = DateTimeOffset.UtcNow;
            await db.SaveChangesAsync();
        }
        catch { }
    };

    public async Task<TuyaSettingsViewDto> GetTuyaSettingsAsync(CancellationToken ct = default)
    {
        var s = await GetSettingsAsync(ct);
        var (region, clientId, secret, uid, fromEnv) = ResolveTuyaCredentials(s);
        var hasOpenApi = !string.IsNullOrWhiteSpace(clientId) && !string.IsNullOrWhiteSpace(secret);
        var hasSharing = HasStoredSharing(s);
        var authMode = hasSharing ? "qr" : (hasOpenApi ? "openapi" : "none");
        return new TuyaSettingsViewDto(
            Enabled: hasSharing || (hasOpenApi && (s.TuyaEnabled || fromEnv)),
            IsConfigured: hasSharing || hasOpenApi,
            ConfiguredByEnv: fromEnv,
            Region: region,
            ClientId: clientId ?? string.Empty,
            HasClientSecret: !string.IsNullOrWhiteSpace(secret),
            UserUid: uid,
            SharingConnected: hasSharing,
            SharingUserCode: s.TuyaSharingUserCode,
            SharingEndpoint: s.TuyaSharingEndpoint,
            AuthMode: authMode);
    }

    public async Task ConfigureTuyaFromDbAsync(CancellationToken ct = default)
    {
        if (_tuya == null) return;
        var s = await _db.HubSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        if (HasStoredSharing(s))
        {
            _tuya.ConfigureSharing(new TuyaSharingSession(
                s!.TuyaSharingUserCode ?? string.Empty,
                s.TuyaSharingEndpoint!,
                s.TuyaSharingAccessToken!,
                s.TuyaSharingRefreshToken!,
                s.TuyaSharingUid ?? string.Empty,
                s.TuyaSharingExpireAtUtc ?? DateTimeOffset.UtcNow.AddHours(1)),
                BuildSharingPersistCallback());
        }

        var (region, clientId, secret, uid, fromEnv) = ResolveTuyaCredentials(s);
        if (!string.IsNullOrWhiteSpace(clientId) &&
            !string.IsNullOrWhiteSpace(secret) &&
            (fromEnv || s is { TuyaEnabled: true }))
        {
            _tuya.Configure(new TuyaCloudConfig(region, clientId, secret, uid));
        }
    }

    public async Task<TuyaQrStartResult> StartTuyaQrLoginAsync(string userCode, CancellationToken ct = default)
    {
        if (_tuya == null)
            return new TuyaQrStartResult(false, null, null, "Клиент Tuya не зарегистрирован на сервере.");
        return await _tuya.StartQrLoginAsync(userCode, ct);
    }

    public async Task<(bool Ok, bool Confirmed, bool Pending, string Message, List<TuyaCloudDeviceDto> Devices, string? Endpoint)> PollTuyaQrLoginAsync(
        string qrToken,
        string userCode,
        long? actorUserId,
        CancellationToken ct = default)
    {
        if (_tuya == null)
            return (false, false, false, "Клиент Tuya не зарегистрирован на сервере.", new(), null);

        var poll = await _tuya.PollQrLoginAsync(qrToken, userCode, ct);
        if (!poll.Ok || !poll.Confirmed || poll.Session == null)
            return (poll.Ok, false, poll.Pending, poll.Message, new(), null);

        var sess = poll.Session;
        var s = await GetSettingsAsync(ct);
        s.TuyaEnabled = true;
        s.TuyaSharingUserCode = sess.UserCode;
        s.TuyaSharingEndpoint = sess.Endpoint;
        s.TuyaSharingAccessToken = sess.AccessToken;
        s.TuyaSharingRefreshToken = sess.RefreshToken;
        s.TuyaSharingUid = sess.Uid;
        s.TuyaSharingExpireAtUtc = sess.ExpireAtUtc;
        s.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        _tuya.ConfigureSharing(sess, BuildSharingPersistCallback());

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
            "Подключён аккаунт Smart Life по QR-коду",
            $"Шлюз: {sess.Endpoint} (без ключей iot.tuya.com).",
            userId: actorUserId, ct: ct);

        var (discOk, discMsg, devices) = await _tuya.DiscoverDevicesAsync(null, ct);
        return (true, true, false, discOk ? discMsg : $"Вход выполнен! ({discMsg})", devices, sess.Endpoint);
    }

    public async Task<(bool Ok, string Message)> DisconnectTuyaQrAsync(long? actorUserId, CancellationToken ct = default)
    {
        var s = await GetSettingsAsync(ct);
        s.TuyaSharingUserCode = null;
        s.TuyaSharingEndpoint = null;
        s.TuyaSharingAccessToken = null;
        s.TuyaSharingRefreshToken = null;
        s.TuyaSharingUid = null;
        s.TuyaSharingExpireAtUtc = null;
        s.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        _tuya?.ConfigureSharing(null);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Warning,
            "Отвязана QR-сессия Smart Life",
            "Токены Smart Life QR удалены из настроек хаба.",
            userId: actorUserId, ct: ct);

        return (true, "QR-сессия Smart Life отвязана.");
    }

    public async Task<(bool Ok, string Message, List<TuyaCloudDeviceDto> Devices)> SaveAndDiscoverTuyaAsync(
        TuyaConnectRequestDto? dto,
        long? actorUserId,
        CancellationToken ct = default)
    {
        if (_tuya == null)
            return (false, "Клиент Tuya Cloud не зарегистрирован на сервере.", new());

        var s = await GetSettingsAsync(ct);
        var userSupplied = !string.IsNullOrWhiteSpace(dto?.ClientId) || !string.IsNullOrWhiteSpace(dto?.ClientSecret) || !string.IsNullOrWhiteSpace(dto?.UserUid);

        // If no OpenAPI keys supplied and QR Sharing session is connected, discover directly via QR Sharing!
        if (!userSupplied && HasStoredSharing(s))
        {
            if (_tuya.GetSharingSession() == null)
                await ConfigureTuyaFromDbAsync(ct);

            var (qOk, qMsg, qDevices) = await _tuya.DiscoverDevicesAsync(null, ct);
            if (qOk)
            {
                await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
                    "Поиск устройств Smart Life (QR)",
                    $"Найдено устройств: {qDevices.Count}.",
                    userId: actorUserId, ct: ct);
            }
            return (qOk, qMsg, qDevices);
        }

        var (region, clientId, secret, uid, _) = ResolveTuyaCredentials(s, dto);

        if (string.IsNullOrWhiteSpace(clientId) || string.IsNullOrWhiteSpace(secret))
            return (false, "Подключите Smart Life по QR-коду выше (без ключей разработчика) или укажите ключи iot.tuya.com в расширенной настройке.", new());

        var cfg = new TuyaCloudConfig(region, clientId, secret, uid);
        var (ok, message, devices) = await _tuya.DiscoverDevicesAsync(cfg, ct);

        // Persist user-entered credentials to PostgreSQL so they never have to be typed again
        if (userSupplied)
        {
            s.TuyaRegion = region;
            s.TuyaClientId = clientId;
            s.TuyaClientSecret = secret;
            s.TuyaUserUid = uid;
        }
        if (ok)
        {
            s.TuyaEnabled = true;
            _tuya.Configure(cfg);
        }
        if (userSupplied || ok)
        {
            s.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }

        if (ok)
        {
            await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
                "Поиск устройств Tuya / Smart Life",
                $"Регион: {region}. Найдено устройств: {devices.Count}.",
                userId: actorUserId, ct: ct);
        }

        return (ok, message, devices);
    }

    public async Task<(bool Ok, string Message, List<Device> Imported)> ImportTuyaDevicesAsync(
        TuyaImportRequestDto dto,
        long? actorUserId,
        CancellationToken ct = default)
    {
        if (dto.Devices == null || dto.Devices.Count == 0)
            return (false, "Выберите хотя бы одно устройство для добавления.", new());

        var room = await _db.Rooms.FirstOrDefaultAsync(r => r.Id == dto.RoomId, ct);
        if (room == null)
            return (false, "Выбранная комната не найдена. Сначала создайте комнату.", new());

        var imported = new List<Device>();
        var now = DateTimeOffset.UtcNow;

        foreach (var item in dto.Devices)
        {
            if (string.IsNullOrWhiteSpace(item.DeviceId)) continue;
            var devId = item.DeviceId.Trim();
            var cat = Enum.TryParse<DeviceCategory>(item.SuggestedCategory, true, out var parsedCat)
                ? parsedCat
                : DeviceCategory.Outlet;

            var settingsJson = JsonSerializer.Serialize(new
            {
                switchCode = string.IsNullOrWhiteSpace(item.SwitchCode) ? "switch_1" : item.SwitchCode.Trim(),
                tuyaCategory = item.TuyaCategory ?? "",
                productName = item.ProductName ?? ""
            });

            var existing = await _db.Devices.FirstOrDefaultAsync(
                d => d.Protocol == "TuyaCloud" && d.EndpointAddress == devId, ct);

            if (existing != null)
            {
                existing.Name = string.IsNullOrWhiteSpace(item.Name) ? existing.Name : item.Name.Trim();
                existing.RoomId = room.Id;
                existing.Category = cat;
                existing.IsOnline = item.IsOnline;
                existing.Status = !item.IsOnline ? DeviceStatus.Unavailable : (item.IsOn ? DeviceStatus.On : DeviceStatus.Off);
                existing.SupportsDimming = item.SupportsDimming;
                existing.SupportsColor = item.SupportsColor;
                if (item.PowerWatts.HasValue) existing.CurrentPowerWatts = item.PowerWatts.Value;
                existing.SettingsJson = settingsJson;
                existing.LastSeenAt = now;
                imported.Add(existing);
            }
            else
            {
                var device = new Device
                {
                    Name = string.IsNullOrWhiteSpace(item.Name) ? $"Tuya {devId[..Math.Min(6, devId.Length)]}" : item.Name.Trim(),
                    RoomId = room.Id,
                    Category = cat,
                    Protocol = "TuyaCloud",
                    EndpointAddress = devId,
                    SettingsJson = settingsJson,
                    IsOnline = item.IsOnline,
                    Status = !item.IsOnline ? DeviceStatus.Unavailable : (item.IsOn ? DeviceStatus.On : DeviceStatus.Off),
                    SupportsDimming = item.SupportsDimming,
                    SupportsColor = item.SupportsColor,
                    CurrentPowerWatts = item.PowerWatts ?? 0m,
                    RatedPowerWatts = item.PowerWatts ?? 0m,
                    LastSeenAt = now,
                    CreatedAt = now
                };
                _db.Devices.Add(device);
                imported.Add(device);
            }
        }

        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
            $"Добавлены устройства Tuya / Smart Life ({imported.Count})",
            $"Комната «{room.Name}»: {string.Join(", ", imported.Select(d => d.Name))}.",
            userId: actorUserId, ct: ct);

        return (true, $"Добавлено устройств: {imported.Count}. Теперь ими можно управлять прямо с сайта!", imported);
    }

    public async Task<int> GetTimeZoneOffsetMinutesAsync(CancellationToken ct = default)
    {
        var s = await _db.HubSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        return s?.TimeZoneOffsetMinutes ?? 120;
    }

    public async Task<int> SetTimeZoneOffsetMinutesAsync(int offsetMinutes, CancellationToken ct = default)
    {
        var clamped = Math.Clamp(offsetMinutes, -720, 840);
        var s = await GetSettingsAsync(ct);
        if (s.TimeZoneOffsetMinutes != clamped)
        {
            s.TimeZoneOffsetMinutes = clamped;
            s.UpdatedAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(ct);
        }
        return clamped;
    }

    public async Task<(decimal Tariff, string Currency)> SetElectricityTariffAsync(decimal tariff, string? currencyLabel, CancellationToken ct = default)
    {
        var clamped = Math.Clamp(Math.Round(tariff, 2), 0.01m, 1000m);
        var cur = string.IsNullOrWhiteSpace(currencyLabel) ? "руб. ПМР" : currencyLabel.Trim();
        if (cur.Length > 24) cur = cur[..24];
        var s = await GetSettingsAsync(ct);
        s.ElectricityTariff = clamped;
        s.CurrencyLabel = cur;
        s.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);
        return (clamped, cur);
    }
}
