using System.Security.Claims;
using SmartHome.Domain.Enums;

namespace SmartHome.Web.Extensions;

public static class ClaimsPrincipalExtensions
{
    public static long GetUserId(this ClaimsPrincipal user)
    {
        var raw = user.FindFirstValue(ClaimTypes.NameIdentifier);
        return long.TryParse(raw, out var id) ? id : 0;
    }

    public static UserRole GetUserRole(this ClaimsPrincipal user)
    {
        var raw = user.FindFirstValue(ClaimTypes.Role);
        return Enum.TryParse<UserRole>(raw, true, out var role) ? role : UserRole.FamilyMember;
    }

    public static string GetFullName(this ClaimsPrincipal user) =>
        user.FindFirstValue("FullName") ?? user.Identity?.Name ?? "Пользователь";

    public static bool IsAdmin(this ClaimsPrincipal user) =>
        user.GetUserRole() == UserRole.Admin;

    public static bool IsAdminOrOwner(this ClaimsPrincipal user) => user.IsAdmin();
}
