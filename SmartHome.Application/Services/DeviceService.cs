using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartHome.Application.DTOs;
using SmartHome.DAL;
using SmartHome.Domain.Entities;
using SmartHome.Domain.Enums;
using SmartHome.Domain.Interfaces;

namespace SmartHome.Application.Services;

public class DeviceService
{
    private static readonly SemaphoreSlim TuyaSyncLock = new(1, 1);
    private static DateTimeOffset _lastTuyaSyncUtc = DateTimeOffset.MinValue;
    private static DateTimeOffset _lastTuyaEnergyStatsUtc = DateTimeOffset.MinValue;

    private readonly SmartHomeDbContext _db;
    private readonly IDeviceGateway _gateway;
    private readonly EventAndNotificationService _events;
    private readonly IRealtimeNotifier _realtime;
    private readonly ITuyaCloudClient? _tuya;

    public DeviceService(
        SmartHomeDbContext db,
        IDeviceGateway gateway,
        EventAndNotificationService events,
        IRealtimeNotifier realtime,
        ITuyaCloudClient? tuya = null)
    {
        _db = db;
        _gateway = gateway;
        _events = events;
        _realtime = realtime;
        _tuya = tuya;
    }

    // --- Rooms / Areas CRUD ---
    public async Task<List<Room>> GetRoomsAsync(CancellationToken ct = default) =>
        await _db.Rooms.AsNoTracking().OrderBy(r => r.Floor).ThenBy(r => r.Name).ToListAsync(ct);

    public async Task<Room> CreateRoomAsync(RoomCreateDto dto, long? actorUserId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(dto.Name))
            throw new ArgumentException("Укажите название помещения.");

