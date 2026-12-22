using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using SmartHome.Application.DTOs;
using SmartHome.DAL;
using SmartHome.Domain.Enums;

namespace SmartHome.Application.Services;

public class AnalyticsReportService
{
    private readonly SmartHomeDbContext _db;
    private readonly EventAndNotificationService _events;

    public AnalyticsReportService(SmartHomeDbContext db, EventAndNotificationService events)
    {
        _db = db;
        _events = events;
    }

    public async Task<DashboardSummaryDto> GetDashboardSummaryAsync(
        UserRole role,
        DateTimeOffset? lastNotifReadAt,
        bool securityAlertsOnly,
        CancellationToken ct = default)
    {
        var devices = await _db.Devices.AsNoTracking().ToListAsync(ct);
        var sensors = await _db.Sensors.AsNoTracking().ToListAsync(ct);
        var activeScenarios = await _db.AutomationScenarios.CountAsync(s => s.IsEnabled, ct);
        var sec = await _db.SecurityStates.AsNoTracking().OrderByDescending(s => s.Id).FirstOrDefaultAsync(ct);
        var (unread, _) = await _events.GetAlertsAsync(role, lastNotifReadAt, securityAlertsOnly, ct);

        var tempSensors = sensors.Where(s => s.Type == SensorType.Temperature && s.IsOnline).ToList();
        var humSensors = sensors.Where(s => s.Type == SensorType.Humidity && s.IsOnline).ToList();

        return new DashboardSummaryDto(
            TotalDevices: devices.Count,
            OnlineDevices: devices.Count(d => d.IsOnline),
            ActiveDevices: devices.Count(d => d.Status == DeviceStatus.On && d.IsOnline),
            OfflineDevices: devices.Count(d => !d.IsOnline || d.Status == DeviceStatus.Unavailable),
            TotalSensors: sensors.Count,
            ActiveScenarios: activeScenarios,
            CurrentWatts: Math.Round(devices.Sum(d => d.CurrentPowerWatts), 1),
            AvgTemperature: tempSensors.Count > 0 ? Math.Round(tempSensors.Average(s => s.CurrentValue), 1) : null,
            AvgHumidity: humSensors.Count > 0 ? Math.Round(humSensors.Average(s => s.CurrentValue), 1) : null,
            SecurityArmed: sec?.IsArmed ?? false,
            SecurityMode: sec?.Mode ?? "Снято с охраны",
            UnreadNotifications: unread);
    }

    public Task<EnergySummaryDto> GetEnergyAnalyticsAsync(int hours = 24, CancellationToken ct = default)
    {
        var period = hours switch
        {
            <= 24 => "day",
            <= 168 => "week",
            <= 744 => "month",
            <= 8784 => "year",
            _ => "all"
        };
        return GetEnergyAnalyticsAsync(period, ct);
    }

