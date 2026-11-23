using Microsoft.EntityFrameworkCore;
using SmartHome.DAL;
using SmartHome.Domain.Entities;
using SmartHome.Domain.Enums;
using SmartHome.Domain.Interfaces;

namespace SmartHome.Application.Services;

/// <summary>
/// Lean event & alert service: writes a single row to system_events (zero per-user duplicate rows).
/// Unread state and notification filter preferences live in the user's browser HTTP Cookie!
/// </summary>
public class EventAndNotificationService
{
    private readonly SmartHomeDbContext _db;
    private readonly IRealtimeNotifier _realtime;

    public EventAndNotificationService(SmartHomeDbContext db, IRealtimeNotifier realtime)
    {
        _db = db;
        _realtime = realtime;
    }

    public async Task<SystemEvent> LogEventAsync(
        EventType eventType,
        EventSeverity severity,
        string title,
        string message,
        long? userId = null,
        long? deviceId = null,
        long? sensorId = null,
        long? scenarioId = null,
        bool createNotifications = false,
        CancellationToken ct = default)
    {
        var ev = new SystemEvent
        {
            UserId = userId,
            DeviceId = deviceId,
            SensorId = sensorId,
            ScenarioId = scenarioId,
            EventType = eventType,
            Severity = severity,
            IsAlert = createNotifications || severity == EventSeverity.Critical,
            Title = title,
            Message = message,
            CreatedAt = DateTimeOffset.UtcNow
        };

        _db.SystemEvents.Add(ev);
        await _db.SaveChangesAsync(ct);

        await _realtime.NotifyEventCreatedAsync(new
        {
            ev.Id,
            EventType = ev.EventType.ToString(),
            Severity = ev.Severity.ToString(),
            ev.IsAlert,
            ev.Title,
            ev.Message,
            ev.DeviceId,
            ev.SensorId,
            ev.ScenarioId,
            ev.CreatedAt,
            Notified = ev.IsAlert
        }, ct);

        return ev;
    }

    public async Task<List<SystemEvent>> GetEventsAsync(DTOs.EventFilterDto filter, CancellationToken ct = default)
    {
        var q = _db.SystemEvents
            .Include(e => e.Device)
            .Include(e => e.Sensor)
            .Include(e => e.User)
            .Include(e => e.Scenario)
            .AsNoTracking()
            .AsQueryable();

        if (filter.EventType.HasValue) q = q.Where(e => e.EventType == filter.EventType.Value);
        if (filter.Severity.HasValue) q = q.Where(e => e.Severity == filter.Severity.Value);
        if (filter.DeviceId.HasValue) q = q.Where(e => e.DeviceId == filter.DeviceId.Value);
        if (filter.From.HasValue) q = q.Where(e => e.CreatedAt >= filter.From.Value);
        if (filter.To.HasValue) q = q.Where(e => e.CreatedAt <= filter.To.Value);
        if (!string.IsNullOrWhiteSpace(filter.Search))
        {
            var s = filter.Search.Trim().ToLower();
            q = q.Where(e => e.Title.ToLower().Contains(s) || e.Message.ToLower().Contains(s));
        }

        return await q.OrderByDescending(e => e.CreatedAt).Take(Math.Clamp(filter.Limit, 1, 500)).ToListAsync(ct);
    }

    /// <summary>
    /// Queries alert events directly from system_events using the user's cookie-stored LastReadAt & SecurityOnly prefs.
    /// </summary>
    public async Task<(int UnreadCount, List<SystemEvent> Items)> GetAlertsAsync(
        UserRole role,
        DateTimeOffset? lastReadAt,
        bool securityAlertsOnly,
        CancellationToken ct = default)
    {
        var q = _db.SystemEvents.AsNoTracking().Where(e => e.IsAlert);

        if (securityAlertsOnly)
            q = q.Where(e => e.EventType == EventType.SecurityAlert || e.Severity == EventSeverity.Critical);

        var items = await q.OrderByDescending(e => e.CreatedAt).Take(30).ToListAsync(ct);
        var unread = lastReadAt.HasValue
            ? items.Count(e => e.CreatedAt > lastReadAt.Value)
            : items.Count;

        return (unread, items);
    }
}
