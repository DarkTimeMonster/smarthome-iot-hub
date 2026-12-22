using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using QRCoder;
using SmartHome.Application.DTOs;
using SmartHome.Application.Services;
using SmartHome.Domain.Enums;
using SmartHome.Domain.Interfaces;
using SmartHome.Web.Extensions;
using SmartHome.Web.Services;

namespace SmartHome.Web.Controllers.Api;

[ApiController]
[Authorize]
[Route("api")]
public class AnalyticsApiController : ControllerBase
{
    private readonly AnalyticsReportService _analytics;
    private readonly EventAndNotificationService _events;
    private readonly BackupService _backups;
    private readonly StorageAndHubService _hub;
    private readonly IMqttHubManager _mqtt;
    private readonly DeviceService _devices;

    public AnalyticsApiController(
        AnalyticsReportService analytics,
        EventAndNotificationService events,
        BackupService backups,
        StorageAndHubService hub,
        IMqttHubManager mqtt,
        DeviceService devices)
    {
        _analytics = analytics;
        _events = events;
        _backups = backups;
        _hub = hub;
        _mqtt = mqtt;
        _devices = devices;
    }

    [HttpGet("dashboard")]
    public async Task<IActionResult> GetDashboard([FromQuery] bool sync = false, CancellationToken ct = default)
    {
        if (sync)
            await _devices.SyncTuyaDevicesLiveAsync(force: false, ct);
        var prefs = UserCookiePrefsHelper.Read(Request);
        var summary = await _analytics.GetDashboardSummaryAsync(
            User.GetUserRole(), prefs.LastNotifReadAt, prefs.SecurityAlertsOnly, ct);
        return Ok(summary);
    }

    [HttpGet("energy")]
    public async Task<IActionResult> GetEnergy(
        [FromQuery] string? period = null,
        [FromQuery] int? hours = null,
        [FromQuery] bool sync = false,
        CancellationToken ct = default)
    {
        if (sync)
            await _devices.SyncTuyaDevicesLiveAsync(force: false, ct);
        if (!string.IsNullOrWhiteSpace(period))
            return Ok(await _analytics.GetEnergyAnalyticsAsync(period, ct));

        var prefs = UserCookiePrefsHelper.Read(Request);
        var h = hours ?? prefs.EnergyPeriodHours;
        return Ok(await _analytics.GetEnergyAnalyticsAsync(h, ct));
    }

    [HttpGet("analytics")]
    public async Task<IActionResult> GetAnalytics(CancellationToken ct)
    {
        var data = await _analytics.GetFullAnalyticsAsync(ct);
        return Ok(data);
    }

    [HttpGet("events")]
    public async Task<IActionResult> GetEvents(
        [FromQuery] EventType? eventType = null,
        [FromQuery] EventSeverity? severity = null,
        [FromQuery] long? deviceId = null,
        [FromQuery] DateTimeOffset? from = null,
        [FromQuery] DateTimeOffset? to = null,
        [FromQuery] string? search = null,
        [FromQuery] int limit = 100,
        CancellationToken ct = default)
    {
        var list = await _events.GetEventsAsync(new EventFilterDto(eventType, severity, deviceId, from, to, search, limit), ct);
        return Ok(list.Select(e => new
        {
            e.Id,
            EventType = e.EventType.ToString(),
            Severity = e.Severity.ToString(),
            e.IsAlert,
            e.Title,
            e.Message,
            e.DeviceId,
            DeviceName = e.Device?.Name,
            e.SensorId,
            SensorName = e.Sensor?.Name,
            e.ScenarioId,
            ScenarioName = e.Scenario?.Name,
            e.UserId,
            UserName = e.User?.FullName,
            e.CreatedAt
        }));
    }

    /// <summary>
    /// Reads alerts directly from system_events and evaluates read-status using the user's HTTP Cookie (sh_prefs),
    /// eliminating duplicate per-user rows in PostgreSQL!
    /// </summary>
    [HttpGet("notifications")]
    public async Task<IActionResult> GetNotifications(CancellationToken ct = default)
    {
        var prefs = UserCookiePrefsHelper.Read(Request);
        if (!prefs.NotificationsEnabled)
            return Ok(new { unreadCount = 0, items = Array.Empty<object>() });

        var (unreadCount, list) = await _events.GetAlertsAsync(
            User.GetUserRole(), prefs.LastNotifReadAt, prefs.SecurityAlertsOnly, ct);

        return Ok(new
        {
            unreadCount,
            items = list.Select(n => new
            {
                n.Id,
                n.Title,
                n.Message,
                Severity = n.Severity.ToString(),
                IsRead = prefs.LastNotifReadAt.HasValue && n.CreatedAt <= prefs.LastNotifReadAt.Value,
                n.CreatedAt
            })
        });
    }