    public async Task<EnergySummaryDto> GetEnergyAnalyticsAsync(string? period, CancellationToken ct = default)
    {
        var normPeriod = (period ?? "day").Trim().ToLowerInvariant() switch
        {
            "24" or "24h" or "day" or "1d" => "day",
            "168" or "7d" or "week" => "week",
            "720" or "30d" or "month" => "month",
            "8760" or "365d" or "year" => "year",
            "all" or "alltime" or "0" => "all",
            _ => "day"
        };

        var settings = await _db.HubSettings.AsNoTracking().FirstOrDefaultAsync(ct);
        var tzOffset = TimeSpan.FromMinutes(settings?.TimeZoneOffsetMinutes ?? 120);
        var tariff = settings is { ElectricityTariff: > 0m } ? settings.ElectricityTariff : 1.40m;
        var currency = !string.IsNullOrWhiteSpace(settings?.CurrencyLabel) ? settings!.CurrencyLabel : "руб. ПМР";

        var utcNow = DateTimeOffset.UtcNow;
        var localNow = utcNow.ToOffset(tzOffset);
        var localTodayStart = new DateTimeOffset(localNow.Year, localNow.Month, localNow.Day, 0, 0, 0, tzOffset);

        DateTimeOffset? sinceUtc = normPeriod switch
        {
            "day" => utcNow.AddHours(-23),
            "week" => localTodayStart.AddDays(-6).ToUniversalTime(),
            "month" => localTodayStart.AddDays(-29).ToUniversalTime(),
            "year" => new DateTimeOffset(localNow.Year, localNow.Month, 1, 0, 0, 0, tzOffset).AddMonths(-11).ToUniversalTime(),
            _ => null
        };

        var periodLabel = normPeriod switch
        {
            "day" => "За последние 24 часа",
            "week" => "За последние 7 дней",
            "month" => "За последние 30 дней",
            "year" => "За последние 12 месяцев",
            _ => "За всё время"
        };

        var devices = await _db.Devices.Include(d => d.Room).AsNoTracking().ToListAsync(ct);
        var metricsQuery = _db.EnergyMetrics
            .Include(m => m.Device).ThenInclude(d => d.Room)
            .AsNoTracking()
            .AsQueryable();

        if (sinceUtc.HasValue)
            metricsQuery = metricsQuery.Where(m => m.RecordedAt >= sinceUtc.Value);

        var metrics = await metricsQuery.ToListAsync(ct);

        var currentTotalWatts = Math.Round(devices.Where(d => d.IsOnline && d.Status == DeviceStatus.On).Sum(d => d.CurrentPowerWatts), 1);

        var metricsByDev = metrics
            .GroupBy(m => m.DeviceId)
            .ToDictionary(g => g.Key, g => Math.Round(g.Sum(x => x.ConsumedKwh), 4));

        // Combine local DB samples with Tuya Cloud device telemetry (Voltage, Current, Today kWh, Total kWh)
        var effectiveKwhByDev = new Dictionary<long, decimal>();
        var liveTelemetryByDev = new Dictionary<long, (decimal? V, decimal? Ma, decimal? Today, decimal? Total)>();
        foreach (var d in devices)
        {
            var tel = ParseDeviceTelemetry(d.SettingsJson);
            liveTelemetryByDev[d.Id] = tel;
            var dbKwh = metricsByDev.TryGetValue(d.Id, out var k) ? k : 0m;
            var effKwh = dbKwh;
            if (normPeriod == "day" && tel.Today.HasValue && tel.Today.Value > effKwh)
                effKwh = tel.Today.Value;
            else if (normPeriod == "all" && tel.Total.HasValue && tel.Total.Value > effKwh)
                effKwh = tel.Total.Value;
            else if (normPeriod is "week" or "month" or "year" && tel.Today.HasValue && tel.Today.Value > effKwh)
                effKwh = tel.Today.Value;

            if (effKwh > 0m) effectiveKwhByDev[d.Id] = Math.Round(effKwh, 3);
        }

        var totalKwh = Math.Round(effectiveKwhByDev.Values.Sum(), 3);
        var periodCost = Math.Round(totalKwh * tariff, 2);

        decimal forecastDaysBasis = normPeriod switch
        {
            "day" => 1m,
            "week" => 7m,
            "month" => 30m,
            "year" => 365m,
            _ => metrics.Count > 0
                ? Math.Max(1m, (decimal)Math.Ceiling((utcNow - metrics.Min(m => m.RecordedAt)).TotalDays))
                : 1m
        };
        var monthlyForecast = Math.Round(periodCost / forecastDaysBasis * 30m, 2);

        var byDevice = devices
            .Where(d => effectiveKwhByDev.ContainsKey(d.Id) || d.CurrentPowerWatts > 0m || liveTelemetryByDev[d.Id].Total.HasValue)
            .Select(d =>
            {
                var kwh = effectiveKwhByDev.TryGetValue(d.Id, out var k) ? k : 0m;
                var liveWatts = (d.IsOnline && d.Status == DeviceStatus.On) ? d.CurrentPowerWatts : 0m;
                var tel = liveTelemetryByDev[d.Id];
                var share = totalKwh > 0
                    ? Math.Round(kwh / totalKwh * 100m, 1)
                    : (currentTotalWatts > 0 ? Math.Round(liveWatts / currentTotalWatts * 100m, 1) : 0m);
                return new EnergyByEntityDto(d.Id, d.Name, Math.Round(liveWatts, 1), kwh, share, tel.V, tel.Ma, tel.Total);
            })
            .OrderByDescending(x => x.TotalKwh)
            .ThenByDescending(x => x.PowerWatts)
            .ToList();

        var byRoom = devices
            .GroupBy(d => new { d.RoomId, RoomName = d.Room?.Name ?? "Без комнаты" })
            .Select(g =>
            {
                var kwh = Math.Round(g.Sum(d => effectiveKwhByDev.TryGetValue(d.Id, out var k) ? k : 0m), 3);
                var watts = Math.Round(g.Where(d => d.IsOnline && d.Status == DeviceStatus.On).Sum(d => d.CurrentPowerWatts), 1);
                var share = totalKwh > 0
                    ? Math.Round(kwh / totalKwh * 100m, 1)
                    : (currentTotalWatts > 0 ? Math.Round(watts / currentTotalWatts * 100m, 1) : 0m);
                return new EnergyByEntityDto(g.Key.RoomId, g.Key.RoomName, watts, kwh, share);
            })
            .Where(r => r.TotalKwh > 0m || r.PowerWatts > 0m)
            .OrderByDescending(x => x.TotalKwh)
            .ThenByDescending(x => x.PowerWatts)
            .ToList();

        var timeline = BuildEnergyTimeline(normPeriod, metrics, tzOffset, localNow, currentTotalWatts);

        var recs = BuildRecommendations(devices, byDevice, currentTotalWatts);
        return new EnergySummaryDto(
            currentTotalWatts,
            totalKwh,
            periodCost,
            byDevice,
            byRoom,
            timeline,
            recs,
            tariff,
            currency,
            normPeriod,
            periodLabel,
            monthlyForecast);
    }

