using Microsoft.AspNetCore.SignalR;
using SmartHome.Domain.Interfaces;
using SmartHome.Web.Hubs;

namespace SmartHome.Web.Services;

public class SignalRRealtimeNotifier : IRealtimeNotifier
{
    private readonly IHubContext<SmartHomeHub> _hub;

    public SignalRRealtimeNotifier(IHubContext<SmartHomeHub> hub)
    {
        _hub = hub;
    }

    public Task NotifyDeviceUpdatedAsync(object payload, CancellationToken ct = default) =>
        _hub.Clients.All.SendAsync("DeviceUpdated", payload, ct);

    public Task NotifySensorUpdatedAsync(object payload, CancellationToken ct = default) =>
        _hub.Clients.All.SendAsync("SensorUpdated", payload, ct);

    public Task NotifySecurityUpdatedAsync(object payload, CancellationToken ct = default) =>
        _hub.Clients.All.SendAsync("SecurityUpdated", payload, ct);

    public Task NotifyScenarioTraceAsync(object payload, CancellationToken ct = default) =>
        _hub.Clients.All.SendAsync("ScenarioTrace", payload, ct);

    public Task NotifyEventCreatedAsync(object payload, CancellationToken ct = default) =>
        _hub.Clients.All.SendAsync("EventCreated", payload, ct);
}