    [HttpPost("notifications/read-all")]
    public IActionResult MarkAllRead()
    {
        var prefs = UserCookiePrefsHelper.Read(Request);
        prefs.LastNotifReadAt = DateTimeOffset.UtcNow;
        UserCookiePrefsHelper.Write(Response, prefs);
        return Ok(new { ok = true, lastNotifReadAt = prefs.LastNotifReadAt });
    }

    // --- Real Hub Integration Settings (MQTT Broker + Recorder Retention + PostgreSQL Footprint) ---
    [HttpGet("hub/settings")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetHubSettings(CancellationToken ct)
    {
        var s = await _hub.GetSettingsAsync(ct);
        return Ok(new
        {
            s.MqttEnabled,
            s.MqttHost,
            s.MqttPort,
            s.MqttUsername,
            HasMqttPassword = !string.IsNullOrEmpty(s.MqttPassword),
            s.MqttUseTls,
            s.ReadingsRetentionDays,
            s.EventsRetentionDays,
            s.EnergyRetentionDays,
            s.UpdatedAt,
            MqttStatus = _mqtt.GetStatus()
        });
    }

    [HttpPut("hub/settings")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> SaveHubSettings([FromBody] HubSettingsUpdateDto dto, CancellationToken ct)
    {
        var (settings, status) = await _hub.SaveSettingsAsync(dto, User.GetUserId(), ct);
        return Ok(new { ok = true, settings = new { settings.MqttEnabled, settings.MqttHost, settings.MqttPort, settings.ReadingsRetentionDays, settings.EventsRetentionDays, settings.EnergyRetentionDays }, mqttStatus = status });
    }

    [HttpGet("hub/mqtt-status")]
    public IActionResult GetMqttStatus() => Ok(_mqtt.GetStatus());

    [HttpGet("hub/timezone")]
    public async Task<IActionResult> GetTimezone(CancellationToken ct)
    {
        var offset = await _hub.GetTimeZoneOffsetMinutesAsync(ct);
        var localNow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromMinutes(offset));
        return Ok(new
        {
            offsetMinutes = offset,
            utcLabel = $"UTC{(offset >= 0 ? "+" : "")}{offset / 60}",
            currentLocalTime = localNow.ToString("HH:mm")
        });
    }

    [HttpPost("hub/timezone")]
    public async Task<IActionResult> SetTimezone([FromBody] TimezoneUpdateDto dto, CancellationToken ct)
    {
        var offset = await _hub.SetTimeZoneOffsetMinutesAsync(dto.OffsetMinutes, ct);
        var localNow = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromMinutes(offset));
        return Ok(new
        {
            ok = true,
            offsetMinutes = offset,
            utcLabel = $"UTC{(offset >= 0 ? "+" : "")}{offset / 60}",
            currentLocalTime = localNow.ToString("HH:mm")
        });
    }

    public record TimezoneUpdateDto(int OffsetMinutes);