    private static List<EnergyTimePointDto> BuildEnergyTimeline(
        string period,
        List<Domain.Entities.EnergyMetric> metrics,
        TimeSpan tzOffset,
        DateTimeOffset localNow,
        decimal currentTotalWatts)
    {
        var points = new List<EnergyTimePointDto>();
        string[] ruMonths = ["Янв", "Фев", "Мар", "Апр", "Май", "Июн", "Июл", "Авг", "Сен", "Окт", "Ноя", "Дек"];

        if (period == "day")
        {
            var byHour = metrics
                .GroupBy(m =>
                {
                    var loc = m.RecordedAt.ToOffset(tzOffset);
                    return new DateTime(loc.Year, loc.Month, loc.Day, loc.Hour, 0, 0);
                })
                .ToDictionary(
                    g => g.Key,
                    g => (
                        Watts: Math.Round(g.GroupBy(x => x.DeviceId).Sum(dg => dg.Average(x => x.PowerWatts)), 1),
                        Kwh: Math.Round(g.Sum(x => x.ConsumedKwh), 4)
                    ));

            var curHour = new DateTime(localNow.Year, localNow.Month, localNow.Day, localNow.Hour, 0, 0);
            for (int i = 23; i >= 0; i--)
            {
                var slot = curHour.AddHours(-i);
                var has = byHour.TryGetValue(slot, out var val);
                var watts = has ? val.Watts : (i == 0 && currentTotalWatts > 0 ? currentTotalWatts : 0m);
                var kwh = has ? val.Kwh : 0m;
                points.Add(new EnergyTimePointDto(slot.ToString("HH:00"), watts, kwh));
            }
            return points;
        }

        if (period is "week" or "month")
        {
            var daysCount = period == "week" ? 7 : 30;
            var byDay = metrics
                .GroupBy(m => DateOnly.FromDateTime(m.RecordedAt.ToOffset(tzOffset).DateTime))
                .ToDictionary(
                    g => g.Key,
                    g => (
                        Watts: Math.Round(g.GroupBy(x => x.DeviceId).Sum(dg => dg.Average(x => x.PowerWatts)), 1),
                        Kwh: Math.Round(g.Sum(x => x.ConsumedKwh), 4)
                    ));

            var today = DateOnly.FromDateTime(localNow.DateTime);
            for (int i = daysCount - 1; i >= 0; i--)
            {
                var day = today.AddDays(-i);
                var has = byDay.TryGetValue(day, out var val);
                var watts = has ? val.Watts : (i == 0 && currentTotalWatts > 0 ? currentTotalWatts : 0m);
                var kwh = has ? val.Kwh : 0m;
                points.Add(new EnergyTimePointDto(day.ToString("dd.MM"), watts, kwh));
            }
            return points;
        }

        if (period == "year")
        {
            var byMonth = metrics
                .GroupBy(m =>
                {
                    var loc = m.RecordedAt.ToOffset(tzOffset);
                    return (loc.Year, loc.Month);
                })
                .ToDictionary(
                    g => g.Key,
                    g => (
                        Watts: Math.Round(g.GroupBy(x => x.DeviceId).Sum(dg => dg.Average(x => x.PowerWatts)), 1),
                        Kwh: Math.Round(g.Sum(x => x.ConsumedKwh), 4)
                    ));

            var curMonth = new DateTime(localNow.Year, localNow.Month, 1);
            for (int i = 11; i >= 0; i--)
            {
                var m = curMonth.AddMonths(-i);
                var has = byMonth.TryGetValue((m.Year, m.Month), out var val);
                var label = $"{ruMonths[m.Month - 1]} {(m.Year % 100):00}";
                points.Add(new EnergyTimePointDto(label, has ? val.Watts : 0m, has ? val.Kwh : 0m));
            }
            return points;
        }

        // "all": dynamically choose daily buckets (up to 45d) or monthly buckets (> 45d), minimum 7-day baseline
        var todayAll = DateOnly.FromDateTime(localNow.DateTime);
        var minDay = metrics.Count > 0
            ? DateOnly.FromDateTime(metrics.Min(m => m.RecordedAt.ToOffset(tzOffset).DateTime))
            : todayAll.AddDays(-6);
        var spanDays = todayAll.DayNumber - minDay.DayNumber;

        if (spanDays <= 45)
        {
            var startDay = spanDays < 6 ? todayAll.AddDays(-6) : minDay;
            var byDay = metrics
                .GroupBy(m => DateOnly.FromDateTime(m.RecordedAt.ToOffset(tzOffset).DateTime))
                .ToDictionary(
                    g => g.Key,
                    g => (
                        Watts: Math.Round(g.GroupBy(x => x.DeviceId).Sum(dg => dg.Average(x => x.PowerWatts)), 1),
                        Kwh: Math.Round(g.Sum(x => x.ConsumedKwh), 4)
                    ));

            for (var d = startDay; d <= todayAll; d = d.AddDays(1))
            {
                var has = byDay.TryGetValue(d, out var val);
                var watts = has ? val.Watts : (d == todayAll && currentTotalWatts > 0 ? currentTotalWatts : 0m);
                points.Add(new EnergyTimePointDto(d.ToString("dd.MM"), watts, has ? val.Kwh : 0m));
            }
            return points;
        }
        else
        {
            var byMonth = metrics
                .GroupBy(m =>
                {
                    var loc = m.RecordedAt.ToOffset(tzOffset);
                    return (loc.Year, loc.Month);
                })
                .ToDictionary(
                    g => g.Key,
                    g => (
                        Watts: Math.Round(g.GroupBy(x => x.DeviceId).Sum(dg => dg.Average(x => x.PowerWatts)), 1),
                        Kwh: Math.Round(g.Sum(x => x.ConsumedKwh), 4)
                    ));

            var startM = new DateTime(minDay.Year, minDay.Month, 1);
            var endM = new DateTime(todayAll.Year, todayAll.Month, 1);
            for (var m = startM; m <= endM; m = m.AddMonths(1))
            {
                var has = byMonth.TryGetValue((m.Year, m.Month), out var val);
                points.Add(new EnergyTimePointDto($"{ruMonths[m.Month - 1]} {m.Year}", has ? val.Watts : 0m, has ? val.Kwh : 0m));
            }
            return points;
        }
    }

