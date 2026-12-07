using Microsoft.EntityFrameworkCore;
using SmartHome.Application.Services;
using SmartHome.DAL;
using SmartHome.DeviceGateway;
using SmartHome.Domain.Enums;
using SmartHome.Domain.Interfaces;

namespace SmartHome.Web.Services;

/// <summary>
/// Real production IoT Hub background worker:
/// 1. Connects to configured real MQTT broker and routes incoming topic messages to SensorService.
/// 2. Polls real HttpPoll sensors on their configured intervals.
/// 3. Executes scheduled HH:mm Node-RED scenarios.
/// 4. Periodically purges expired telemetry/events according to Recorder retention settings.
/// Zero fake/simulated sensor drift or dummy telemetry!
/// </summary>
public class RealIoTHubBackgroundService : BackgroundService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IMqttHubManager _mqtt;
    private readonly IConfiguration _config;
    private readonly ILogger<RealIoTHubBackgroundService> _logger;
    private readonly Dictionary<long, DateTimeOffset> _lastPolled = new();
    private string _lastScheduleMinute = string.Empty;
    private DateOnly _lastPurgeDate = DateOnly.MinValue;

    public RealIoTHubBackgroundService(
        IServiceScopeFactory scopeFactory,
        IMqttHubManager mqtt,
        IConfiguration config,
        ILogger<RealIoTHubBackgroundService> logger)
    {
        _scopeFactory = scopeFactory;
        _mqtt = mqtt;
        _config = config;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_config.GetValue<bool>("SmartHome:DisableBackgroundWorkers"))
        {
            _logger.LogInformation("Background IoT hub worker is disabled by configuration.");
            return;
        }

        _mqtt.MessageReceived += OnMqttMessageReceivedAsync;

        await Task.Delay(TimeSpan.FromSeconds(3), stoppingToken);

        // Initial MQTT broker connection if enabled in HubSettings
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
            var hubSvc = scope.ServiceProvider.GetRequiredService<StorageAndHubService>();
            await hubSvc.ConfigureTuyaFromDbAsync(stoppingToken);
            var settings = await hubSvc.GetSettingsAsync(stoppingToken);
            if (settings.MqttEnabled)
            {
                var topics = await db.Sensors.AsNoTracking()
                    .Where(s => s.SourceProtocol == "MQTT" && s.SourceAddress != "")
                    .Select(s => s.SourceAddress).Distinct().ToListAsync(stoppingToken);
                await _mqtt.ConfigureAndConnectAsync(settings, topics, stoppingToken);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Initial MQTT startup connection attempt failed.");
        }

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RunTickAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error in RealIoTHubBackgroundService tick.");
            }

            await Task.Delay(TimeSpan.FromSeconds(10), stoppingToken);
        }

        _mqtt.MessageReceived -= OnMqttMessageReceivedAsync;
    }

    private async Task OnMqttMessageReceivedAsync(string topic, string payload)
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
            var sensorSvc = scope.ServiceProvider.GetRequiredService<SensorService>();

            var matching = await db.Sensors.AsNoTracking()
                .Where(s => s.SourceProtocol == "MQTT" && s.SourceAddress == topic)
                .ToListAsync();

            foreach (var sensor in matching)
            {
                var val = RealDeviceGateway.ExtractNumericValue(payload, sensor.JsonPath);
                if (val.HasValue)
                {
                    await sensorSvc.RecordReadingAsync(sensor.Id, val.Value, triggerScenarios: true);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed processing incoming MQTT message on topic {Topic}", topic);
        }
    }

    private async Task RunTickAsync(CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
        var sensorSvc = scope.ServiceProvider.GetRequiredService<SensorService>();
        var flowEngine = scope.ServiceProvider.GetRequiredService<VisualFlowEngineService>();
        var storageSvc = scope.ServiceProvider.GetRequiredService<StorageAndHubService>();

        var now = DateTimeOffset.UtcNow;

        // 1. Poll real HttpPoll sensors according to their PollIntervalSeconds
        var httpSensors = await db.Sensors.AsNoTracking()
            .Where(s => s.SourceProtocol == "HttpPoll" && s.SourceAddress != "")
            .ToListAsync(ct);

        foreach (var sensor in httpSensors)
        {
            if (_lastPolled.TryGetValue(sensor.Id, out var prev) &&
                (now - prev).TotalSeconds < Math.Max(10, sensor.PollIntervalSeconds))
                continue;

            _lastPolled[sensor.Id] = now;
            await sensorSvc.PollHttpSensorNowAsync(sensor.Id, ct);
        }

        // 2. Evaluate real HH:mm scheduled scenarios once per minute
        var currentMinute = DateTime.Now.ToString("HH:mm");
        if (currentMinute != _lastScheduleMinute)
        {
            _lastScheduleMinute = currentMinute;
            var scheduled = await db.AutomationScenarios.AsNoTracking()
                .Where(s => s.IsEnabled && s.TriggerType == ScenarioTriggerType.Schedule && s.ScheduleTime == currentMinute)
                .ToListAsync(ct);

            foreach (var sc in scheduled)
            {
                _logger.LogInformation("Executing scheduled scenario {Name} at {Time}", sc.Name, currentMinute);
                await flowEngine.ExecuteScenarioAsync(sc.Id, triggerReason: $"Расписание {currentMinute}", ct: ct);
            }
        }

        // 3. Daily automatic Recorder retention purge to keep PostgreSQL compact
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        if (today != _lastPurgeDate)
        {
            _lastPurgeDate = today;
            await storageSvc.PurgeExpiredDataAsync(actorUserId: null, ct: ct);
        }
    }
}
