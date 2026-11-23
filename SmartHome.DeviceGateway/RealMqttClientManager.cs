using System.Text;
using MQTTnet;
using MQTTnet.Client;
using MQTTnet.Protocol;
using SmartHome.Domain.Entities;
using SmartHome.Domain.Interfaces;

namespace SmartHome.DeviceGateway;

/// <summary>
/// Real MQTT client manager powered by MQTTnet for Mosquitto, Zigbee2MQTT, Tasmota, ESPHome and DIY ESP32 devices.
/// </summary>
public class RealMqttClientManager : IMqttHubManager, IAsyncDisposable
{
    private readonly SemaphoreSlim _lock = new(1, 1);
    private IMqttClient? _client;
    private HubSettings _settings = new();
    private HashSet<string> _topics = new(StringComparer.OrdinalIgnoreCase);
    private string? _lastError;
    private DateTimeOffset? _lastMessageAt;

    public event Func<string, string, Task>? MessageReceived;

    public MqttStatusDto GetStatus() => new(
        Enabled: _settings.MqttEnabled,
        Connected: _client?.IsConnected == true,
        Broker: $"{_settings.MqttHost}:{_settings.MqttPort}",
        SubscribedTopicsCount: _topics.Count,
        LastError: _lastError,
        LastMessageAt: _lastMessageAt);

    public async Task ConfigureAndConnectAsync(HubSettings settings, IEnumerable<string> topics, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            _settings = settings;
            _topics = topics
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (_client != null)
            {
                try
                {
                    if (_client.IsConnected)
                        await _client.DisconnectAsync(cancellationToken: ct);
                }
                catch { }
                _client.Dispose();
                _client = null;
            }

            if (!settings.MqttEnabled || string.IsNullOrWhiteSpace(settings.MqttHost))
            {
                _lastError = null;
                return;
            }

            var factory = new MqttFactory();
            _client = factory.CreateMqttClient();

            _client.ApplicationMessageReceivedAsync += async e =>
            {
                _lastMessageAt = DateTimeOffset.UtcNow;
                var topic = e.ApplicationMessage.Topic;
                var payload = e.ApplicationMessage.PayloadSegment.Count > 0
                    ? Encoding.UTF8.GetString(e.ApplicationMessage.PayloadSegment)
                    : string.Empty;

                var handler = MessageReceived;
                if (handler != null)
                {
                    try { await handler(topic, payload); }
                    catch { /* prevent broker callback crash */ }
                }
            };

            var optsBuilder = new MqttClientOptionsBuilder()
                .WithTcpServer(settings.MqttHost.Trim(), settings.MqttPort)
                .WithClientId($"SmartHomeHub_{Environment.MachineName}_{Guid.NewGuid().ToString()[..6]}")
                .WithTimeout(TimeSpan.FromSeconds(5))
                .WithCleanSession();

            if (!string.IsNullOrWhiteSpace(settings.MqttUsername))
                optsBuilder.WithCredentials(settings.MqttUsername, settings.MqttPassword ?? string.Empty);

            if (settings.MqttUseTls)
                optsBuilder.WithTlsOptions(o => o.UseTls());

            try
            {
                await _client.ConnectAsync(optsBuilder.Build(), ct);
                _lastError = null;
                await SubscribeInternalAsync(ct);
            }
            catch (Exception ex)
            {
                _lastError = $"Не удалось подключиться к брокеру {settings.MqttHost}:{settings.MqttPort}: {ex.Message}";
            }
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task ResubscribeTopicsAsync(IEnumerable<string> topics, CancellationToken ct = default)
    {
        await _lock.WaitAsync(ct);
        try
        {
            _topics = topics
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .Select(t => t.Trim())
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            if (_client?.IsConnected == true)
                await SubscribeInternalAsync(ct);
        }
        finally
        {
            _lock.Release();
        }
    }

    public async Task PublishAsync(string topic, string payload, CancellationToken ct = default)
    {
        if (!_settings.MqttEnabled)
            throw new InvalidOperationException("MQTT-брокер отключен. Включите и настройте MQTT в разделе «Интеграции и сеть».");

        if (_client == null || !_client.IsConnected)
            throw new InvalidOperationException(_lastError ?? $"Нет активного соединения с MQTT-брокером {_settings.MqttHost}:{_settings.MqttPort}.");

        var msg = new MqttApplicationMessageBuilder()
            .WithTopic(topic.Trim())
            .WithPayload(payload)
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .Build();

        await _client.PublishAsync(msg, ct);
    }

    private async Task SubscribeInternalAsync(CancellationToken ct)
    {
        if (_client == null || !_client.IsConnected || _topics.Count == 0) return;

        var subBuilder = new MqttFactory().CreateSubscribeOptionsBuilder();
        foreach (var t in _topics)
            subBuilder.WithTopicFilter(f => f.WithTopic(t).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtMostOnce));

        await _client.SubscribeAsync(subBuilder.Build(), ct);
    }

    public async ValueTask DisposeAsync()
    {
        if (_client != null)
        {
            try
            {
                if (_client.IsConnected)
                    await _client.DisconnectAsync();
            }
            catch { }
            _client.Dispose();
        }
        _lock.Dispose();
    }
}