    private static (decimal? V, decimal? Ma, decimal? Today, decimal? Total) ParseDeviceTelemetry(string? settingsJson)
    {
        if (string.IsNullOrWhiteSpace(settingsJson)) return (null, null, null, null);
        try
        {
            using var doc = JsonDocument.Parse(settingsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null, null, null);
            var r = doc.RootElement;
            decimal? GetDec(string name) =>
                r.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number ? el.GetDecimal() : null;
            return (GetDec("liveVoltageV"), GetDec("liveCurrentMa"), GetDec("tuyaTodayKwh"), GetDec("tuyaTotalKwh"));
        }
        catch { return (null, null, null, null); }
    }

    private static List<string> BuildRecommendations(
        List<Domain.Entities.Device> devices,
        List<EnergyByEntityDto> byDevice,
        decimal currentWatts)
    {
        var recs = new List<string>();
        if (devices.Count == 0)
        {
            recs.Add("Подключите реальные умные розетки (Shelly PM, Tasmota, MQTT) или устройства с энергомониторингом для сбора статистики потребления.");
            return recs;
        }

        var top = byDevice.FirstOrDefault();
        if (top != null && top.SharePercent >= 25m)
            recs.Add($"Наибольший потребитель — «{top.Name}» ({top.SharePercent:0.0}% от общего расхода). Настройте расписание или сценарий отключения.");

        var brightLights = devices.Where(d => d.Category == DeviceCategory.Lighting && d.Status == DeviceStatus.On && (d.Brightness ?? 100) >= 85).ToList();
        if (brightLights.Count > 0)
            recs.Add($"Снижение яркости {brightLights.Count} светильников до 70% позволит сэкономить до 18% расхода на освещение.");

        var activeOutlets = devices.Where(d => d.Category == DeviceCategory.Outlet && d.Status == DeviceStatus.On).ToList();
        if (activeOutlets.Count > 0)
            recs.Add($"Активны умные розетки ({string.Join(", ", activeOutlets.Select(o => o.Name))}). Привяжите их отключение к сценарию ухода из дома.");

        if (currentWatts > 1500m)
            recs.Add($"Текущая пиковая нагрузка {currentWatts:0} Вт превышает порог 1500 Вт.");

        if (recs.Count == 0)
            recs.Add("Текущее энергопотребление находится в оптимальном диапазоне.");

        return recs;
    }

