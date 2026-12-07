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
public class DevicesApiController : ControllerBase
{
    private readonly DeviceService _devices;
    private readonly AuthService _auth;
    private readonly IDeviceGateway _gateway;

    public DevicesApiController(DeviceService devices, AuthService auth, IDeviceGateway gateway)
    {
        _devices = devices;
        _auth = auth;
        _gateway = gateway;
    }

    // --- Rooms / Areas CRUD ---
    [HttpGet("rooms")]
    public async Task<IActionResult> GetRooms(CancellationToken ct)
    {
        var rooms = await _devices.GetRoomsAsync(ct);
        return Ok(rooms.Select(r => new { r.Id, r.Name, r.Floor, r.Description, r.Icon }));
    }

    [HttpPost("rooms")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> CreateRoom([FromBody] RoomCreateDto dto, CancellationToken ct)
    {
        var created = await _devices.CreateRoomAsync(dto, User.GetUserId(), ct);
        return Ok(created);
    }

    [HttpDelete("rooms/{id:long}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> DeleteRoom(long id, CancellationToken ct)
    {
        var (ok, error) = await _devices.DeleteRoomAsync(id, User.GetUserId(), ct);
        if (!ok) return BadRequest(new { error });
        return Ok(new { ok = true });
    }

    // --- Real Device Discovery & Live Connectivity Probe ---
    [HttpPost("devices/test-connection")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> TestConnection([FromBody] DeviceConnectionProbe probe, CancellationToken ct)
    {
        var res = await _gateway.TestConnectionAsync(probe, ct);
        return Ok(res);
    }

    [HttpGet("devices/discover")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> DiscoverLan(
        [FromQuery] string? subnet = null,
        [FromQuery] int start = 1,
        [FromQuery] int end = 64,
        CancellationToken ct = default)
    {
        var hosts = await _gateway.DiscoverLanHostsAsync(subnet, start, end, ct);
        return Ok(hosts);
    }

    // --- Devices CRUD & Real Commands ---
    [HttpGet("devices")]
    public async Task<IActionResult> GetDevices(
        [FromQuery] long? roomId = null,
        [FromQuery] DeviceCategory? category = null,
        [FromQuery] string? search = null,
        [FromQuery] bool sync = false,
        CancellationToken ct = default)
    {
        if (sync)
            await _devices.SyncTuyaDevicesLiveAsync(force: false, ct);

        var uid = User.GetUserId();
        var role = User.GetUserRole();
        var all = await _devices.GetDevicesAsync(roomId, category, search, ct);

        var result = new List<object>();
        foreach (var d in all)
        {
            if (!await _auth.CanUserViewDeviceAsync(uid, role, d.Id, ct))
                continue;
            var canControl = await _auth.CanUserControlDeviceAsync(uid, role, d.Id, ct);
            result.Add(new
            {
                d.Id,
                d.RoomId,
                RoomName = d.Room?.Name ?? "",
                d.Name,
                Category = d.Category.ToString(),
                Status = d.Status.ToString(),
                d.IsOnline,
                d.Brightness,
                d.ColorTemperature,
                d.ColorHex,
                d.SupportsDimming,
                d.SupportsColor,
                d.TargetTemperature,
                ClimateMode = d.ClimateMode?.ToString(),
                d.AutoClimateEnabled,
                d.IsLocked,
                d.RatedPowerWatts,
                d.CurrentPowerWatts,
                d.Protocol,
                d.EndpointAddress,
                d.SettingsJson,
                d.LastSeenAt,
                CanControl = canControl
            });
        }
        return Ok(result);
    }

    [HttpGet("devices/{id:long}")]
    public async Task<IActionResult> GetDevice(long id, CancellationToken ct)
    {
        var d = await _devices.GetByIdAsync(id, ct);
        if (d == null) return NotFound(new { error = "Устройство не найдено." });
        if (!await _auth.CanUserViewDeviceAsync(User.GetUserId(), User.GetUserRole(), id, ct))
            return Forbid();
        var canControl = await _auth.CanUserControlDeviceAsync(User.GetUserId(), User.GetUserRole(), id, ct);
        return Ok(new
        {
            d.Id,
            d.RoomId,
            RoomName = d.Room?.Name ?? "",
            d.Name,
            Category = d.Category.ToString(),
            Status = d.Status.ToString(),
            d.IsOnline,
            d.Brightness,
            d.ColorTemperature,
            d.ColorHex,
            d.SupportsDimming,
            d.SupportsColor,
            d.TargetTemperature,
            ClimateMode = d.ClimateMode?.ToString(),
            d.AutoClimateEnabled,
            d.IsLocked,
            d.RatedPowerWatts,
            d.CurrentPowerWatts,
            d.Protocol,
            d.EndpointAddress,
            d.SettingsJson,
            d.LastSeenAt,
            CanControl = canControl
        });
    }

    [HttpPost("devices")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> CreateDevice([FromBody] DeviceCreateUpdateDto dto, CancellationToken ct)
    {
        var created = await _devices.CreateDeviceAsync(dto, User.GetUserId(), ct);
        return Ok(created);
    }

    [HttpPut("devices/{id:long}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> UpdateDevice(long id, [FromBody] DeviceCreateUpdateDto dto, CancellationToken ct)
    {
        var updated = await _devices.UpdateDeviceAsync(id, dto, User.GetUserId(), ct);
        if (updated == null) return NotFound(new { error = "Устройство не найдено." });
        return Ok(updated);
    }

    [HttpDelete("devices/{id:long}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> DeleteDevice(long id, CancellationToken ct)
    {
        var ok = await _devices.DeleteDeviceAsync(id, User.GetUserId(), ct);
        if (!ok) return NotFound(new { error = "Устройство не найдено." });
        return Ok(new { ok = true });
    }

    [HttpPost("devices/sync")]
    public async Task<IActionResult> SyncDevices(CancellationToken ct)
    {
        var updated = await _devices.SyncTuyaDevicesLiveAsync(force: true, ct);
        return Ok(new { ok = true, updatedCount = updated });
    }

    [HttpPost("devices/{id:long}/ping")]
    public async Task<IActionResult> PingDevice(long id, CancellationToken ct)
    {
        var (ok, message, device, raw) = await _devices.PingDeviceAsync(id, ct);
        if (device == null) return NotFound(new { error = message });
        return Ok(new { ok, message, isOnline = device.IsOnline, status = device.Status.ToString(), currentPowerWatts = device.CurrentPowerWatts, rawResponse = raw });
    }

    [HttpPost("devices/{id:long}/command")]
    public async Task<IActionResult> SendCommand(long id, [FromBody] DeviceCommandDto cmd, CancellationToken ct)
    {
        var uid = User.GetUserId();
        var role = User.GetUserRole();
        if (!await _auth.CanUserControlDeviceAsync(uid, role, id, ct))
            return StatusCode(StatusCodes.Status403Forbidden, new { error = "Недостаточно прав для управления этим устройством." });

        var (ok, message, device) = await _devices.ExecuteCommandAsync(id, cmd, actorUserId: uid, ct: ct);
        if (!ok)
        {
            var code = device == null ? StatusCodes.Status404NotFound
                : (!device.IsOnline ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status400BadRequest);
            return StatusCode(code, new { ok = false, error = message, device });
        }
        return Ok(new { ok = true, message, device });
    }

    // Light Groups
    [HttpGet("light-groups")]
    public async Task<IActionResult> GetLightGroups(CancellationToken ct) =>
        Ok(await _devices.GetLightGroupsAsync(ct));

    [HttpPost("light-groups")]
    [Authorize]
    public async Task<IActionResult> CreateLightGroup([FromBody] LightGroupCreateDto dto, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(dto.Name))
            return BadRequest(new { error = "Укажите название группы освещения." });
        return Ok(await _devices.CreateLightGroupAsync(dto, ct));
    }

    [HttpDelete("light-groups/{id:long}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> DeleteLightGroup(long id, CancellationToken ct)
    {
        var ok = await _devices.DeleteLightGroupAsync(id, ct);
        if (!ok) return NotFound();
        return Ok(new { ok = true });
    }

    [HttpPost("light-groups/{id:long}/control")]
    [Authorize]
    public async Task<IActionResult> ControlLightGroup(long id, [FromBody] LightGroupControlDto dto, CancellationToken ct)
    {
        var g = await _devices.ControlLightGroupAsync(id, dto, User.GetUserId(), ct);
        if (g == null) return NotFound(new { error = "Группа не найдена." });
        return Ok(g);
    }

    // Security state
    [HttpGet("security")]
    public async Task<IActionResult> GetSecurity(CancellationToken ct) =>
        Ok(await _devices.GetSecurityStateAsync(ct));

    [HttpPost("security/arm")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> ArmSecurity([FromBody] SecurityArmDto dto, CancellationToken ct) =>
        Ok(await _devices.SetSecurityStateAsync(dto.IsArmed, dto.Mode, User.GetFullName(), User.GetUserId(), ct: ct));
}
