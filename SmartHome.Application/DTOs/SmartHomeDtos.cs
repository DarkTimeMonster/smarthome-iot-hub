using SmartHome.Domain.Enums;
using SmartHome.Domain.Interfaces;

namespace SmartHome.Application.DTOs;

public record LoginRequest(string Login, string Password);
public record RegisterRequest(string Login, string Password, string FullName, string Email);
public record CreateUserRequest(string Login, string Password, string FullName, string Email, UserRole Role);
public record UpdateUserRequest(string FullName, string Email, UserRole Role, bool IsActive, string? NewPassword = null);
public record DevicePermissionUpdateRequest(long UserId, long DeviceId, bool CanView, bool CanControl);

public record RoomCreateDto(string Name, int Floor = 1, string Description = "", string Icon = "home");

public record DeviceCreateUpdateDto(
    string Name,
    long RoomId,
    DeviceCategory Category,
    bool SupportsDimming = false,
    bool SupportsColor = false,
    decimal RatedPowerWatts = 20m,
    string Protocol = "HttpWebhook",
    string EndpointAddress = "",
    string SettingsJson = "{}");

public record DeviceCommandDto(
    string Command,
    int? Brightness = null,
    int? ColorTemperature = null,
    string? ColorHex = null,
    decimal? TargetTemperature = null,
    ClimateMode? ClimateMode = null,
    bool? IsLocked = null,
    bool? AutoClimateEnabled = null);

public record LightGroupCreateDto(string Name, string Description, List<long> DeviceIds);
public record LightGroupControlDto(bool IsOn, int? Brightness = null, int? ColorTemperature = null);

public record SensorCreateUpdateDto(
    string Name,
    long RoomId,
    SensorType Type,
    string Unit,
    decimal? MinThreshold,
    decimal? MaxThreshold,
    bool IsSecuritySensor,
    string SourceProtocol = "Webhook",
    string SourceAddress = "",
    string? JsonPath = null,
    int PollIntervalSeconds = 60);

public record TelemetryIngestDto(string? ApiKey, long? SensorId, decimal Value, bool TriggerScenarios = true);

public record SecurityArmDto(bool IsArmed, string Mode);

public record ScenarioSaveDto(
    long? Id,
    string Name,
    string Description,
    ScenarioTriggerType TriggerType,
    string? ScheduleTime,
    bool IsEnabled,
    string FlowGraphJson);

public record HubSettingsUpdateDto(
    bool MqttEnabled,
    string MqttHost,
    int MqttPort,
    string? MqttUsername,
    string? MqttPassword,
    bool MqttUseTls,
    int ReadingsRetentionDays,
    int EventsRetentionDays,
    int EnergyRetentionDays);

public record TableStorageStatDto(string TableName, string Purpose, long RowCount, long SizeBytes);
public record PurgeResultDto(int DeletedReadings, int DeletedEnergyMetrics, int DeletedEvents);

// Node-RED Flow Graph DTOs
public class FlowGraphDto
{
    public List<FlowNodeDto> Nodes { get; set; } = new();
    public List<FlowEdgeDto> Edges { get; set; } = new();
}

public class FlowNodeDto
{
    public string Id { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Label { get; set; } = string.Empty;
    public double X { get; set; }
    public double Y { get; set; }
    public Dictionary<string, object?> Config { get; set; } = new();
}

public class FlowEdgeDto
{
    public string Id { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public string SourcePort { get; set; } = "out";
    public string Target { get; set; } = string.Empty;
}

public record FlowStepTraceDto(
    string NodeId,
    string NodeType,
    string Label,
    string Status,
    string Message,
    long DurationMs,
    List<string> ActivatedEdgeIds);

public record FlowExecutionResultDto(
    long ScenarioId,
    string ScenarioName,
    bool Success,
    string Summary,
    DateTimeOffset ExecutedAt,
    List<FlowStepTraceDto> Steps);

public record EventFilterDto(
    EventType? EventType = null,
    EventSeverity? Severity = null,
    long? DeviceId = null,
    DateTimeOffset? From = null,
    DateTimeOffset? To = null,
    string? Search = null,
    int Limit = 100);

public record EnergySummaryDto(
    decimal CurrentTotalWatts,
    decimal TotalKwh24h,
    decimal EstimatedDailyCostRub,
    List<EnergyByEntityDto> ByDevice,
    List<EnergyByEntityDto> ByRoom,
    List<EnergyTimePointDto> HourlyDynamics,
    List<string> Recommendations,
    decimal TariffPerKwh = 1.40m,
    string CurrencyLabel = "руб. ПМР",
    string Period = "day",
    string PeriodLabel = "За последние 24 часа",
    decimal MonthlyForecastCostRub = 0m);

public record EnergyByEntityDto(long Id, string Name, decimal PowerWatts, decimal TotalKwh, decimal SharePercent, decimal? VoltageV = null, decimal? CurrentMa = null, decimal? TotalAllTimeKwh = null);
public record EnergyTimePointDto(string Label, decimal TotalWatts, decimal TotalKwh);

public record DashboardSummaryDto(
    int TotalDevices,
    int OnlineDevices,
    int ActiveDevices,
    int OfflineDevices,
    int TotalSensors,
    int ActiveScenarios,
    decimal CurrentWatts,
    decimal? AvgTemperature,
    decimal? AvgHumidity,
    bool SecurityArmed,
    string SecurityMode,
    int UnreadNotifications);

public record BackupInfoDto(string FileName, string Format, long SizeBytes, DateTimeOffset CreatedAt);

public record TuyaConnectRequestDto(string? Region = null, string? ClientId = null, string? ClientSecret = null, string? UserUid = null);
public record TuyaImportRequestDto(long RoomId, List<TuyaCloudDeviceDto> Devices);
public record TuyaQrStartRequestDto(string UserCode);
public record TuyaQrPollRequestDto(string QrToken, string UserCode);
public record TuyaSettingsViewDto(
    bool Enabled,
    bool IsConfigured,
    bool ConfiguredByEnv,
    string Region,
    string ClientId,
    bool HasClientSecret,
    string? UserUid,
    bool SharingConnected = false,
    string? SharingUserCode = null,
    string? SharingEndpoint = null,
    string AuthMode = "none");