    public async Task<object> GetFullAnalyticsAsync(CancellationToken ct = default)
    {
        var devices = await _db.Devices.Include(d => d.Room).AsNoTracking().ToListAsync(ct);
        var sensors = await _db.Sensors.Include(s => s.Room).AsNoTracking().ToListAsync(ct);
        var scenarios = await _db.AutomationScenarios.AsNoTracking().ToListAsync(ct);
        var events = await _db.SystemEvents.AsNoTracking().OrderByDescending(e => e.CreatedAt).Take(500).ToListAsync(ct);
        var energy = await GetEnergyAnalyticsAsync(24, ct);

        var sensorTriggerStats = events
            .Where(e => e.SensorId.HasValue)
            .GroupBy(e => e.SensorId!.Value)
            .Select(g =>
            {
                var s = sensors.FirstOrDefault(x => x.Id == g.Key);
                return new { SensorId = g.Key, Name = s?.Name ?? $"Датчик #{g.Key}", Triggers = g.Count() };
            })
            .OrderByDescending(x => x.Triggers)
            .ToList();

        var faultReports = events
            .Where(e => e.EventType == EventType.DeviceUnavailable || e.Severity == EventSeverity.Critical)
            .Take(30)
            .Select(e => new { e.Id, e.Title, e.Message, e.CreatedAt, EventType = e.EventType.ToString() })
            .ToList();

        return new
        {
            Energy = energy,
            DevicesByCategory = devices.GroupBy(d => d.Category.ToString()).Select(g => new { Category = g.Key, Total = g.Count(), Online = g.Count(x => x.IsOnline), Active = g.Count(x => x.Status == DeviceStatus.On) }),
            ScenariosStats = scenarios.Select(s => new { s.Id, s.Name, s.IsEnabled, s.ExecutionCount, s.LastStatus, s.LastExecutedAt }),
            SensorTriggerStats = sensorTriggerStats,
            FaultReports = faultReports,
            EventsByType = events.GroupBy(e => e.EventType.ToString()).Select(g => new { EventType = g.Key, Count = g.Count() })
        };
    }

