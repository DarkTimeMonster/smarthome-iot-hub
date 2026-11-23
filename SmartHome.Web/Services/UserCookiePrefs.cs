using System.Text.Json;

namespace SmartHome.Web.Services;

/// <summary>
/// Lightweight user UI & notification preferences stored in an HTTP Cookie ("sh_prefs")
/// instead of cluttering PostgreSQL tables with per-user UI settings and read flags.
/// </summary>
public class UserUiPrefs
{
    public string Theme { get; set; } = "dark";
    public bool SidebarCollapsed { get; set; } = false;
    public bool CompactCards { get; set; } = false;
    public long? DefaultRoomId { get; set; }
    public int EnergyPeriodHours { get; set; } = 24;
    public bool NotificationsEnabled { get; set; } = true;
    public bool SecurityAlertsOnly { get; set; } = false;
    public DateTimeOffset? LastNotifReadAt { get; set; }
}

public static class UserCookiePrefsHelper
{
    public const string CookieName = "sh_prefs";

    private static readonly JsonSerializerOptions Opts = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    public static UserUiPrefs Read(HttpRequest request)
    {
        if (request.Cookies.TryGetValue(CookieName, out var raw) && !string.IsNullOrWhiteSpace(raw))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<UserUiPrefs>(raw, Opts);
                if (parsed != null)
                {
                    if (parsed.Theme != "light" && parsed.Theme != "dark") parsed.Theme = "dark";
                    return parsed;
                }
            }
            catch { }
        }
        return new UserUiPrefs();
    }

    public static void Write(HttpResponse response, UserUiPrefs prefs)
    {
        var json = JsonSerializer.Serialize(prefs, Opts);
        response.Cookies.Append(CookieName, json, new CookieOptions
        {
            HttpOnly = false, // readable by both Razor SSR and client JS
            SameSite = SameSiteMode.Lax,
            Expires = DateTimeOffset.UtcNow.AddDays(365),
            IsEssential = true,
            Path = "/"
        });
    }
}
