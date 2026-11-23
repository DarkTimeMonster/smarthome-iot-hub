using Microsoft.EntityFrameworkCore;
using SmartHome.Application.DTOs;
using SmartHome.Application.Security;
using SmartHome.DAL;
using SmartHome.Domain.Entities;
using SmartHome.Domain.Enums;

namespace SmartHome.Application.Services;

public class AuthService
{
    private readonly SmartHomeDbContext _db;
    private readonly EventAndNotificationService _events;

    public AuthService(SmartHomeDbContext db, EventAndNotificationService events)
    {
        _db = db;
        _events = events;
    }

    public async Task<(bool Ok, string? Error, User? User)> LoginAsync(string login, string password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(login) || string.IsNullOrWhiteSpace(password))
            return (false, "Введите логин и пароль.", null);

        var normalized = login.Trim().ToLowerInvariant();
        var user = await _db.Users.FirstOrDefaultAsync(u => u.Login.ToLower() == normalized, ct);
        if (user == null || !PasswordHasher.Verify(password, user.PasswordHash))
            return (false, "Неверный логин или пароль.", null);

        if (!user.IsActive)
            return (false, "Учетная запись заблокирована администратором.", null);

        user.LastLoginAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
            "Вход пользователя в систему",
            $"Пользователь {user.FullName} ({user.Role}) выполнил вход.",
            userId: user.Id, ct: ct);

        return (true, null, user);
    }

    public async Task<(bool Ok, string? Error, User? User)> RegisterAsync(RegisterRequest req, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(req.Login) || req.Login.Trim().Length < 3)
            return (false, "Логин должен содержать минимум 3 символа.", null);
        if (string.IsNullOrWhiteSpace(req.Password) || req.Password.Length < 6)
            return (false, "Пароль должен содержать минимум 6 символов.", null);
        if (string.IsNullOrWhiteSpace(req.FullName))
            return (false, "Укажите ФИО пользователя.", null);

        var normalized = req.Login.Trim().ToLowerInvariant();
        if (await _db.Users.AnyAsync(u => u.Login.ToLower() == normalized, ct))
            return (false, "Пользователь с таким логином уже существует.", null);

        var user = new User
        {
            Login = req.Login.Trim(),
            PasswordHash = PasswordHasher.Hash(req.Password),
            FullName = req.FullName.Trim(),
            Email = req.Email?.Trim() ?? string.Empty,
            Role = UserRole.FamilyMember,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow
        };

        _db.Users.Add(user);
        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
            "Регистрация нового пользователя",
            $"Зарегистрирован пользователь {user.FullName} (логин: {user.Login}).",
            userId: user.Id, ct: ct);

        return (true, null, user);
    }

    public async Task<(bool Ok, string? Error, User? User)> CreateUserByAdminAsync(CreateUserRequest req, long actorId, CancellationToken ct = default)
    {
        var normalized = req.Login.Trim().ToLowerInvariant();
        if (await _db.Users.AnyAsync(u => u.Login.ToLower() == normalized, ct))
            return (false, "Пользователь с таким логином уже существует.", null);

        var user = new User
        {
            Login = req.Login.Trim(),
            PasswordHash = PasswordHasher.Hash(req.Password),
            FullName = req.FullName.Trim(),
            Email = req.Email?.Trim() ?? string.Empty,
            Role = req.Role,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow
        };
        _db.Users.Add(user);
        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
            "Создание учетной записи",
            $"Создан пользователь {user.FullName} с ролью {user.Role}.",
            userId: actorId, ct: ct);

        return (true, null, user);
    }

    public async Task<(bool Ok, string? Error)> UpdateUserAsync(long id, UpdateUserRequest req, long actorId, CancellationToken ct = default)
    {
        var user = await _db.Users.FindAsync([id], ct);
        if (user == null) return (false, "Пользователь не найден.");

        user.FullName = req.FullName.Trim();
        user.Email = req.Email?.Trim() ?? string.Empty;
        user.Role = req.Role;
        user.IsActive = req.IsActive;
        if (!string.IsNullOrWhiteSpace(req.NewPassword) && req.NewPassword.Length >= 6)
            user.PasswordHash = PasswordHasher.Hash(req.NewPassword);

        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
            "Изменение учетной записи",
            $"Обновлены параметры пользователя {user.Login} (роль: {user.Role}, активен: {user.IsActive}).",
            userId: actorId, ct: ct);

        return (true, null);
    }

    public async Task<bool> DeleteUserAsync(long id, long actorId, CancellationToken ct = default)
    {
        if (id == actorId) return false;
        var user = await _db.Users.FindAsync([id], ct);
        if (user == null) return false;
        _db.Users.Remove(user);
        await _db.SaveChangesAsync(ct);
        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Warning,
            "Удаление пользователя",
            $"Удалена учетная запись {user.Login}.",
            userId: actorId, ct: ct);
        return true;
    }

    public async Task<List<User>> GetAllUsersAsync(CancellationToken ct = default) =>
        await _db.Users.Include(u => u.DevicePermissions).AsNoTracking().OrderBy(u => u.Id).ToListAsync(ct);

    public async Task<User?> GetByIdAsync(long id, CancellationToken ct = default) =>
        await _db.Users.Include(u => u.DevicePermissions).FirstOrDefaultAsync(u => u.Id == id, ct);

    public async Task SetDevicePermissionAsync(DevicePermissionUpdateRequest req, long actorId, CancellationToken ct = default)
    {
        var perm = await _db.UserDevicePermissions
            .FirstOrDefaultAsync(p => p.UserId == req.UserId && p.DeviceId == req.DeviceId, ct);
        if (perm == null)
        {
            perm = new UserDevicePermission
            {
                UserId = req.UserId,
                DeviceId = req.DeviceId,
                CanView = req.CanView,
                CanControl = req.CanControl
            };
            _db.UserDevicePermissions.Add(perm);
        }
        else
        {
            perm.CanView = req.CanView;
            perm.CanControl = req.CanControl;
        }
        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
            "Обновлены разрешения на устройство",
            $"Пользователю #{req.UserId} для устройства #{req.DeviceId} задано: просмотр={req.CanView}, управление={req.CanControl}.",
            userId: actorId, deviceId: req.DeviceId, ct: ct);
    }

    public async Task<bool> CanUserControlDeviceAsync(long userId, UserRole role, long deviceId, CancellationToken ct = default)
    {
        if (role == UserRole.Admin) return true;
        var perm = await _db.UserDevicePermissions
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == userId && p.DeviceId == deviceId, ct);
        return perm?.CanControl == true;
    }

    public async Task<bool> CanUserViewDeviceAsync(long userId, UserRole role, long deviceId, CancellationToken ct = default)
    {
        if (role == UserRole.Admin) return true;
        var perm = await _db.UserDevicePermissions
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.UserId == userId && p.DeviceId == deviceId, ct);
        if (perm != null) return perm.CanView;
        return true;
    }
}