    public async Task<byte[]> ExportExcelReportAsync(CancellationToken ct = default)
    {
        var devices = await _db.Devices.Include(d => d.Room).AsNoTracking().OrderBy(d => d.Id).ToListAsync(ct);
        var sensors = await _db.Sensors.Include(s => s.Room).AsNoTracking().OrderBy(s => s.Id).ToListAsync(ct);
        var scenarios = await _db.AutomationScenarios.AsNoTracking().OrderBy(s => s.Id).ToListAsync(ct);
        var events = await _db.SystemEvents.Include(e => e.Device).AsNoTracking().OrderByDescending(e => e.CreatedAt).Take(300).ToListAsync(ct);
        var energy = await GetEnergyAnalyticsAsync(24, ct);

        using var wb = new XLWorkbook();

        var wsSum = wb.Worksheets.Add("Сводка");
        wsSum.Cell(1, 1).Value = "Сводный отчет информационной системы «Умный дом»";
        wsSum.Cell(1, 1).Style.Font.Bold = true;
        wsSum.Cell(1, 1).Style.Font.FontSize = 14;
        wsSum.Cell(2, 1).Value = $"Дата формирования: {DateTime.Now:dd.MM.yyyy HH:mm}";

        var summaryRows = new (string K, object V)[]
        {
            ("Подключенных реальных устройств", devices.Count),
            ("Устройств онлайн", devices.Count(d => d.IsOnline)),
            ("Устройств активно (Вкл)", devices.Count(d => d.Status == DeviceStatus.On)),
            ("Устройств недоступно", devices.Count(d => !d.IsOnline)),
            ("Подключенных датчиков", sensors.Count),
            ("Активных сценариев автоматизации", scenarios.Count(s => s.IsEnabled)),
            ("Текущее энергопотребление (Вт)", energy.CurrentTotalWatts),
            ("Потребление за 24 ч (кВт·ч)", energy.TotalKwh24h),
            ($"Расчетная стоимость за 24 ч ({energy.CurrencyLabel})", energy.EstimatedDailyCostRub)
        };
        wsSum.Cell(4, 1).Value = "Показатель";
        wsSum.Cell(4, 2).Value = "Значение";
        wsSum.Range("A4:B4").Style.Font.Bold = true;
        wsSum.Range("A4:B4").Style.Fill.BackgroundColor = XLColor.LightSteelBlue;
        for (int i = 0; i < summaryRows.Length; i++)
        {
            wsSum.Cell(5 + i, 1).Value = summaryRows[i].K;
            wsSum.Cell(5 + i, 2).Value = XLCellValue.FromObject(summaryRows[i].V);
        }
        wsSum.Columns().AdjustToContents();

        var wsDev = wb.Worksheets.Add("Устройства");
        string[] devHeaders = ["ID", "Название", "Помещение", "Категория", "Статус", "Онлайн", "Мощность (Вт)", "Протокол", "Адрес"];
        for (int c = 0; c < devHeaders.Length; c++) wsDev.Cell(1, c + 1).Value = devHeaders[c];
        wsDev.Range(1, 1, 1, devHeaders.Length).Style.Font.Bold = true;
        wsDev.Range(1, 1, 1, devHeaders.Length).Style.Fill.BackgroundColor = XLColor.LightSteelBlue;
        for (int i = 0; i < devices.Count; i++)
        {
            var d = devices[i];
            wsDev.Cell(i + 2, 1).Value = d.Id;
            wsDev.Cell(i + 2, 2).Value = d.Name;
            wsDev.Cell(i + 2, 3).Value = d.Room.Name;
            wsDev.Cell(i + 2, 4).Value = d.Category.ToString();
            wsDev.Cell(i + 2, 5).Value = d.Status.ToString();
            wsDev.Cell(i + 2, 6).Value = d.IsOnline ? "Да" : "Нет";
            wsDev.Cell(i + 2, 7).Value = d.CurrentPowerWatts;
            wsDev.Cell(i + 2, 8).Value = d.Protocol;
            wsDev.Cell(i + 2, 9).Value = d.EndpointAddress;
        }
        wsDev.Columns().AdjustToContents();

        var wsSen = wb.Worksheets.Add("Датчики");
        string[] senHeaders = ["ID", "Название", "Помещение", "Тип", "Источник", "Значение", "Ед.", "Мин. порог", "Макс. порог", "Тревога"];
        for (int c = 0; c < senHeaders.Length; c++) wsSen.Cell(1, c + 1).Value = senHeaders[c];
        wsSen.Range(1, 1, 1, senHeaders.Length).Style.Font.Bold = true;
        wsSen.Range(1, 1, 1, senHeaders.Length).Style.Fill.BackgroundColor = XLColor.LightSteelBlue;
        for (int i = 0; i < sensors.Count; i++)
        {
            var s = sensors[i];
            wsSen.Cell(i + 2, 1).Value = s.Id;
            wsSen.Cell(i + 2, 2).Value = s.Name;
            wsSen.Cell(i + 2, 3).Value = s.Room.Name;
            wsSen.Cell(i + 2, 4).Value = s.Type.ToString();
            wsSen.Cell(i + 2, 5).Value = s.SourceProtocol;
            wsSen.Cell(i + 2, 6).Value = s.CurrentValue;
            wsSen.Cell(i + 2, 7).Value = s.Unit;
            wsSen.Cell(i + 2, 8).Value = s.MinThreshold?.ToString() ?? "—";
            wsSen.Cell(i + 2, 9).Value = s.MaxThreshold?.ToString() ?? "—";
            wsSen.Cell(i + 2, 10).Value = s.IsTriggered ? "Да" : "Нет";
        }
        wsSen.Columns().AdjustToContents();

        var wsEn = wb.Worksheets.Add("Энергопотребление");
        string[] enHeaders = ["Устройство", "Текущая мощность (Вт)", "Расход за 24 ч (кВт·ч)", "Доля (%)"];
        for (int c = 0; c < enHeaders.Length; c++) wsEn.Cell(1, c + 1).Value = enHeaders[c];
        wsEn.Range(1, 1, 1, enHeaders.Length).Style.Font.Bold = true;
        wsEn.Range(1, 1, 1, enHeaders.Length).Style.Fill.BackgroundColor = XLColor.LightSteelBlue;
        for (int i = 0; i < energy.ByDevice.Count; i++)
        {
            var e = energy.ByDevice[i];
            wsEn.Cell(i + 2, 1).Value = e.Name;
            wsEn.Cell(i + 2, 2).Value = e.PowerWatts;
            wsEn.Cell(i + 2, 3).Value = e.TotalKwh;
            wsEn.Cell(i + 2, 4).Value = e.SharePercent;
        }
        wsEn.Columns().AdjustToContents();

        var wsEv = wb.Worksheets.Add("Журнал событий");
        string[] evHeaders = ["Время", "Тип", "Уровень", "Заголовок", "Описание"];
        for (int c = 0; c < evHeaders.Length; c++) wsEv.Cell(1, c + 1).Value = evHeaders[c];
        wsEv.Range(1, 1, 1, evHeaders.Length).Style.Font.Bold = true;
        wsEv.Range(1, 1, 1, evHeaders.Length).Style.Fill.BackgroundColor = XLColor.LightSteelBlue;
        for (int i = 0; i < events.Count; i++)
        {
            var ev = events[i];
            wsEv.Cell(i + 2, 1).Value = ev.CreatedAt.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss");
            wsEv.Cell(i + 2, 2).Value = ev.EventType.ToString();
            wsEv.Cell(i + 2, 3).Value = ev.Severity.ToString();
            wsEv.Cell(i + 2, 4).Value = ev.Title;
            wsEv.Cell(i + 2, 5).Value = ev.Message;
        }
        wsEv.Columns().AdjustToContents();

        using var ms = new MemoryStream();
        wb.SaveAs(ms);
        return ms.ToArray();
    }

