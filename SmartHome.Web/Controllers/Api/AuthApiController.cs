using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartHome.Application.DTOs;
using SmartHome.Application.Services;
using SmartHome.Domain.Entities;
using SmartHome.Web.Extensions;
using SmartHome.Web.Services;

namespace SmartHome.Web.Controllers.Api;

[ApiController]
[Route("api")]
public class AuthApiController : ControllerBase
{
    private readonly AuthService _auth;

    public AuthApiController(AuthService auth)
    {
        _auth = auth;
    }

    [HttpPost("auth/login")]
    [AllowAnonymous]
    public async Task<IActionResult> Login([FromBody] LoginRequest req, CancellationToken ct)
    {
        var (ok, error, user) = await _auth.LoginAsync(req.Login, req.Password, ct);
        if (!ok || user == null)
            return Unauthorized(new { error = error ?? "Неверный логин или пароль." });

        await SignInAsync(user);
        return Ok(MapUser(user));
    }

    [HttpPost("auth/register")]
    [AllowAnonymous]
    public async Task<IActionResult> Register([FromBody] RegisterRequest req, CancellationToken ct)
    {
        var (ok, error, user) = await _auth.RegisterAsync(req, ct);
        if (!ok || user == null)
            return BadRequest(new { error });

        await SignInAsync(user);
        return Ok(MapUser(user));
    }

    [HttpPost("auth/logout")]
    [Authorize]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Ok(new { ok = true });
    }

    [HttpGet("auth/me")]
    [Authorize]
    public async Task<IActionResult> Me(CancellationToken ct)
    {
        var u = await _auth.GetByIdAsync(User.GetUserId(), ct);
        if (u == null) return Unauthorized();
        var prefs = UserCookiePrefsHelper.Read(Request);
        return Ok(new
        {
            u.Id,
            u.Login,
            u.FullName,
            u.Email,
            Role = u.Role.ToString(),
            u.IsActive,
            u.CreatedAt,
            u.LastLoginAt,
            Preferences = prefs
        });
    }

    /// <summary>
    /// Stores lightweight UI & notification preferences in an HTTP Cookie (sh_prefs)
    /// instead of bloating PostgreSQL with per-user UI settings.
    /// </summary>
    [HttpGet("preferences")]
    [Authorize]
    public IActionResult GetPreferences() => Ok(UserCookiePrefsHelper.Read(Request));

    [HttpPut("preferences")]
    [Authorize]
    public IActionResult UpdatePreferences([FromBody] UserUiPrefs dto)
    {
        var current = UserCookiePrefsHelper.Read(Request);
        current.Theme = dto.Theme == "light" ? "light" : "dark";
        current.SidebarCollapsed = dto.SidebarCollapsed;
        current.CompactCards = dto.CompactCards;
        current.DefaultRoomId = dto.DefaultRoomId;
        current.EnergyPeriodHours = Math.Clamp(dto.EnergyPeriodHours, 24, 168);
        current.NotificationsEnabled = dto.NotificationsEnabled;
        current.SecurityAlertsOnly = dto.SecurityAlertsOnly;
        if (dto.LastNotifReadAt.HasValue) current.LastNotifReadAt = dto.LastNotifReadAt;

        UserCookiePrefsHelper.Write(Response, current);
        return Ok(current);
    }

    [HttpGet("users")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> GetUsers(CancellationToken ct)
    {
        var users = await _auth.GetAllUsersAsync(ct);
        return Ok(users.Select(MapUserWithPermissions));
    }

    [HttpPost("users")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> CreateUser([FromBody] CreateUserRequest req, CancellationToken ct)
    {
        var (ok, error, user) = await _auth.CreateUserByAdminAsync(req, User.GetUserId(), ct);
        if (!ok || user == null) return BadRequest(new { error });
        return Ok(MapUser(user));
    }

    [HttpPut("users/{id:long}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> UpdateUser(long id, [FromBody] UpdateUserRequest req, CancellationToken ct)
    {
        var (ok, error) = await _auth.UpdateUserAsync(id, req, User.GetUserId(), ct);
        if (!ok) return NotFound(new { error });
        return Ok(new { ok = true });
    }

    [HttpDelete("users/{id:long}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> DeleteUser(long id, CancellationToken ct)
    {
        var ok = await _auth.DeleteUserAsync(id, User.GetUserId(), ct);
        if (!ok) return BadRequest(new { error = "Невозможно удалить пользователя (возможно, это текущая учетная запись)." });
        return Ok(new { ok = true });
    }

    [HttpPut("users/permissions")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> SetPermission([FromBody] DevicePermissionUpdateRequest req, CancellationToken ct)
    {
        await _auth.SetDevicePermissionAsync(req, User.GetUserId(), ct);
        return Ok(new { ok = true });
    }

    private async Task SignInAsync(User user)
    {
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id.ToString()),
            new(ClaimTypes.Name, user.Login),
            new(ClaimTypes.Role, user.Role.ToString()),
            new("FullName", user.FullName),
            new(ClaimTypes.Email, user.Email ?? string.Empty)
        };
        var identity = new ClaimsIdentity(claims, CookieAuthenticationDefaults.AuthenticationScheme);
        await HttpContext.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity),
            new AuthenticationProperties { IsPersistent = true, ExpiresUtc = DateTimeOffset.UtcNow.AddDays(7) });
    }

    private static object MapUser(User u) => new
    {
        u.Id,
        u.Login,
        u.FullName,
        u.Email,
        Role = u.Role.ToString(),
        u.IsActive,
        u.CreatedAt,
        u.LastLoginAt
    };

    private static object MapUserWithPermissions(User u) => new
    {
        u.Id,
        u.Login,
        u.FullName,
        u.Email,
        Role = u.Role.ToString(),
        u.IsActive,
        u.CreatedAt,
        u.LastLoginAt,
        Permissions = u.DevicePermissions.Select(p => new { p.DeviceId, p.CanView, p.CanControl })
    };
}