        var room = new Room
        {
            Name = dto.Name.Trim(),
            Floor = dto.Floor,
            Description = dto.Description?.Trim() ?? string.Empty,
            Icon = string.IsNullOrWhiteSpace(dto.Icon) ? "home" : dto.Icon.Trim()
        };
        _db.Rooms.Add(room);
        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
            $"Добавлено помещение «{room.Name}»", $"Этаж: {room.Floor}.", userId: actorUserId, ct: ct);
        return room;
    }

    public async Task<(bool Ok, string? Error)> DeleteRoomAsync(long id, long? actorUserId, CancellationToken ct = default)
    {
        var room = await _db.Rooms.FindAsync([id], ct);
        if (room == null) return (false, "Помещение не найдено.");
        var hasDevices = await _db.Devices.AnyAsync(d => d.RoomId == id, ct);
        var hasSensors = await _db.Sensors.AnyAsync(s => s.RoomId == id, ct);
        if (hasDevices || hasSensors)
            return (false, "Нельзя удалить помещение, пока к нему привязаны устройства или датчики.");

        _db.Rooms.Remove(room);
        await _db.SaveChangesAsync(ct);
        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Warning,
            $"Удалено помещение «{room.Name}»", $"Помещение #{id} удалено.", userId: actorUserId, ct: ct);
        return (true, null);
    }

    // --- Real Devices CRUD ---
    public async Task<List<Device>> GetDevicesAsync(long? roomId = null, DeviceCategory? category = null, string? search = null, CancellationToken ct = default)
    {
        var q = _db.Devices.Include(d => d.Room).AsNoTracking().AsQueryable();
        if (roomId.HasValue) q = q.Where(d => d.RoomId == roomId.Value);
        if (category.HasValue) q = q.Where(d => d.Category == category.Value);
        if (!string.IsNullOrWhiteSpace(search))
        {
            var s = search.Trim().ToLower();
            q = q.Where(d => d.Name.ToLower().Contains(s) || d.Room.Name.ToLower().Contains(s) || d.EndpointAddress.ToLower().Contains(s));
        }
        return await q.OrderBy(d => d.RoomId).ThenBy(d => d.Category).ThenBy(d => d.Name).ToListAsync(ct);
    }

    public async Task<Device?> GetByIdAsync(long id, CancellationToken ct = default) =>
        await _db.Devices.Include(d => d.Room).FirstOrDefaultAsync(d => d.Id == id, ct);

    public async Task<Device> CreateDeviceAsync(DeviceCreateUpdateDto dto, long? actorUserId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(dto.Name))
            throw new ArgumentException("Название устройства обязательно.");
        if (string.IsNullOrWhiteSpace(dto.EndpointAddress))
            throw new ArgumentException("Укажите реальный сетевой адрес (IP, URL, MQTT-топик или MAC-адрес).");
        if (dto.RoomId <= 0 || !await _db.Rooms.AnyAsync(r => r.Id == dto.RoomId, ct))
            throw new ArgumentException("Сначала создайте комнату и выберите её для устройства.");

        var proto = string.IsNullOrWhiteSpace(dto.Protocol) ? "HttpWebhook" : dto.Protocol.Trim();
        var settingsJson = string.IsNullOrWhiteSpace(dto.SettingsJson) ? "{}" : dto.SettingsJson.Trim();

        // Real connectivity check on registration
        var probe = await _gateway.TestConnectionAsync(new DeviceConnectionProbe(proto, dto.EndpointAddress.Trim(), settingsJson), ct);

        var device = new Device
        {
            Name = dto.Name.Trim(),
            RoomId = dto.RoomId,
            Category = dto.Category,
            Status = probe.Success ? DeviceStatus.Off : DeviceStatus.Unavailable,
            IsOnline = probe.Success,
            SupportsDimming = dto.SupportsDimming || dto.Category == DeviceCategory.Lighting,
            SupportsColor = dto.SupportsColor,
            Brightness = dto.Category == DeviceCategory.Lighting ? 80 : null,
            ColorTemperature = dto.Category == DeviceCategory.Lighting ? 4000 : null,
            ColorHex = dto.SupportsColor ? "#FFF3D6" : null,
            TargetTemperature = dto.Category == DeviceCategory.Climate ? 22.0m : null,
            ClimateMode = dto.Category == DeviceCategory.Climate ? ClimateMode.Off : null,
            IsLocked = dto.Category == DeviceCategory.Lock ? true : null,
            RatedPowerWatts = dto.RatedPowerWatts >= 0 ? dto.RatedPowerWatts : 0m,
            CurrentPowerWatts = 0m,
            Protocol = proto,
            EndpointAddress = dto.EndpointAddress.Trim(),
            SettingsJson = settingsJson,
            CreatedAt = DateTimeOffset.UtcNow,
            LastSeenAt = DateTimeOffset.UtcNow
        };

        _db.Devices.Add(device);
        await _db.SaveChangesAsync(ct);

        await _db.Entry(device).Reference(d => d.Room).LoadAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, probe.Success ? EventSeverity.Info : EventSeverity.Warning,
            $"Подключено реальное устройство «{device.Name}»",
            $"Протокол: {device.Protocol}, адрес: {device.EndpointAddress}. Проверка связи: {probe.Message}",
            userId: actorUserId, deviceId: device.Id, ct: ct);

        await BroadcastDeviceAsync(device, ct);
        return device;
    }

    public async Task<Device?> UpdateDeviceAsync(long id, DeviceCreateUpdateDto dto, long? actorUserId, CancellationToken ct = default)
    {
        var device = await _db.Devices.Include(d => d.Room).FirstOrDefaultAsync(d => d.Id == id, ct);
        if (device == null) return null;

        if (string.IsNullOrWhiteSpace(dto.Name))
            throw new ArgumentException("Название устройства обязательно.");
        if (string.IsNullOrWhiteSpace(dto.EndpointAddress))
            throw new ArgumentException("Укажите сетевой адрес устройства.");

        device.Name = dto.Name.Trim();
        device.RoomId = dto.RoomId;
        device.Category = dto.Category;
        device.SupportsDimming = dto.SupportsDimming;
        device.SupportsColor = dto.SupportsColor;
        device.RatedPowerWatts = dto.RatedPowerWatts >= 0 ? dto.RatedPowerWatts : device.RatedPowerWatts;
        device.Protocol = string.IsNullOrWhiteSpace(dto.Protocol) ? device.Protocol : dto.Protocol.Trim();
        device.EndpointAddress = dto.EndpointAddress.Trim();
        if (!string.IsNullOrWhiteSpace(dto.SettingsJson))
            device.SettingsJson = dto.SettingsJson.Trim();

        await _db.SaveChangesAsync(ct);
        await _db.Entry(device).Reference(d => d.Room).LoadAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
            $"Обновлены настройки «{device.Name}»",
            $"Протокол: {device.Protocol}, адрес: {device.EndpointAddress}.",
            userId: actorUserId, deviceId: device.Id, ct: ct);

        await BroadcastDeviceAsync(device, ct);
        return device;
    }

    public async Task<bool> DeleteDeviceAsync(long id, long? actorUserId, CancellationToken ct = default)
    {
        var device = await _db.Devices.FindAsync([id], ct);
        if (device == null) return false;
        var name = device.Name;
        _db.Devices.Remove(device);
        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Warning,
            $"Удалено устройство «{name}»",
            $"Устройство #{id} отключено и удалено из каталога.",
            userId: actorUserId, ct: ct);
        return true;
    }

    public async Task<(bool Ok, string Message, Device? Device, string? RawResponse)> PingDeviceAsync(long id, CancellationToken ct = default)
    {
        var device = await _db.Devices.Include(d => d.Room).FirstOrDefaultAsync(d => d.Id == id, ct);
        if (device == null) return (false, "Устройство не найдено.", null, null);

        var probe = await _gateway.TestConnectionAsync(
            new DeviceConnectionProbe(device.Protocol, device.EndpointAddress, device.SettingsJson), ct);

        var wasOnline = device.IsOnline;
        var prevStatus = device.Status;
        device.IsOnline = probe.Success;
        if (probe.Success)
        {
            device.LastSeenAt = DateTimeOffset.UtcNow;
            if (probe.ActualIsOn.HasValue)
                device.Status = probe.ActualIsOn.Value ? DeviceStatus.On : DeviceStatus.Off;
            else if (device.Status == DeviceStatus.Unavailable)
                device.Status = DeviceStatus.Off;

            if (device.Status != DeviceStatus.On)
                device.CurrentPowerWatts = 0m;
            else if (probe.MeasuredPowerWatts.HasValue)
                device.CurrentPowerWatts = probe.MeasuredPowerWatts.Value;

            if (probe.MeasuredVoltageV.HasValue || probe.MeasuredCurrentMa.HasValue)
            {
                device.SettingsJson = MergeLiveTelemetryIntoSettings(
                    device.SettingsJson,
                    probe.MeasuredVoltageV,
                    device.Status == DeviceStatus.On ? probe.MeasuredCurrentMa : 0m,
                    null, null);
            }
        }
        else
        {
            device.Status = DeviceStatus.Unavailable;
            device.CurrentPowerWatts = 0m;
        }

        await _db.SaveChangesAsync(ct);

        if (wasOnline && !probe.Success)
        {
            await _events.LogEventAsync(EventType.DeviceUnavailable, EventSeverity.Critical,
                $"Потеряна связь с «{device.Name}»", probe.Message,
                deviceId: device.Id, createNotifications: true, ct: ct);
        }
        else if (probe.Success && probe.ActualIsOn.HasValue && prevStatus != device.Status)
        {
            var stRu = device.Status == DeviceStatus.On ? "включено" : "выключено";
            await _events.LogEventAsync(EventType.DeviceStateChanged, EventSeverity.Info,
                $"Синхронизация «{device.Name}»: {stRu}",
                $"Обнаружено изменение состояния на устройстве (например, физической кнопкой). Мощность: {device.CurrentPowerWatts:0.0} Вт.",
                deviceId: device.Id, ct: ct);
        }

        await BroadcastDeviceAsync(device, ct);
        return (probe.Success, probe.Message, device, probe.RawResponse);
    }

    /// <summary>
    /// Refreshes real ON/OFF state, online flag, voltage, current, and live power draw (W / kWh) for all Tuya / Smart Life
    /// devices directly from Tuya's real-time Device Shadow (NOT stale cached user lists).
    /// Concurrent page-load callers WAIT on the lock so every parallel endpoint sees the fresh DB state!
    /// </summary>
    public async Task<int> SyncTuyaDevicesLiveAsync(bool force = false, CancellationToken ct = default)
    {
        if (_tuya == null || !_tuya.IsReady) return 0;
        var cfg = _tuya.GetCurrentConfig();

        if (!force && (DateTimeOffset.UtcNow - _lastTuyaSyncUtc).TotalSeconds < 2)
            return 0;

        // Wait (instead of skipping!) so concurrent /dashboard + /devices + /energy page requests all read updated rows
        await TuyaSyncLock.WaitAsync(ct);
        try
        {
            if (!force && (DateTimeOffset.UtcNow - _lastTuyaSyncUtc).TotalSeconds < 2)
                return 0;

            var tuyaDevices = await _db.Devices
                .Include(d => d.Room)
                .Where(d => d.Protocol == "TuyaCloud" && d.EndpointAddress != "")
                .ToListAsync(ct);

            if (tuyaDevices.Count == 0)
            {
                _lastTuyaSyncUtc = DateTimeOffset.UtcNow;
                return 0;
            }

            var hubSettings = await _db.HubSettings.AsNoTracking().FirstOrDefaultAsync(ct);
            var tzOffset = hubSettings?.TimeZoneOffsetMinutes ?? 120;
            var now = DateTimeOffset.UtcNow;
            var shouldFetchEnergyStats = force || (now - _lastTuyaEnergyStatsUtc).TotalSeconds >= 60;
            int updatedCount = 0;

            foreach (var dev in tuyaDevices)
            {
                var st = await _tuya.GetDeviceStatusAsync(dev.EndpointAddress, null, ct);

                var prevOnline = dev.IsOnline;
                var prevStatus = dev.Status;
                var prevWatts = dev.CurrentPowerWatts;

                var newOnline = st.Success && !st.DeviceOffline;
                var newIsOn = st.ActualIsOn ?? (dev.Status == DeviceStatus.On);
                var newStatus = !newOnline ? DeviceStatus.Unavailable : (newIsOn ? DeviceStatus.On : DeviceStatus.Off);
                var newWatts = (newOnline && newIsOn) ? Math.Max(0m, st.MeasuredPowerWatts ?? dev.CurrentPowerWatts) : 0m;

                decimal? todayKwh = null;
                decimal? totalKwh = null;
                if (newOnline && shouldFetchEnergyStats)
                {
                    (todayKwh, totalKwh) = await _tuya.GetDeviceEnergyStatsAsync(dev.EndpointAddress, tzOffset, cfg, ct);
                }

                // Accurate time-weighted kWh accumulation based on real elapsed time since last energy sample
                if (newOnline && newIsOn && newWatts > 0m)
                {
                    var lastMetric = await _db.EnergyMetrics
                        .AsNoTracking()
                        .Where(m => m.DeviceId == dev.Id)
                        .OrderByDescending(m => m.RecordedAt)
                        .FirstOrDefaultAsync(ct);

                    var elapsedSec = lastMetric != null
                        ? (now - lastMetric.RecordedAt).TotalSeconds
                        : Math.Min(60, Math.Max(10, (now - dev.LastSeenAt).TotalSeconds));

                    if (elapsedSec >= 15)
                    {
                        var clampedHours = Math.Min(elapsedSec, 300) / 3600.0;
                        var kwh = Math.Round(newWatts / 1000m * (decimal)clampedHours, 5);
                        _db.EnergyMetrics.Add(new EnergyMetric
                        {
                            DeviceId = dev.Id,
                            PowerWatts = newWatts,
                            ConsumedKwh = kwh,
                            RecordedAt = now
                        });
                    }
                }

                dev.IsOnline = newOnline;
                dev.Status = newStatus;
                dev.CurrentPowerWatts = newWatts;
                if (newOnline) dev.LastSeenAt = now;

                if (st.MeasuredVoltageV.HasValue || st.MeasuredCurrentMa.HasValue || todayKwh.HasValue || totalKwh.HasValue)
                {
                    dev.SettingsJson = MergeLiveTelemetryIntoSettings(
                        dev.SettingsJson,
                        st.MeasuredVoltageV,
                        newIsOn ? st.MeasuredCurrentMa : 0m,
                        todayKwh,
                        totalKwh);
                }

                var stateChanged = prevOnline != newOnline || prevStatus != newStatus;
                var powerChanged = Math.Abs(prevWatts - newWatts) >= 0.3m;
                if (stateChanged || powerChanged)
                {
                    updatedCount++;
                    if (stateChanged)
                    {
                        var label = !newOnline ? "не в сети" : (newStatus == DeviceStatus.On ? "включено" : "выключено");
                        await _events.LogEventAsync(EventType.DeviceStateChanged, EventSeverity.Info,
                            $"«{dev.Name}»: {label} (синхронизация)",
                            $"Реальное состояние обновлено из Tuya Cloud. Мощность: {newWatts:0.0} Вт.",
                            deviceId: dev.Id, ct: ct);
                    }
                    await BroadcastDeviceAsync(dev, ct);
                }
            }

            _lastTuyaSyncUtc = DateTimeOffset.UtcNow;
            if (shouldFetchEnergyStats) _lastTuyaEnergyStatsUtc = _lastTuyaSyncUtc;
            await _db.SaveChangesAsync(ct);
            return updatedCount;
        }
        catch
        {
            return 0;
        }
        finally
        {
            TuyaSyncLock.Release();
        }
    }

    private static string MergeLiveTelemetryIntoSettings(
        string? settingsJson,
        decimal? voltageV,
        decimal? currentMa,
        decimal? todayKwh,
        decimal? totalKwh,
        string? switchCode = null)
    {
        var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(settingsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(settingsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in doc.RootElement.EnumerateObject())
                    {
                        dict[p.Name] = p.Value.ValueKind switch
                        {
                            JsonValueKind.String => p.Value.GetString(),
                            JsonValueKind.Number => p.Value.TryGetDecimal(out var dec) ? dec : p.Value.GetDouble(),
                            JsonValueKind.True => true,
                            JsonValueKind.False => false,
                            _ => p.Value.ToString()
                        };
                    }
                }
            }
            catch { }
        }
        if (voltageV.HasValue) dict["liveVoltageV"] = voltageV.Value;
        if (currentMa.HasValue) dict["liveCurrentMa"] = currentMa.Value;
        if (todayKwh.HasValue) dict["tuyaTodayKwh"] = todayKwh.Value;
        if (totalKwh.HasValue) dict["tuyaTotalKwh"] = totalKwh.Value;
        if (!string.IsNullOrWhiteSpace(switchCode)) dict["switchCode"] = switchCode.Trim();
        return JsonSerializer.Serialize(dict);
    }

    public async Task<(bool Ok, string Message, Device? Device)> ExecuteCommandAsync(
        long deviceId,
        DeviceCommandDto cmd,
        long? actorUserId = null,
        long? scenarioId = null,
        CancellationToken ct = default)
    {
        var device = await _db.Devices.Include(d => d.Room).FirstOrDefaultAsync(d => d.Id == deviceId, ct);
        if (device == null) return (false, "Устройство не найдено.", null);

        if (cmd.Brightness.HasValue && (cmd.Brightness < 0 || cmd.Brightness > 100))
            return (false, "Яркость должна быть в диапазоне 0–100%.", device);
        if (cmd.ColorTemperature.HasValue && (cmd.ColorTemperature < 2000 || cmd.ColorTemperature > 7000))
            return (false, "Цветовая температура должна быть в диапазоне 2000–7000 K.", device);
        if (cmd.TargetTemperature.HasValue && (cmd.TargetTemperature < 10m || cmd.TargetTemperature > 35m))
            return (false, "Целевая температура должна быть в диапазоне 10–35 °C.", device);

        var parameters = new Dictionary<string, object?>
        {
            ["brightness"] = cmd.Brightness,
            ["colorTemp"] = cmd.ColorTemperature,
            ["colorHex"] = cmd.ColorHex,
            ["targetTemp"] = cmd.TargetTemperature,
            ["climateMode"] = cmd.ClimateMode?.ToString(),
            ["isLocked"] = cmd.IsLocked
        };

        // For "toggle" on TuyaCloud, check real live physical state first so we send explicit turn_on / turn_off!
        var effectiveCommand = cmd.Command;
        if (cmd.Command.Equals("toggle", StringComparison.OrdinalIgnoreCase) &&
            device.Protocol.Equals("TuyaCloud", StringComparison.OrdinalIgnoreCase) &&
            _tuya != null)
        {
            var liveSt = await _tuya.GetDeviceStatusAsync(device.EndpointAddress, null, ct);
            if (liveSt.Success && liveSt.ActualIsOn.HasValue)
            {
                device.Status = liveSt.ActualIsOn.Value ? DeviceStatus.On : DeviceStatus.Off;
                effectiveCommand = liveSt.ActualIsOn.Value ? "turn_off" : "turn_on";
            }
            else
            {
                effectiveCommand = device.Status == DeviceStatus.On ? "turn_off" : "turn_on";
            }
        }

        // Send REAL network command through RealDeviceGateway!
        var gwResult = await _gateway.SendCommandAsync(device, effectiveCommand, parameters, ct);
        if (!gwResult.Success)
        {
            if (gwResult.DeviceOffline)
            {
                device.IsOnline = false;
                device.Status = DeviceStatus.Unavailable;
                device.CurrentPowerWatts = 0m;
                await _db.SaveChangesAsync(ct);

                await _events.LogEventAsync(EventType.DeviceUnavailable, EventSeverity.Critical,
                    $"Устройство «{device.Name}» недоступно",
                    gwResult.Message,
                    userId: actorUserId, deviceId: device.Id, scenarioId: scenarioId,
                    createNotifications: true, ct: ct);

                await BroadcastDeviceAsync(device, ct);
            }
            else
            {
                await _events.LogEventAsync(EventType.UserAction, EventSeverity.Warning,
                    $"Команда для «{device.Name}» отклонена",
                    gwResult.Message,
                    userId: actorUserId, deviceId: device.Id, scenarioId: scenarioId,
                    createNotifications: false, ct: ct);
            }
            return (false, gwResult.Message, device);
        }

        device.IsOnline = true;
        device.LastSeenAt = DateTimeOffset.UtcNow;

        string actionDesc;
        switch (effectiveCommand.ToLowerInvariant())
        {
            case "turn_on":
                device.Status = DeviceStatus.On;
                if (cmd.Brightness.HasValue) device.Brightness = cmd.Brightness.Value;
                if (cmd.ColorTemperature.HasValue) device.ColorTemperature = cmd.ColorTemperature.Value;
                if (!string.IsNullOrWhiteSpace(cmd.ColorHex)) device.ColorHex = cmd.ColorHex;
                if (device.Category == DeviceCategory.Climate && device.ClimateMode == ClimateMode.Off)
                    device.ClimateMode = ClimateMode.Auto;
                actionDesc = "включено";
                break;

            case "turn_off":
                device.Status = DeviceStatus.Off;
                if (device.Category == DeviceCategory.Climate)
                    device.ClimateMode = ClimateMode.Off;
                actionDesc = "выключено";
                break;

            case "toggle":
                if (device.Status == DeviceStatus.On)
                {
                    device.Status = DeviceStatus.Off;
                    if (device.Category == DeviceCategory.Climate) device.ClimateMode = ClimateMode.Off;
                    actionDesc = "выключено";
                }
                else
                {
                    device.Status = DeviceStatus.On;
                    if (device.Category == DeviceCategory.Climate && device.ClimateMode == ClimateMode.Off)
                        device.ClimateMode = ClimateMode.Auto;
                    actionDesc = "включено";
                }
                break;

            case "set_light":
                if (cmd.Brightness.HasValue)
                {
                    device.Brightness = cmd.Brightness.Value;
                    device.Status = cmd.Brightness.Value > 0 ? DeviceStatus.On : DeviceStatus.Off;
                }
                if (cmd.ColorTemperature.HasValue) device.ColorTemperature = cmd.ColorTemperature.Value;
                if (!string.IsNullOrWhiteSpace(cmd.ColorHex)) device.ColorHex = cmd.ColorHex;
                actionDesc = $"освещение {device.Brightness}% / {device.ColorTemperature}K";
                break;

            case "set_climate":
                if (cmd.TargetTemperature.HasValue) device.TargetTemperature = cmd.TargetTemperature.Value;
                if (cmd.ClimateMode.HasValue)
                {
                    device.ClimateMode = cmd.ClimateMode.Value;
                    device.Status = cmd.ClimateMode.Value == ClimateMode.Off ? DeviceStatus.Off : DeviceStatus.On;
                }
                if (cmd.AutoClimateEnabled.HasValue) device.AutoClimateEnabled = cmd.AutoClimateEnabled.Value;
                actionDesc = $"климат {device.TargetTemperature:0.0} °C, режим {device.ClimateMode}";
                break;

            case "lock":
                device.IsLocked = true;
                device.Status = DeviceStatus.On;
                actionDesc = "заблокировано";
                break;

            case "unlock":
                device.IsLocked = false;
                device.Status = DeviceStatus.Off;
                actionDesc = "разблокировано";
                break;

            default:
                return (false, $"Неизвестная команда: {cmd.Command}", device);
        }

        // Prefer real hardware-measured wattage; when turned OFF, power is ALWAYS 0 W!
        if (device.Status != DeviceStatus.On)
        {
            device.CurrentPowerWatts = 0m;
        }
        else if (gwResult.MeasuredPowerWatts.HasValue)
        {
            device.CurrentPowerWatts = Math.Max(0m, gwResult.MeasuredPowerWatts.Value);
        }
        else if (!device.Protocol.Equals("TuyaCloud", StringComparison.OrdinalIgnoreCase))
        {
            device.CurrentPowerWatts = CalculatePowerWatts(device);
        }
        else
        {
            device.CurrentPowerWatts = 0m;
        }

        if (gwResult.MeasuredVoltageV.HasValue || gwResult.MeasuredCurrentMa.HasValue || !string.IsNullOrWhiteSpace(gwResult.ResolvedSwitchCode))
        {
            device.SettingsJson = MergeLiveTelemetryIntoSettings(
                device.SettingsJson,
                gwResult.MeasuredVoltageV,
                device.Status == DeviceStatus.On ? gwResult.MeasuredCurrentMa : 0m,
                null, null,
                gwResult.ResolvedSwitchCode);
        }

        if (device.Status == DeviceStatus.On && device.CurrentPowerWatts > 0m)
        {
            var lastMetric = await _db.EnergyMetrics.AsNoTracking()
                .Where(m => m.DeviceId == device.Id)
                .OrderByDescending(m => m.RecordedAt)
                .FirstOrDefaultAsync(ct);
            if (lastMetric == null || (DateTimeOffset.UtcNow - lastMetric.RecordedAt).TotalSeconds >= 10)
            {
                _db.EnergyMetrics.Add(new EnergyMetric
                {
                    DeviceId = device.Id,
                    PowerWatts = device.CurrentPowerWatts,
                    ConsumedKwh = Math.Round(device.CurrentPowerWatts / 1000m * (1m / 120m), 5),
                    RecordedAt = DateTimeOffset.UtcNow
                });
            }
        }

        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(
            device.Category == DeviceCategory.Lock ? EventType.SecurityAlert : EventType.DeviceStateChanged,
            device.Category == DeviceCategory.Lock && device.IsLocked == false ? EventSeverity.Warning : EventSeverity.Info,
            $"Устройство «{device.Name}»: {actionDesc}",
            $"{gwResult.Message} Мощность: {device.CurrentPowerWatts:0.0} Вт.",
            userId: actorUserId, deviceId: device.Id, scenarioId: scenarioId,
            createNotifications: device.Category == DeviceCategory.Lock, ct: ct);

        await BroadcastDeviceAsync(device, ct);
        return (true, $"Устройство «{device.Name}» — {actionDesc} ({gwResult.LatencyMs} мс).", device);
    }

    // Lighting Groups
    public async Task<List<LightGroup>> GetLightGroupsAsync(CancellationToken ct = default) =>
        await _db.LightGroups.AsNoTracking().OrderBy(g => g.Id).ToListAsync(ct);

    public async Task<LightGroup> CreateLightGroupAsync(LightGroupCreateDto dto, CancellationToken ct = default)
    {
        var g = new LightGroup
        {
            Name = dto.Name.Trim(),
            Description = dto.Description?.Trim() ?? string.Empty,
            DeviceIdsJson = JsonSerializer.Serialize(dto.DeviceIds),
            IsOn = false,
            Brightness = 80,
            ColorTemperature = 4000
        };
        _db.LightGroups.Add(g);
        await _db.SaveChangesAsync(ct);
        return g;
    }

    public async Task<bool> DeleteLightGroupAsync(long id, CancellationToken ct = default)
    {
        var g = await _db.LightGroups.FindAsync([id], ct);
        if (g == null) return false;
        _db.LightGroups.Remove(g);
        await _db.SaveChangesAsync(ct);
        return true;
    }

    public async Task<LightGroup?> ControlLightGroupAsync(long groupId, LightGroupControlDto dto, long? actorUserId, CancellationToken ct = default)
    {
        var g = await _db.LightGroups.FindAsync([groupId], ct);
        if (g == null) return null;

        g.IsOn = dto.IsOn;
        if (dto.Brightness.HasValue) g.Brightness = Math.Clamp(dto.Brightness.Value, 0, 100);
        if (dto.ColorTemperature.HasValue) g.ColorTemperature = Math.Clamp(dto.ColorTemperature.Value, 2700, 6500);
        await _db.SaveChangesAsync(ct);

        var ids = JsonSerializer.Deserialize<List<long>>(g.DeviceIdsJson) ?? new();
        foreach (var did in ids)
        {
            await ExecuteCommandAsync(did, new DeviceCommandDto(
                dto.IsOn ? "turn_on" : "turn_off",
                Brightness: dto.IsOn ? g.Brightness : null,
                ColorTemperature: dto.IsOn ? g.ColorTemperature : null),
                actorUserId: actorUserId, ct: ct);
        }
        return g;
    }

    // Security Arm / Disarm
    public async Task<SecurityState> GetSecurityStateAsync(CancellationToken ct = default)
    {
        var st = await _db.SecurityStates.OrderByDescending(s => s.Id).FirstOrDefaultAsync(ct);
        if (st == null)
        {
            st = new SecurityState { IsArmed = false, Mode = "Снято с охраны", UpdatedAt = DateTimeOffset.UtcNow };
            _db.SecurityStates.Add(st);
            await _db.SaveChangesAsync(ct);
        }
        return st;
    }

    public async Task<SecurityState> SetSecurityStateAsync(bool isArmed, string mode, string updatedBy, long? actorUserId = null, long? scenarioId = null, CancellationToken ct = default)
    {
        var st = await GetSecurityStateAsync(ct);
        st.IsArmed = isArmed;
        st.Mode = string.IsNullOrWhiteSpace(mode) ? (isArmed ? "Полная охрана" : "Снято с охраны") : mode;
        st.UpdatedAt = DateTimeOffset.UtcNow;
        st.UpdatedBy = updatedBy;
        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(EventType.SecurityAlert,
            isArmed ? EventSeverity.Warning : EventSeverity.Info,
            isArmed ? $"Охрана активирована ({st.Mode})" : "Система снята с охраны",
            $"Режим безопасности изменен: {updatedBy}.",
            userId: actorUserId, scenarioId: scenarioId, createNotifications: true, ct: ct);

        await _realtime.NotifySecurityUpdatedAsync(new { st.IsArmed, st.Mode, st.UpdatedAt, st.UpdatedBy }, ct);
        return st;
    }

    private static decimal CalculatePowerWatts(Device d)
    {
        if (!d.IsOnline || d.Status != DeviceStatus.On) return 0m;
        return d.Category switch
        {
            DeviceCategory.Lighting => Math.Round(d.RatedPowerWatts * ((d.Brightness ?? 100) / 100m), 1),
            DeviceCategory.Climate => d.ClimateMode switch
            {
                ClimateMode.Heat => Math.Round(d.RatedPowerWatts * 0.72m, 1),
                ClimateMode.Cool => Math.Round(d.RatedPowerWatts * 0.65m, 1),
                ClimateMode.Auto => Math.Round(d.RatedPowerWatts * 0.50m, 1),
                ClimateMode.Fan => Math.Round(d.RatedPowerWatts * 0.15m, 1),
                _ => 0m
            },
            _ => d.RatedPowerWatts
        };
    }

    private Task BroadcastDeviceAsync(Device d, CancellationToken ct) =>
        _realtime.NotifyDeviceUpdatedAsync(new
        {
            d.Id,
            d.Name,
            d.RoomId,
            RoomName = d.Room?.Name ?? "",
            Category = d.Category.ToString(),
            Status = d.Status.ToString(),
            d.IsOnline,
            d.Brightness,
            d.ColorTemperature,
            d.ColorHex,
            d.TargetTemperature,
            ClimateMode = d.ClimateMode?.ToString(),
            d.IsLocked,
            d.CurrentPowerWatts,
            d.Protocol,
            d.EndpointAddress,
            d.LastSeenAt
        }, ct);
}