    public async Task<byte[]> ExportCsvReportAsync(string section = "events", CancellationToken ct = default)
    {
        var sb = new StringBuilder();
        switch (section.ToLowerInvariant())
        {
            case "devices":
                sb.AppendLine("ID;Название;Помещение;Категория;Статус;Онлайн;Мощность (Вт);Протокол;Адрес");
                var devices = await _db.Devices.Include(d => d.Room).AsNoTracking().OrderBy(d => d.Id).ToListAsync(ct);
                foreach (var d in devices)
                    sb.AppendLine($"{d.Id};{CsvEsc(d.Name)};{CsvEsc(d.Room.Name)};{d.Category};{d.Status};{(d.IsOnline ? "Да" : "Нет")};{d.CurrentPowerWatts};{CsvEsc(d.Protocol)};{CsvEsc(d.EndpointAddress)}");
                break;

            case "energy":
                sb.AppendLine("Устройство;Текущая мощность (Вт);Расход за 24 ч (кВт·ч);Доля (%)");
                var energy = await GetEnergyAnalyticsAsync(24, ct);
                foreach (var e in energy.ByDevice)
                    sb.AppendLine($"{CsvEsc(e.Name)};{e.PowerWatts};{e.TotalKwh};{e.SharePercent}");
                break;

            default:
                sb.AppendLine("Время;Тип события;Уровень;Заголовок;Описание");
                var events = await _db.SystemEvents.AsNoTracking().OrderByDescending(e => e.CreatedAt).Take(500).ToListAsync(ct);
                foreach (var ev in events)
                    sb.AppendLine($"{ev.CreatedAt.ToLocalTime():dd.MM.yyyy HH:mm:ss};{ev.EventType};{ev.Severity};{CsvEsc(ev.Title)};{CsvEsc(ev.Message)}");
                break;
        }

        var preamble = Encoding.UTF8.GetPreamble();
        var body = Encoding.UTF8.GetBytes(sb.ToString());
        var result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }

    private static string CsvEsc(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var clean = s.Replace("\"", "\"\"").Replace("\r", " ").Replace("\n", " ");
        return clean.Contains(';') || clean.Contains('"') ? $"\"{clean}\"" : clean;
    }
}