    [HttpPost("hub/tariff")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> SetTariff([FromBody] TariffUpdateDto dto, CancellationToken ct)
    {
        var (tariff, currency) = await _hub.SetElectricityTariffAsync(dto.Tariff, dto.CurrencyLabel, ct);
        return Ok(new { ok = true, tariff, currencyLabel = currency });
    }

    public record TariffUpdateDto(decimal Tariff, string? CurrencyLabel = "руб. ПМР");

    /// <summary>
    /// Returns the server's real local LAN IPv4 addresses so a user on a PC without Bluetooth
    /// can open the hub directly from their smartphone on the same Wi-Fi network.
    /// </summary>
    [HttpGet("hub/network-info")]
    public IActionResult GetNetworkInfo()
    {
        var port = Request.Host.Port ?? (Request.IsHttps ? 443 : 80);
        var scheme = Request.Scheme;
        var candidates = new List<(int Priority, string Url)>();
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is System.Net.NetworkInformation.NetworkInterfaceType.Loopback
                or System.Net.NetworkInformation.NetworkInterfaceType.Tunnel) continue;

            var nicName = (nic.Name + " " + nic.Description).ToLowerInvariant();
            var isVirtual = nicName.Contains("radmin") || nicName.Contains("vpn") || nicName.Contains("virtual") ||
                            nicName.Contains("hyper-v") || nicName.Contains("vmware") || nicName.Contains("vbox") ||
                            nicName.Contains("wsl") || nicName.Contains("tailscale") || nicName.Contains("hamachi");

            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetwork) continue;
                var b = ua.Address.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue; // skip link-local
                var isHomePrivate = (b[0] == 192 && b[1] == 168) || b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31);
                var priority = (!isVirtual && isHomePrivate) ? 0 : (isHomePrivate ? 1 : 2);
                candidates.Add((priority, $"{scheme}://{ua.Address}:{port}"));
            }
        }
        var lanUrls = candidates.OrderBy(c => c.Priority).Select(c => c.Url).Distinct().ToList();

        // When hosted publicly (e.g. Render / Amvera / custom HTTPS domain), generate the QR code for the public domain!
        var reqHost = Request.Host.Host;
        var isPublicDomain = !string.IsNullOrWhiteSpace(reqHost)
            && !reqHost.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            && !System.Net.IPAddress.TryParse(reqHost, out _);

        var primary = isPublicDomain
            ? $"{scheme}://{Request.Host}"
            : (lanUrls.FirstOrDefault() ?? $"{scheme}://localhost:{port}");

        // Generate real offline scannable SVG QR code so regular users never have to type an IP address!
        string qrSvg;
        using (var gen = new QRCodeGenerator())
        using (var data = gen.CreateQrCode(primary, QRCodeGenerator.ECCLevel.M))
        using (var svgQr = new SvgQRCode(data))
        {
            qrSvg = svgQr.GetGraphic(5, "#0f172a", "#ffffff", drawQuietZones: true);
        }

        return Ok(new
        {
            machineName = Environment.MachineName,
            port,
            primaryLanUrl = primary,
            friendlyUrl = $"{scheme}://{Environment.MachineName.ToLowerInvariant()}:{port}",
            lanUrls,
            qrSvg
        });
    }

    /// <summary>
    /// Detects the user's current phone / device directly from the HTTP connection so they can add
    /// their own smartphone as a presence device in 1 tap without ever knowing what an IP address is!
    /// </summary>
    [HttpGet("hub/client-device")]
    public IActionResult GetCurrentClientDevice()
    {
        var remoteIp = HttpContext.Connection.RemoteIpAddress;
        if (remoteIp != null && remoteIp.IsIPv4MappedToIPv6)
            remoteIp = remoteIp.MapToIPv4();

        var ipStr = remoteIp?.ToString() ?? "127.0.0.1";
        var isLocalhost = ipStr is "127.0.0.1" or "::1";
        var ua = Request.Headers.UserAgent.ToString();

        string deviceLabel = "Этот компьютер";
        bool isMobile = false;
        if (ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase)) { deviceLabel = "Мой iPhone"; isMobile = true; }
        else if (ua.Contains("iPad", StringComparison.OrdinalIgnoreCase)) { deviceLabel = "Мой iPad"; isMobile = true; }
        else if (ua.Contains("Android", StringComparison.OrdinalIgnoreCase)) { deviceLabel = "Мой Android-телефон"; isMobile = true; }
        else if (ua.Contains("Windows", StringComparison.OrdinalIgnoreCase)) { deviceLabel = $"ПК ({Environment.MachineName})"; }
        else if (ua.Contains("Mac", StringComparison.OrdinalIgnoreCase)) { deviceLabel = "Мой Mac"; }

        return Ok(new
        {
            detectedIp = ipStr,
            isLocalhost,
            isMobile,
            suggestedName = deviceLabel
        });
    }

    [HttpGet("hub/storage")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetStorageStats(CancellationToken ct)
    {
        var tables = await _hub.GetStorageStatsAsync(ct);
        var settings = await _hub.GetSettingsAsync(ct);
        return Ok(new
        {
            tables,
            totalRows = tables.Sum(t => t.RowCount),
            totalBytes = tables.Sum(t => t.SizeBytes),
            retention = new { settings.ReadingsRetentionDays, settings.EventsRetentionDays, settings.EnergyRetentionDays },
            cookieStoredItems = new[]
            {
                "Тема оформления (dark/light) — SSR без мерцания",
                "Состояние боковой панели и компактный режим карточек",
                "Фильтры помещений и период графиков (24ч / 3д / 7д)",
                "Настройки уведомлений (вкл/выкл, только тревоги)",
                "Метка прочтения уведомлений (LastNotifReadAt) — 0 лишних строк в БД",
                "Масштаб и позиция холста Node-RED"
            }
        });
    }

    [HttpPost("hub/storage/purge")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> PurgeStorage(CancellationToken ct)
    {
        var res = await _hub.PurgeExpiredDataAsync(User.GetUserId(), ct);
        return Ok(res);
    }

    // --- Real Tuya / Smart Life Cloud OpenAPI & QR Sharing integration ---
    [HttpGet("tuya/settings")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetTuyaSettings(CancellationToken ct) =>
        Ok(await _hub.GetTuyaSettingsAsync(ct));

    [HttpPost("tuya/qr/start")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> StartTuyaQr([FromBody] TuyaQrStartRequestDto dto, CancellationToken ct)
    {
        var res = await _hub.StartTuyaQrLoginAsync(dto?.UserCode ?? string.Empty, ct);
        string? qrSvg = null;
        string? qrPngDataUrl = null;
        if (res.Ok && !string.IsNullOrWhiteSpace(res.QrPayload))
        {
            using var gen = new QRCodeGenerator();
            using var data = gen.CreateQrCode(res.QrPayload, QRCodeGenerator.ECCLevel.M);
            using var svg = new SvgQRCode(data);
            qrSvg = svg.GetGraphic(5, "#0f172a", "#ffffff", drawQuietZones: true);
            using var png = new PngByteQRCode(data);
            var pngBytes = png.GetGraphic(14, [15, 23, 42, 255], [255, 255, 255, 255], drawQuietZones: true);
            qrPngDataUrl = "data:image/png;base64," + Convert.ToBase64String(pngBytes);
        }
        return Ok(new { ok = res.Ok, qrToken = res.QrToken, qrPayload = res.QrPayload, qrSvg, qrPngDataUrl, message = res.Message });
    }

    [HttpPost("tuya/qr/poll")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> PollTuyaQr([FromBody] TuyaQrPollRequestDto dto, CancellationToken ct)
    {
        var (ok, confirmed, pending, message, devices, endpoint) = await _hub.PollTuyaQrLoginAsync(
            dto?.QrToken ?? string.Empty,
            dto?.UserCode ?? string.Empty,
            User.GetUserId(),
            ct);
        return Ok(new { ok, confirmed, pending, message, devices, endpoint });
    }

    [HttpPost("tuya/qr/disconnect")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> DisconnectTuyaQr(CancellationToken ct)
    {
        var (ok, message) = await _hub.DisconnectTuyaQrAsync(User.GetUserId(), ct);
        return Ok(new { ok, message });
    }

    [HttpPost("tuya/discover")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> DiscoverTuyaDevices(
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] TuyaConnectRequestDto? dto,
        CancellationToken ct)
    {
        var (ok, message, devices) = await _hub.SaveAndDiscoverTuyaAsync(dto, User.GetUserId(), ct);
        return Ok(new { ok, message, devices });
    }

    [HttpPost("tuya/import")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ImportTuyaDevices([FromBody] TuyaImportRequestDto dto, CancellationToken ct)
    {
        var (ok, message, imported) = await _hub.ImportTuyaDevicesAsync(dto, User.GetUserId(), ct);
        if (!ok) return BadRequest(new { error = message });
        return Ok(new
        {
            ok = true,
            message,
            importedCount = imported.Count,
            devices = imported.Select(d => new { d.Id, d.Name, d.Protocol, d.EndpointAddress, d.RoomId, Status = d.Status.ToString(), d.IsOnline })
        });
    }

    // Export Excel (.xlsx) & CSV
    [HttpGet("reports/export/excel")]
    public async Task<IActionResult> ExportExcel(CancellationToken ct)
    {
        var bytes = await _analytics.ExportExcelReportAsync(ct);
        return File(bytes, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", $"SmartHome_Report_{DateTime.Now:yyyyMMdd_HHmm}.xlsx");
    }

    [HttpGet("reports/export/csv")]
    public async Task<IActionResult> ExportCsv([FromQuery] string section = "events", CancellationToken ct = default)
    {
        var bytes = await _analytics.ExportCsvReportAsync(section, ct);
        return File(bytes, "text/csv; charset=utf-8", $"SmartHome_{section}_{DateTime.Now:yyyyMMdd_HHmm}.csv");
    }

    // Backups & Restore
    [HttpGet("backup")]
    [Authorize(Roles = "Admin")]
    public IActionResult ListBackups() => Ok(_backups.ListBackups());

    [HttpPost("backup/create")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> CreateBackup(CancellationToken ct) =>
        Ok(await _backups.CreateBackupAsync(User.GetUserId(), ct));

    [HttpGet("backup/download/{fileName}")]
    [Authorize(Roles = "Admin")]
    public IActionResult DownloadBackup(string fileName)
    {
        var path = _backups.ResolveBackupPath(fileName);
        if (path == null) return NotFound(new { error = "Файл резервной копии не найден." });
        var mime = path.EndsWith(".json", StringComparison.OrdinalIgnoreCase) ? "application/json" : "application/sql";
        return PhysicalFile(path, mime, Path.GetFileName(path));
    }

    [HttpPost("backup/restore")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> RestoreBackup([FromBody] RestoreBackupDto dto, CancellationToken ct)
    {
        var (ok, message) = await _backups.RestoreFromJsonBackupAsync(dto.FileName, User.GetUserId(), ct);
        if (!ok) return BadRequest(new { error = message });
        return Ok(new { ok = true, message });
    }

    public record RestoreBackupDto(string FileName);
}
