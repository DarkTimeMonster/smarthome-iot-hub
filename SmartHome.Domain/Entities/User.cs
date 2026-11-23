using SmartHome.Domain.Enums;

namespace SmartHome.Domain.Entities;

public class User
{
    public long Id { get; set; }
    public string Login { get; set; } = string.Empty;
    public string PasswordHash { get; set; } = string.Empty;
    public string FullName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public UserRole Role { get; set; } = UserRole.FamilyMember;
    public bool IsActive { get; set; } = true;
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastLoginAt { get; set; }

    public ICollection<UserDevicePermission> DevicePermissions { get; set; } = new List<UserDevicePermission>();
    public ICollection<SystemEvent> SystemEvents { get; set; } = new List<SystemEvent>();
}

public class UserDevicePermission
{
    public long Id { get; set; }
    public long UserId { get; set; }
    public long DeviceId { get; set; }
    public bool CanView { get; set; } = true;
    public bool CanControl { get; set; } = false;

    public User User { get; set; } = null!;
    public Device Device { get; set; } = null!;
}
