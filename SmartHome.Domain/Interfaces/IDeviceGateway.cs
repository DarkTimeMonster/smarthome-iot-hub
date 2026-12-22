using SmartHome.Domain.Entities;

namespace SmartHome.Domain.Interfaces;

public record DeviceCommandResult(
    bool Success,
    string Message,
    bool DeviceOffline = false,
    int LatencyMs = 0,
    decimal? MeasuredPowerWatts = null,
    string? RawResponse = null,
    bool? ActualIsOn = null,
    decimal? MeasuredVoltageV = null,
    decimal? MeasuredCurrentMa = null,
    string? ResolvedSwitchCode = null);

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

public record TuyaCloudConfig(
    string Region,
    string ClientId,
    string ClientSecret,
    string? UserUid = null);

public record TuyaSharingSession(
    string UserCode,
    string Endpoint,
    string AccessToken,
    string RefreshToken,
    string Uid,
    DateTimeOffset ExpireAtUtc);

public record TuyaQrStartResult(
    bool Ok,
    string? QrToken,
    string? QrPayload,
    string Message);

public record TuyaQrPollResult(
    bool Ok,
    bool Confirmed,
    bool Pending,
    TuyaSharingSession? Session,
    string Message);

public record TuyaCloudDeviceDto(
    string DeviceId,
    string Name,
    string ProductName,
    string TuyaCategory,
    string SuggestedCategory,
    bool IsOnline,
    bool IsOn,
    string SwitchCode,
    decimal? PowerWatts,
    bool SupportsDimming,
    bool SupportsColor);

public interface ITuyaCloudClient
{
    bool IsReady { get; }
    void Configure(TuyaCloudConfig? config);
    TuyaCloudConfig? GetCurrentConfig();
    void ConfigureSharing(TuyaSharingSession? session, Func<TuyaSharingSession, Task>? onSessionRefreshed = null);
    TuyaSharingSession? GetSharingSession();
    Task<TuyaQrStartResult> StartQrLoginAsync(string userCode, CancellationToken ct = default);
    Task<TuyaQrPollResult> PollQrLoginAsync(string qrToken, string userCode, CancellationToken ct = default);
    Task<(bool Ok, string Message, List<TuyaCloudDeviceDto> Devices)> DiscoverDevicesAsync(TuyaCloudConfig? config = null, CancellationToken ct = default);
    Task<DeviceCommandResult> SendCommandAsync(string tuyaDeviceId, string switchCode, string command, IDictionary<string, object?>? parameters = null, TuyaCloudConfig? overrideConfig = null, CancellationToken ct = default);
    Task<DeviceCommandResult> GetDeviceStatusAsync(string tuyaDeviceId, TuyaCloudConfig? overrideConfig = null, CancellationToken ct = default);
    Task<(decimal? TodayKwh, decimal? TotalKwh)> GetDeviceEnergyStatsAsync(string tuyaDeviceId, int tzOffsetMinutes, TuyaCloudConfig? overrideConfig = null, CancellationToken ct = default);
}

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
