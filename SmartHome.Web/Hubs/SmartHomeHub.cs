using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;

namespace SmartHome.Web.Hubs;

[Authorize]
public class SmartHomeHub : Hub
{
    public override async Task OnConnectedAsync()
    {
        await Clients.Caller.SendAsync("HubConnected", new
        {
            ConnectionId = Context.ConnectionId,
            ConnectedAt = DateTimeOffset.UtcNow
        });
        await base.OnConnectedAsync();
    }
}
