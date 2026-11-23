using SmartHome.Domain.Entities;

namespace SmartHome.Domain.Interfaces;

public record DeviceCommandResult(
    bool Success,
    string Message,
    bool DeviceOffline = false,
    int LatencyMs = 0,
    decimal? MeasuredPowerWatts = null,
    string? RawResponse = null);

public record DeviceConnectionProbe(
    string Protocol,
    string EndpointAddress,
    string SettingsJson = "{}");

public record DiscoveredHostDto(
    string IpAddress,
    string HostName,
    List<int> OpenPorts,
    string SuggestedProtocol,
    string SuggestedEndpoint,
    string DetectedHint,
    int LatencyMs,
    string DiscoverySource = "LAN",
    string SuggestedCategory = "Appliance");

public record MqttStatusDto(
    bool Enabled,
    bool Connected,
    string Broker,
    int SubscribedTopicsCount,
    string? LastError,
    DateTimeOffset? LastMessageAt);

public interface IDeviceGateway
{
    Task<DeviceCommandResult> SendCommandAsync(
        Device device,
        string command,
        IDictionary<string, object?>? parameters = null,
        CancellationToken ct = default);

    Task<DeviceCommandResult> TestConnectionAsync(
        DeviceConnectionProbe probe,
        CancellationToken ct = default);

    Task<(bool Ok, decimal? Value, string Message)> PollHttpSensorAsync(
        string url,
        string? jsonPath,
        string? authHeader = null,
        CancellationToken ct = default);

    Task<List<DiscoveredHostDto>> DiscoverLanHostsAsync(
        string? subnetPrefix = null,
        int startHost = 1,
        int endHost = 64,
        CancellationToken ct = default);
}

public interface IMqttHubManager
{
    MqttStatusDto GetStatus();
    Task ConfigureAndConnectAsync(HubSettings settings, IEnumerable<string> topics, CancellationToken ct = default);
    Task PublishAsync(string topic, string payload, CancellationToken ct = default);
    Task ResubscribeTopicsAsync(IEnumerable<string> topics, CancellationToken ct = default);
    event Func<string, string, Task>? MessageReceived;
}

public interface IRealtimeNotifier
{
    Task NotifyDeviceUpdatedAsync(object payload, CancellationToken ct = default);
    Task NotifySensorUpdatedAsync(object payload, CancellationToken ct = default);
    Task NotifySecurityUpdatedAsync(object payload, CancellationToken ct = default);
    Task NotifyScenarioTraceAsync(object payload, CancellationToken ct = default);
    Task NotifyEventCreatedAsync(object payload, CancellationToken ct = default);
}
