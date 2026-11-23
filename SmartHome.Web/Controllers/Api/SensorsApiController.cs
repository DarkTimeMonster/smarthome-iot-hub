using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartHome.Application.DTOs;
using SmartHome.Application.Services;
using SmartHome.Domain.Enums;
using SmartHome.Domain.Interfaces;
using SmartHome.Web.Extensions;

namespace SmartHome.Web.Controllers.Api;

[ApiController]
[Authorize]
[Route("api")]
public class SensorsApiController : ControllerBase
{
    private readonly SensorService _sensors;
    private readonly IDeviceGateway _gateway;

    public SensorsApiController(SensorService sensors, IDeviceGateway gateway)
    {
        _sensors = sensors;
        _gateway = gateway;
    }

    [HttpGet("sensors")]
    public async Task<IActionResult> GetSensors(
        [FromQuery] long? roomId = null,
        [FromQuery] SensorType? type = null,
        CancellationToken ct = default)
    {
        var isAdmin = User.IsAdminOrOwner();
        var list = await _sensors.GetSensorsAsync(roomId, type, ct);
        return Ok(list.Select(s => new
        {
            s.Id,
            s.RoomId,
            RoomName = s.Room?.Name ?? "",
            s.Name,
            Type = s.Type.ToString(),
            s.Unit,
            s.CurrentValue,
            s.MinThreshold,
            s.MaxThreshold,
            s.IsOnline,
            s.IsTriggered,
            s.IsSecuritySensor,
            s.SourceProtocol,
            s.SourceAddress,
            s.JsonPath,
            s.PollIntervalSeconds,
            ApiKey = isAdmin ? s.ApiKey : null,
            s.LastUpdatedAt
        }));
    }

    [HttpGet("sensors/{id:long}/history")]
    public async Task<IActionResult> GetHistory(long id, [FromQuery] int hours = 24, CancellationToken ct = default)
    {
        var history = await _sensors.GetReadingsHistoryAsync(id, hours, ct);
        return Ok(history.Select(r => new
        {
            r.Id,
            r.SensorId,
            r.Value,
            r.RecordedAt,
            Label = r.RecordedAt.ToLocalTime().ToString("HH:mm")
        }));
    }

    [HttpPost("sensors")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> CreateSensor([FromBody] SensorCreateUpdateDto dto, CancellationToken ct)
    {
        var created = await _sensors.CreateSensorAsync(dto, User.GetUserId(), ct);
        return Ok(created);
    }

    [HttpPut("sensors/{id:long}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> UpdateSensor(long id, [FromBody] SensorCreateUpdateDto dto, CancellationToken ct)
    {
        var updated = await _sensors.UpdateSensorAsync(id, dto, User.GetUserId(), ct);
        if (updated == null) return NotFound(new { error = "Датчик не найден." });
        return Ok(updated);
    }

    [HttpDelete("sensors/{id:long}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> DeleteSensor(long id, CancellationToken ct)
    {
        var ok = await _sensors.DeleteSensorAsync(id, User.GetUserId(), ct);
        if (!ok) return NotFound(new { error = "Датчик не найден." });
        return Ok(new { ok = true });
    }

    /// <summary>
    /// Live probe for HttpPoll sensors before saving (tests real HTTP JSON endpoint + JsonPath extraction).
    /// </summary>
    [HttpPost("sensors/test-http")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> TestHttpSensor([FromBody] HttpSensorProbeDto dto, CancellationToken ct)
    {
        var (ok, val, msg) = await _gateway.PollHttpSensorAsync(dto.Url, dto.JsonPath, dto.AuthHeader, ct);
        return Ok(new { ok, value = val, message = msg });
    }

    /// <summary>
    /// Immediately polls a configured real HttpPoll sensor and persists the fresh reading.
    /// </summary>
    [HttpPost("sensors/{id:long}/poll")]
    public async Task<IActionResult> PollNow(long id, CancellationToken ct)
    {
        var (ok, message, sensor) = await _sensors.PollHttpSensorNowAsync(id, ct);
        if (sensor == null) return NotFound(new { error = message });
        return Ok(new { ok, message, value = sensor.CurrentValue, isOnline = sensor.IsOnline, lastUpdatedAt = sensor.LastUpdatedAt });
    }

    /// <summary>
    /// Real IoT Hardware Webhook Ingestion Endpoint for ESP32 / Arduino / Raspberry Pi / Shelly / Python scripts.
    /// Authenticate either with per-sensor secret header 'X-Sensor-Key' (or JSON 'apiKey') OR logged-in Admin/Owner session.
    /// </summary>
    [HttpPost("ingest/telemetry")]
    [AllowAnonymous]
    public async Task<IActionResult> IngestTelemetry([FromBody] TelemetryIngestDto input, CancellationToken ct)
    {
        var headerKey = Request.Headers["X-Sensor-Key"].FirstOrDefault();
        var key = !string.IsNullOrWhiteSpace(headerKey) ? headerKey : input.ApiKey;

        if (!string.IsNullOrWhiteSpace(key))
        {
            var (sensor, exceeded, flows) = await _sensors.RecordReadingByApiKeyAsync(key, input.Value, input.TriggerScenarios, ct);
            if (sensor == null)
                return Unauthorized(new { error = "Неверный API-ключ датчика (X-Sensor-Key)." });

            return Ok(new
            {
                ok = true,
                sensorId = sensor.Id,
                sensorName = sensor.Name,
                value = sensor.CurrentValue,
                unit = sensor.Unit,
                thresholdExceeded = exceeded,
                triggeredScenarios = flows.Count
            });
        }

        // Fallback for authenticated Admin/Owner calling by SensorId
        if (User.Identity?.IsAuthenticated == true && User.IsAdminOrOwner() && input.SensorId.HasValue)
        {
            var (sensor, exceeded, flows) = await _sensors.RecordReadingAsync(input.SensorId.Value, input.Value, input.TriggerScenarios, ct);
            if (sensor == null) return NotFound(new { error = "Датчик не найден." });
            return Ok(new
            {
                ok = true,
                sensorId = sensor.Id,
                sensorName = sensor.Name,
                value = sensor.CurrentValue,
                unit = sensor.Unit,
                thresholdExceeded = exceeded,
                triggeredScenarios = flows.Count
            });
        }

        return Unauthorized(new { error = "Передайте заголовок X-Sensor-Key или поле apiKey датчика." });
    }

    public record HttpSensorProbeDto(string Url, string? JsonPath = null, string? AuthHeader = null);
}
