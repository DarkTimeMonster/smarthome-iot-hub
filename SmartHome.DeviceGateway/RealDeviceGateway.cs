using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using SmartHome.Domain.Entities;
using SmartHome.Domain.Interfaces;

namespace SmartHome.DeviceGateway;

/// <summary>
/// Real network & hardware IoT gateway.
/// Supports Shelly (Gen1 & Gen2 RPC), Tasmota HTTP, ESPHome REST, Yeelight LAN,
/// MQTT (MQTTnet), HTTP/REST Webhooks, Wake-on-LAN (UDP Magic Packet),
/// TCP/ICMP Ping, Web Bluetooth BLE (client-side GATT), and 1-click UPnP/SSDP + Yeelight + LAN Discovery.
/// </summary>
public class RealDeviceGateway : IDeviceGateway
{
    private readonly HttpClient _http;
    private readonly IMqttHubManager _mqtt;
    private readonly ITuyaCloudClient? _tuya;
    private readonly ConcurrentDictionary<string, (DateTimeOffset ExpiresUtc, decimal Value, string Source)> _weatherCache = new(StringComparer.OrdinalIgnoreCase);

    public RealDeviceGateway(IMqttHubManager mqtt, HttpClient? httpClient = null, ITuyaCloudClient? tuya = null)
    {
        _mqtt = mqtt;
        _tuya = tuya;
        _http = httpClient ?? new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(7)
        };
        if (!_http.DefaultRequestHeaders.UserAgent.Any())
            _http.DefaultRequestHeaders.UserAgent.ParseAdd("SmartHomeIoTHub/2.1 (+https://github.com/DarkTimeMonster/smarthome-iot-hub)");
    }

    public async Task<DeviceCommandResult> SendCommandAsync(
        Device device,
        string command,
        IDictionary<string, object?>? parameters = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var cfg = ParseSettings(device.SettingsJson);
        var proto = (device.Protocol ?? "HttpWebhook").Trim();
        var endpoint = (device.EndpointAddress ?? string.Empty).Trim();

        try
        {
            return proto.ToLowerInvariant() switch
            {
                "tuyacloud" or "tuya" => await SendTuyaCloudAsync(endpoint, command, parameters, cfg, ct),
                "shelly" => await SendShellyAsync(endpoint, command, parameters, cfg, sw, ct),
                "tasmota" => await SendTasmotaAsync(endpoint, command, parameters, cfg, sw, ct),
                "esphome" => await SendEspHomeAsync(endpoint, command, parameters, cfg, sw, ct),
                "yeelight" => await SendYeelightAsync(endpoint, command, parameters, sw, ct),
                "mqtt" => await SendMqttAsync(endpoint, command, parameters, cfg, sw, ct),
                "wakeonlan" or "wol" => await SendWakeOnLanAsync(endpoint, command, cfg, sw, ct),
                "tcpping" or "ping" => await SendTcpOrIcmpPingAsync(endpoint, sw, ct),
                "bluetooth" or "ble" => new DeviceCommandResult(true, "Команда синхронизирована с Bluetooth-профилем (управление BLE выполняется через браузер).", false, 1),
                _ => await SendHttpWebhookAsync(endpoint, command, parameters, cfg, sw, ct)
            };
        }
        catch (TaskCanceledException)
        {
            sw.Stop();
            return new DeviceCommandResult(false, $"Таймаут подключения к «{device.Name}» ({endpoint}). Проверьте питание и Wi-Fi.", DeviceOffline: true, LatencyMs: (int)sw.ElapsedMilliseconds);
        }
        catch (HttpRequestException ex)
        {
            sw.Stop();
            return new DeviceCommandResult(false, $"Устройство «{device.Name}» не отвечает по сети: {ex.Message}", DeviceOffline: true, LatencyMs: (int)sw.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DeviceCommandResult(false, $"Ошибка протокола {proto}: {ex.Message}", DeviceOffline: true, LatencyMs: (int)sw.ElapsedMilliseconds);
        }
    }

    public async Task<DeviceCommandResult> TestConnectionAsync(DeviceConnectionProbe probe, CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var proto = (probe.Protocol ?? "HttpWebhook").Trim().ToLowerInvariant();
        var endpoint = (probe.EndpointAddress ?? string.Empty).Trim();
        var cfg = ParseSettings(probe.SettingsJson);

        if (string.IsNullOrWhiteSpace(endpoint))
            return new DeviceCommandResult(false, "Укажите IP-адрес, URL, MQTT-топик, MAC или Bluetooth ID устройства.", true, 0);

        try
        {
            switch (proto)
            {
                case "tuyacloud":
                case "tuya":
                {
                    if (_tuya == null)
                        return new DeviceCommandResult(false, "Клиент Tuya Cloud не инициализирован.", true, 0);
                    return await _tuya.GetDeviceStatusAsync(endpoint, BuildTuyaConfigOverride(cfg), ct);
                }

                case "bluetooth":
                case "ble":
                    sw.Stop();
                    return new DeviceCommandResult(true, $"Bluetooth-устройство ({endpoint}) зарегистрировано через Web Bluetooth.", false, (int)sw.ElapsedMilliseconds);

                case "mqtt":
                {
                    var st = _mqtt.GetStatus();
                    sw.Stop();
                    if (!st.Enabled)
                        return new DeviceCommandResult(false, "MQTT-брокер выключен. Включите его в разделе «Интеграции и сеть».", true, (int)sw.ElapsedMilliseconds);
                    if (!st.Connected)
                        return new DeviceCommandResult(false, st.LastError ?? $"Нет соединения с MQTT-брокером {st.Broker}.", true, (int)sw.ElapsedMilliseconds);
                    return new DeviceCommandResult(true, $"MQTT-брокер {st.Broker} подключен, топик «{endpoint}» готов.", false, (int)sw.ElapsedMilliseconds);
                }

                case "wakeonlan":
                case "wol":
                {
                    var macBytes = ParseMac(endpoint);
                    sw.Stop();
                    if (macBytes == null)
                        return new DeviceCommandResult(false, "Некорректный MAC-адрес (нужен формат AA:BB:CC:DD:EE:FF).", false, (int)sw.ElapsedMilliseconds);
                    return new DeviceCommandResult(true, $"MAC-адрес {endpoint.ToUpperInvariant()} корректен. Готово к пробуждению по сети (Wake-on-LAN).", false, (int)sw.ElapsedMilliseconds);
                }

                case "yeelight":
                {
                    var host = endpoint.Replace("yeelight://", "", StringComparison.OrdinalIgnoreCase).Split(':')[0];
                    var ok = await TryTcpConnectAsync(host, 55443, 2000, ct);
                    sw.Stop();
                    return ok
                        ? new DeviceCommandResult(true, $"Лампа Yeelight ({host}:55443) отвечает за {sw.ElapsedMilliseconds} мс!", false, (int)sw.ElapsedMilliseconds)
                        : new DeviceCommandResult(false, $"Yeelight {host}:55443 не отвечает. Включите «Управление по локальной сети» в приложении Yeelight.", true, (int)sw.ElapsedMilliseconds);
                }

                case "tcpping":
                case "ping":
                    return await SendTcpOrIcmpPingAsync(endpoint, sw, ct);

                case "shelly":
                {
                    var baseUrl = NormalizeBaseUrl(endpoint);
                    var gen = GetCfg(cfg, "generation") ?? "gen2";
                    var ch = GetCfg(cfg, "channel") ?? "0";
                    var probeUrl = gen == "gen1" ? $"{baseUrl}/status" : $"{baseUrl}/rpc/Switch.GetStatus?id={ch}";
                    return await ProbeHttpGetAsync(probeUrl, cfg, sw, ct);
                }

                case "tasmota":
                    return await ProbeHttpGetAsync($"{NormalizeBaseUrl(endpoint)}/cm?cmnd=Status%200", cfg, sw, ct);

                case "esphome":
                    return await ProbeHttpGetAsync(NormalizeBaseUrl(endpoint), cfg, sw, ct);

                default:
                {
                    var url = GetCfg(cfg, "statusUrl");
                    if (string.IsNullOrWhiteSpace(url)) url = NormalizeBaseUrl(endpoint);
                    return await ProbeHttpGetAsync(url, cfg, sw, ct);
                }
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            return new DeviceCommandResult(false, $"Проверка не пройдена: {ex.Message}", true, (int)sw.ElapsedMilliseconds);
        }
    }

    public async Task<(bool Ok, decimal? Value, string Message)> PollHttpSensorAsync(
        string url,
        string? jsonPath,
        string? authHeader = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(url))
            return (false, null, "URL опроса не указан.");

        var trimmedUrl = url.Trim();
        var isOpenMeteo = trimmedUrl.Contains("api.open-meteo.com", StringComparison.OrdinalIgnoreCase);

        if (isOpenMeteo && _weatherCache.TryGetValue(trimmedUrl, out var cached) && cached.ExpiresUtc > DateTimeOffset.UtcNow)
            return (true, cached.Value, $"OK ({cached.Value}, {cached.Source})");

        string? primaryErr = null;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, trimmedUrl);
            if (!string.IsNullOrWhiteSpace(authHeader))
                req.Headers.TryAddWithoutValidation("Authorization", authHeader.Trim());

            using var resp = await _http.SendAsync(req, ct);
            var body = await resp.Content.ReadAsStringAsync(ct);
            if (resp.IsSuccessStatusCode)
            {
                var extracted = ExtractNumericValue(body, jsonPath);
                if (extracted.HasValue)
                {
                    if (isOpenMeteo)
                        _weatherCache[trimmedUrl] = (DateTimeOffset.UtcNow.AddSeconds(60), extracted.Value, "Open-Meteo");
                    return (true, extracted.Value, $"OK ({extracted.Value})");
                }
                primaryErr = $"Не удалось извлечь числовое значение по пути «{jsonPath ?? "(root)"}».";
            }
            else
            {
                primaryErr = $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase}";
            }
        }
        catch (Exception ex)
        {
            primaryErr = $"Ошибка опроса: {ex.Message}";
        }

        // Resilient weather fallback for shared cloud IPs (e.g. Render receiving HTTP 429 from Open-Meteo)
        if (isOpenMeteo)
        {
            var fb = await TryOpenMeteoFallbackAsync(trimmedUrl, jsonPath, ct);
            if (fb.Ok && fb.Value.HasValue)
            {
                _weatherCache[trimmedUrl] = (DateTimeOffset.UtcNow.AddSeconds(60), fb.Value.Value, fb.Source);
                return (true, fb.Value.Value, $"OK ({fb.Value.Value}, {fb.Source})");
            }
        }

        return (false, null, primaryErr ?? "Ошибка опроса датчика.");
    }

    private async Task<(bool Ok, decimal? Value, string Source)> TryOpenMeteoFallbackAsync(
        string openMeteoUrl, string? jsonPath, CancellationToken ct)
    {
        var latMatch = Regex.Match(openMeteoUrl, @"[?&]latitude=([\-0-9\.]+)", RegexOptions.IgnoreCase);
        var lonMatch = Regex.Match(openMeteoUrl, @"[?&]longitude=([\-0-9\.]+)", RegexOptions.IgnoreCase);
        if (!latMatch.Success || !lonMatch.Success) return (false, null, "");

        var lat = latMatch.Groups[1].Value;
        var lon = lonMatch.Groups[1].Value;
        var isHumidity = openMeteoUrl.Contains("humidity", StringComparison.OrdinalIgnoreCase)
            || (jsonPath?.Contains("humidity", StringComparison.OrdinalIgnoreCase) ?? false);

        // Fallback #1: MET Norway (free, no API key, friendly to cloud IPs with proper User-Agent)
        try
        {
            var metUrl = $"https://api.met.no/weatherapi/locationforecast/2.0/compact?lat={lat}&lon={lon}";
            using var req = new HttpRequestMessage(HttpMethod.Get, metUrl);
            req.Headers.TryAddWithoutValidation("User-Agent", "SmartHomeIoTHub/2.1 (+https://github.com/DarkTimeMonster/smarthome-iot-hub)");
            using var resp = await _http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                var metPath = isHumidity
                    ? "properties.timeseries.0.data.instant.details.relative_humidity"
                    : "properties.timeseries.0.data.instant.details.air_temperature";
                var val = ExtractNumericValue(body, metPath);
                if (val.HasValue) return (true, val.Value, "MET Norway");
            }
        }
        catch { }

        // Fallback #2: wttr.in JSON
        try
        {
            var wttrUrl = $"https://wttr.in/{lat},{lon}?format=j1";
            using var req = new HttpRequestMessage(HttpMethod.Get, wttrUrl);
            using var resp = await _http.SendAsync(req, ct);
            if (resp.IsSuccessStatusCode)
            {
                var body = await resp.Content.ReadAsStringAsync(ct);
                var wttrPath = isHumidity ? "current_condition.0.humidity" : "current_condition.0.temp_C";
                var val = ExtractNumericValue(body, wttrPath);
                if (val.HasValue) return (true, val.Value, "wttr.in");
            }
        }
        catch { }

        return (false, null, "");
    }

    /// <summary>
    /// One-click Smart Home Auto-Discovery: runs real UPnP/SSDP multicast discovery,
    /// Yeelight LAN multicast discovery, and fast local subnet port scan in parallel!
    /// </summary>
    public async Task<List<DiscoveredHostDto>> DiscoverLanHostsAsync(
        string? subnetPrefix = null,
        int startHost = 1,
        int endHost = 64,
        CancellationToken ct = default)
    {
        var ssdpTask = DiscoverSsdpDevicesAsync(ct);
        var yeelightTask = DiscoverYeelightDevicesAsync(ct);
        var subnetTask = DiscoverSubnetHostsAsync(subnetPrefix, startHost, endHost, ct);

        await Task.WhenAll(ssdpTask, yeelightTask, subnetTask);

        // Merge & deduplicate by IP (preferring rich Yeelight / SSDP friendly names!)
        var byIp = new Dictionary<string, DiscoveredHostDto>(StringComparer.OrdinalIgnoreCase);

        foreach (var item in subnetTask.Result)
            byIp[item.IpAddress] = item;

        foreach (var item in ssdpTask.Result)
        {
            if (byIp.TryGetValue(item.IpAddress, out var existing))
            {
                var mergedPorts = existing.OpenPorts.Union(item.OpenPorts).OrderBy(p => p).ToList();
                var keepSmartProto = existing.SuggestedProtocol is "Shelly" or "Tasmota" or "ESPHome" or "MQTT";
                byIp[item.IpAddress] = item with
                {
                    OpenPorts = mergedPorts,
                    SuggestedProtocol = keepSmartProto ? existing.SuggestedProtocol : item.SuggestedProtocol,
                    SuggestedEndpoint = keepSmartProto ? existing.SuggestedEndpoint : item.SuggestedEndpoint
                };
            }
            else
            {
                byIp[item.IpAddress] = item;
            }
        }

        foreach (var item in yeelightTask.Result)
            byIp[item.IpAddress] = item;

        return byIp.Values
            .OrderBy(r => r.DiscoverySource == "Yeelight" ? 0 : (r.DiscoverySource == "UPnP/SSDP" ? 1 : 2))
            .ThenBy(r => IPAddress.TryParse(r.IpAddress, out var ip) ? ip.GetAddressBytes()[3] : 255)
            .ToList();
    }

    private async Task<List<DiscoveredHostDto>> DiscoverSsdpDevicesAsync(CancellationToken ct)
    {
        var found = new Dictionary<string, (string Ip, string Location, string Server, int Latency)>();
        try
        {
            using var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.ReceiveTimeout = 1200;

            const string mSearch =
                "M-SEARCH * HTTP/1.1\r\n" +
                "HOST: 239.255.255.250:1900\r\n" +
                "MAN: \"ssdp:discover\"\r\n" +
                "MX: 1\r\n" +
                "ST: ssdp:all\r\n\r\n";

            var bytes = Encoding.ASCII.GetBytes(mSearch);
            var mcast = new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1900);
            var sw = Stopwatch.StartNew();
            await udp.SendAsync(bytes, bytes.Length, mcast);

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(1600);

            while (!timeoutCts.IsCancellationRequested)
            {
                try
                {
                    var res = await udp.ReceiveAsync(timeoutCts.Token);
                    var text = Encoding.UTF8.GetString(res.Buffer);
                    var ip = res.RemoteEndPoint.Address.ToString();
                    if (found.ContainsKey(ip)) continue;

                    var loc = MatchHeader(text, "LOCATION");
                    var srv = MatchHeader(text, "SERVER");
                    found[ip] = (ip, loc, srv, (int)sw.ElapsedMilliseconds);
                }
                catch { break; }
            }
        }
        catch { }

        var results = new List<DiscoveredHostDto>();
        foreach (var kv in found.Values)
        {
            string friendly = string.IsNullOrWhiteSpace(kv.Server) ? $"Устройство UPnP ({kv.Ip})" : kv.Server;
            string cat = "Appliance";
            string proto = "TcpPing";
            string endpoint = kv.Ip;
            var ports = new List<int>();

            if (!string.IsNullOrWhiteSpace(kv.Location) && Uri.TryCreate(kv.Location, UriKind.Absolute, out var locUri))
            {
                if (locUri.Port > 0) ports.Add(locUri.Port);
                endpoint = $"{kv.Ip}:{locUri.Port}";
                try
                {
                    using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    cts.CancelAfter(900);
                    var xml = await _http.GetStringAsync(locUri, cts.Token);
                    var fn = Regex.Match(xml, @"<friendlyName>\s*([^<]+?)\s*</friendlyName>", RegexOptions.IgnoreCase);
                    if (fn.Success && !string.IsNullOrWhiteSpace(fn.Groups[1].Value))
                        friendly = fn.Groups[1].Value.Trim();
                }
                catch { }
            }

            var low = friendly.ToLowerInvariant();
            if (low.Contains("hue") || low.Contains("light") || low.Contains("lamp")) { cat = "Lighting"; proto = "HttpWebhook"; endpoint = $"http://{kv.Ip}"; }
            else if (low.Contains("shelly")) { cat = "Outlet"; proto = "Shelly"; endpoint = $"http://{kv.Ip}"; }
            else if (low.Contains("tv") || low.Contains("samsung") || low.Contains("lg") || low.Contains("sony") || low.Contains("yandex")) cat = "Appliance";

            results.Add(new DiscoveredHostDto(kv.Ip, friendly, ports, proto, endpoint, friendly, kv.Latency, "UPnP/SSDP", cat));
        }
        return results;
    }

    private static async Task<List<DiscoveredHostDto>> DiscoverYeelightDevicesAsync(CancellationToken ct)
    {
        var results = new List<DiscoveredHostDto>();
        try
        {
            using var udp = new UdpClient();
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            const string search =
                "M-SEARCH * HTTP/1.1\r\n" +
                "HOST: 239.255.255.250:1982\r\n" +
                "MAN: \"ssdp:discover\"\r\n" +
                "ST: wifi_bulb\r\n\r\n";

            var data = Encoding.ASCII.GetBytes(search);
            var sw = Stopwatch.StartNew();
            await udp.SendAsync(data, data.Length, new IPEndPoint(IPAddress.Parse("239.255.255.250"), 1982));

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(1200);
            var seen = new HashSet<string>();

            while (!timeoutCts.IsCancellationRequested)
            {
                try
                {
                    var res = await udp.ReceiveAsync(timeoutCts.Token);
                    var ip = res.RemoteEndPoint.Address.ToString();
                    if (!seen.Add(ip)) continue;
                    var text = Encoding.UTF8.GetString(res.Buffer);
                    var model = MatchHeader(text, "model");
                    var label = string.IsNullOrWhiteSpace(model) ? $"Лампа Yeelight ({ip})" : $"Лампа Yeelight {model}";
                    results.Add(new DiscoveredHostDto(ip, label, [55443], "Yeelight", ip, label, (int)sw.ElapsedMilliseconds, "Yeelight", "Lighting"));
                }
                catch { break; }
            }
        }
        catch { }
        return results;
    }

    private async Task<List<DiscoveredHostDto>> DiscoverSubnetHostsAsync(string? subnetPrefix, int startHost, int endHost, CancellationToken ct)
    {
        var prefix = !string.IsNullOrWhiteSpace(subnetPrefix) ? subnetPrefix.Trim().TrimEnd('.') : DetectLocalSubnetPrefix();
        if (string.IsNullOrWhiteSpace(prefix)) return new();

        startHost = Math.Clamp(startHost, 1, 254);
        endHost = Math.Clamp(endHost, startHost, Math.Min(254, startHost + 127));

        int[] probePorts = [80, 1883, 6053, 8123, 55443];
        var results = new List<DiscoveredHostDto>();
        using var sem = new SemaphoreSlim(36);

        var tasks = Enumerable.Range(startHost, endHost - startHost + 1).Select(async hostNum =>
        {
            var ip = $"{prefix}.{hostNum}";
            await sem.WaitAsync(ct);
            try
            {
                var sw = Stopwatch.StartNew();
                var openPorts = new List<int>();
                foreach (var port in probePorts)
                {
                    if (await TryTcpConnectAsync(ip, port, 220, ct))
                        openPorts.Add(port);
                }
                if (openPorts.Count == 0) return;
                sw.Stop();

                string hint = "Сетевое устройство в Wi-Fi";
                string suggestedProto = "TcpPing";
                string suggestedEndpoint = $"{ip}:{openPorts[0]}";
                string suggestedCategory = "Appliance";

                if (openPorts.Contains(55443))
                {
                    hint = "Умная лампа Yeelight";
                    suggestedProto = "Yeelight";
                    suggestedEndpoint = ip;
                    suggestedCategory = "Lighting";
                }
                else if (openPorts.Contains(1883))
                {
                    hint = "MQTT Брокер (порт 1883)";
                    suggestedProto = "MQTT";
                    suggestedEndpoint = $"home/{ip.Replace('.', '_')}/cmd";
                }
                else if (openPorts.Contains(6053))
                {
                    hint = "Узел ESPHome";
                    suggestedProto = "ESPHome";
                    suggestedEndpoint = $"http://{ip}";
                    suggestedCategory = "Outlet";
                }
                else if (openPorts.Contains(8123))
                {
                    hint = "Home Assistant / Web UI";
                    suggestedProto = "HttpWebhook";
                    suggestedEndpoint = $"http://{ip}:8123";
                }
                else if (openPorts.Contains(80))
                {
                    suggestedProto = "TcpPing";
                    suggestedEndpoint = $"{ip}:80";
                    var banner = await TryDetectHttpDeviceAsync(ip, ct);
                    if (banner != null)
                    {
                        hint = banner.Value.Hint;
                        suggestedProto = banner.Value.Protocol;
                        suggestedEndpoint = $"http://{ip}";
                        suggestedCategory = banner.Value.Category;
                    }
                    else
                    {
                        hint = hostNum == 1 ? "Домашний Wi-Fi роутер" : "Умное устройство в Wi-Fi";
                    }
                }

                string hostName = ip;
                try
                {
                    var dns = await Dns.GetHostEntryAsync(ip);
                    if (!string.IsNullOrWhiteSpace(dns.HostName)) hostName = dns.HostName;
                }
                catch { }

                lock (results)
                {
                    results.Add(new DiscoveredHostDto(ip, hostName, openPorts, suggestedProto, suggestedEndpoint, hint, (int)sw.ElapsedMilliseconds, "LAN", suggestedCategory));
                }
            }
            finally { sem.Release(); }
        });

        await Task.WhenAll(tasks);
        return results;
    }

    // --- Driver implementations ---

    private async Task<DeviceCommandResult> SendTuyaCloudAsync(
        string tuyaDeviceId, string command, IDictionary<string, object?>? parameters,
        Dictionary<string, string> cfg, CancellationToken ct)
    {
        if (_tuya == null)
            return new DeviceCommandResult(false, "Модуль Tuya Cloud не подключен.", true, 0);

        var switchCode = GetCfg(cfg, "switchCode") ?? "switch_1";
        return await _tuya.SendCommandAsync(tuyaDeviceId, switchCode, command, parameters, BuildTuyaConfigOverride(cfg), ct);
    }

    private static TuyaCloudConfig? BuildTuyaConfigOverride(Dictionary<string, string> cfg)
    {
        var cid = GetCfg(cfg, "tuyaClientId");
        var sec = GetCfg(cfg, "tuyaClientSecret");
        if (string.IsNullOrWhiteSpace(cid) || string.IsNullOrWhiteSpace(sec)) return null;
        return new TuyaCloudConfig(GetCfg(cfg, "tuyaRegion") ?? "eu", cid, sec, GetCfg(cfg, "tuyaUserUid"));
    }

    private async Task<DeviceCommandResult> SendYeelightAsync(
        string endpoint, string command, IDictionary<string, object?>? parameters, Stopwatch sw, CancellationToken ct)
    {
        var host = endpoint.Replace("yeelight://", "", StringComparison.OrdinalIgnoreCase).Split(':')[0];
        using var tcp = new TcpClient();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(3000);
        await tcp.ConnectAsync(host, 55443, cts.Token);

        var cmd = command.ToLowerInvariant();
        string jsonCmd = cmd switch
        {
            "turn_off" => "{\"id\":1,\"method\":\"set_power\",\"params\":[\"off\",\"smooth\",300]}\r\n",
            "toggle" => "{\"id\":1,\"method\":\"toggle\",\"params\":[]}\r\n",
            "set_light" when TryGetInt(parameters, "brightness", out var br) =>
                $"{{\"id\":1,\"method\":\"set_bright\",\"params\":[{Math.Clamp(br, 1, 100)},\"smooth\",300]}}\r\n",
            _ => "{\"id\":1,\"method\":\"set_power\",\"params\":[\"on\",\"smooth\",300]}\r\n"
        };

        await using var stream = tcp.GetStream();
        var bytes = Encoding.UTF8.GetBytes(jsonCmd);
        await stream.WriteAsync(bytes, cts.Token);
        var buf = new byte[512];
        var read = await stream.ReadAsync(buf, cts.Token);
        var reply = Encoding.UTF8.GetString(buf, 0, read).Trim();
        sw.Stop();
        return new DeviceCommandResult(true, $"Yeelight выполнил команду за {sw.ElapsedMilliseconds} мс.", false, (int)sw.ElapsedMilliseconds, RawResponse: TrimBody(reply));
    }

    private async Task<DeviceCommandResult> SendShellyAsync(
        string endpoint, string command, IDictionary<string, object?>? parameters,
        Dictionary<string, string> cfg, Stopwatch sw, CancellationToken ct)
    {
        var baseUrl = NormalizeBaseUrl(endpoint);
        var gen = GetCfg(cfg, "generation") ?? "gen2";
        var ch = GetCfg(cfg, "channel") ?? "0";
        var cmd = command.ToLowerInvariant();
        var isOn = cmd is "turn_on" or "set_light" or "lock";
        if (cmd == "set_light" && TryGetInt(parameters, "brightness", out var b) && b == 0) isOn = false;

        string url = gen == "gen1"
            ? (cmd == "toggle" ? $"{baseUrl}/relay/{ch}?turn=toggle" : $"{baseUrl}/relay/{ch}?turn={(isOn ? "on" : "off")}")
            : (cmd == "toggle" ? $"{baseUrl}/rpc/Switch.Toggle?id={ch}" : $"{baseUrl}/rpc/Switch.Set?id={ch}&on={(isOn ? "true" : "false")}");

        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(req, cfg);
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        sw.Stop();

        if (!resp.IsSuccessStatusCode)
            return new DeviceCommandResult(false, $"Shelly вернул HTTP {(int)resp.StatusCode}", true, (int)sw.ElapsedMilliseconds, RawResponse: TrimBody(body));

        var power = ExtractNumericValue(body, "apower") ?? ExtractNumericValue(body, "power");
        return new DeviceCommandResult(true, $"Shelly ({gen}) ответил HTTP {(int)resp.StatusCode} за {sw.ElapsedMilliseconds} мс.", false, (int)sw.ElapsedMilliseconds, power, TrimBody(body));
    }

    private async Task<DeviceCommandResult> SendTasmotaAsync(
        string endpoint, string command, IDictionary<string, object?>? parameters,
        Dictionary<string, string> cfg, Stopwatch sw, CancellationToken ct)
    {
        var baseUrl = NormalizeBaseUrl(endpoint);
        var relay = GetCfg(cfg, "relayIndex") ?? "1";
        var cmd = command.ToLowerInvariant();

        string cmnd = cmd switch
        {
            "turn_on" or "lock" => $"Power{relay}%20On",
            "turn_off" or "unlock" => $"Power{relay}%20Off",
            "toggle" => $"Power{relay}%20Toggle",
            "set_light" when TryGetInt(parameters, "brightness", out var br) => $"Dimmer%20{br}",
            _ => $"Power{relay}%20On"
        };

        var user = GetCfg(cfg, "username");
        var pass = GetCfg(cfg, "password");
        var authQs = !string.IsNullOrWhiteSpace(user) ? $"&user={Uri.EscapeDataString(user)}&password={Uri.EscapeDataString(pass ?? "")}" : "";
        var url = $"{baseUrl}/cm?cmnd={cmnd}{authQs}";

        using var resp = await _http.GetAsync(url, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        sw.Stop();

        if (!resp.IsSuccessStatusCode)
            return new DeviceCommandResult(false, $"Tasmota вернул HTTP {(int)resp.StatusCode}", true, (int)sw.ElapsedMilliseconds, RawResponse: TrimBody(body));

        return new DeviceCommandResult(true, $"Tasmota выполнил команду за {sw.ElapsedMilliseconds} мс.", false, (int)sw.ElapsedMilliseconds, RawResponse: TrimBody(body));
    }

    private async Task<DeviceCommandResult> SendEspHomeAsync(
        string endpoint, string command, IDictionary<string, object?>? parameters,
        Dictionary<string, string> cfg, Stopwatch sw, CancellationToken ct)
    {
        var baseUrl = NormalizeBaseUrl(endpoint);
        var domain = GetCfg(cfg, "domain") ?? "switch";
        var entityId = GetCfg(cfg, "entityId") ?? "relay";
        var cmd = command.ToLowerInvariant();
        string action = cmd switch { "turn_off" or "unlock" => "turn_off", "toggle" => "toggle", _ => "turn_on" };

        var qs = new List<string>();
        if (TryGetInt(parameters, "brightness", out var br))
            qs.Add($"brightness={(int)Math.Round(br * 2.55)}");
        var url = $"{baseUrl}/{domain}/{entityId}/{action}" + (qs.Count > 0 ? "?" + string.Join("&", qs) : "");

        using var req = new HttpRequestMessage(HttpMethod.Post, url);
        ApplyAuth(req, cfg);
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        sw.Stop();

        if (!resp.IsSuccessStatusCode)
            return new DeviceCommandResult(false, $"ESPHome вернул HTTP {(int)resp.StatusCode}", true, (int)sw.ElapsedMilliseconds, RawResponse: TrimBody(body));

        return new DeviceCommandResult(true, $"ESPHome ({domain}/{entityId}) выполнил {action} за {sw.ElapsedMilliseconds} мс.", false, (int)sw.ElapsedMilliseconds, RawResponse: TrimBody(body));
    }

    private async Task<DeviceCommandResult> SendMqttAsync(
        string endpoint, string command, IDictionary<string, object?>? parameters,
        Dictionary<string, string> cfg, Stopwatch sw, CancellationToken ct)
    {
        var topic = GetCfg(cfg, "commandTopic");
        if (string.IsNullOrWhiteSpace(topic)) topic = endpoint.Replace("mqtt://", "", StringComparison.OrdinalIgnoreCase);

        string payload;
        var cmd = command.ToLowerInvariant();
        if (cmd == "turn_on" && !string.IsNullOrWhiteSpace(GetCfg(cfg, "payloadOn"))) payload = GetCfg(cfg, "payloadOn")!;
        else if (cmd == "turn_off" && !string.IsNullOrWhiteSpace(GetCfg(cfg, "payloadOff"))) payload = GetCfg(cfg, "payloadOff")!;
        else
        {
            var dict = new Dictionary<string, object?> { ["command"] = command, ["state"] = cmd == "turn_off" ? "OFF" : "ON" };
            if (parameters != null)
                foreach (var kv in parameters)
                    if (kv.Value != null) dict[kv.Key] = kv.Value;
            payload = JsonSerializer.Serialize(dict);
        }

        await _mqtt.PublishAsync(topic, payload, ct);
        sw.Stop();
        return new DeviceCommandResult(true, $"MQTT публикация в «{topic}» выполнена за {sw.ElapsedMilliseconds} мс.", false, (int)sw.ElapsedMilliseconds, RawResponse: payload);
    }

    private async Task<DeviceCommandResult> SendHttpWebhookAsync(
        string endpoint, string command, IDictionary<string, object?>? parameters,
        Dictionary<string, string> cfg, Stopwatch sw, CancellationToken ct)
    {
        var cmd = command.ToLowerInvariant();
        string? targetUrl = cmd switch { "turn_on" or "lock" => GetCfg(cfg, "onUrl"), "turn_off" or "unlock" => GetCfg(cfg, "offUrl"), _ => null };
        if (string.IsNullOrWhiteSpace(targetUrl)) targetUrl = NormalizeBaseUrl(endpoint);

        var methodStr = (GetCfg(cfg, "method") ?? "POST").ToUpperInvariant();
        var method = methodStr == "GET" ? HttpMethod.Get : (methodStr == "PUT" ? HttpMethod.Put : HttpMethod.Post);

        using var req = new HttpRequestMessage(method, targetUrl);
        ApplyAuth(req, cfg);

        if (method != HttpMethod.Get)
        {
            var template = GetCfg(cfg, "payloadTemplate");
            string bodyJson;
            if (!string.IsNullOrWhiteSpace(template))
            {
                bodyJson = template.Replace("{{command}}", command);
                if (parameters != null)
                    foreach (var kv in parameters)
                        bodyJson = bodyJson.Replace($"{{{{{kv.Key}}}}}", kv.Value?.ToString() ?? "");
            }
            else
            {
                var obj = new Dictionary<string, object?> { ["command"] = command };
                if (parameters != null)
                    foreach (var kv in parameters)
                        if (kv.Value != null) obj[kv.Key] = kv.Value;
                bodyJson = JsonSerializer.Serialize(obj);
            }
            req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");
        }

        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        sw.Stop();

        if (!resp.IsSuccessStatusCode)
            return new DeviceCommandResult(false, $"HTTP {(int)resp.StatusCode} {resp.ReasonPhrase} от {targetUrl}", true, (int)sw.ElapsedMilliseconds, RawResponse: TrimBody(body));

        var powerPath = GetCfg(cfg, "powerJsonPath");
        var power = !string.IsNullOrWhiteSpace(powerPath) ? ExtractNumericValue(body, powerPath) : null;
        return new DeviceCommandResult(true, $"HTTP {(int)resp.StatusCode} OK за {sw.ElapsedMilliseconds} мс.", false, (int)sw.ElapsedMilliseconds, power, TrimBody(body));
    }

    private async Task<DeviceCommandResult> SendWakeOnLanAsync(
        string endpoint, string command, Dictionary<string, string> cfg, Stopwatch sw, CancellationToken ct)
    {
        var macBytes = ParseMac(endpoint);
        if (macBytes == null)
            return new DeviceCommandResult(false, "Некорректный MAC-адрес устройства.", false, 0);

        if (command.Equals("turn_off", StringComparison.OrdinalIgnoreCase))
        {
            sw.Stop();
            return new DeviceCommandResult(true, "Wake-on-LAN отвечает за включение. Состояние отмечено как Выкл.", false, (int)sw.ElapsedMilliseconds);
        }

        var packet = new byte[6 + 16 * 6];
        for (int i = 0; i < 6; i++) packet[i] = 0xFF;
        for (int i = 1; i <= 16; i++) Buffer.BlockCopy(macBytes, 0, packet, i * 6, 6);

        var broadcast = GetCfg(cfg, "broadcastIp") ?? "255.255.255.255";
        var port = int.TryParse(GetCfg(cfg, "port"), out var p) ? p : 9;

        using var udp = new UdpClient { EnableBroadcast = true };
        await udp.SendAsync(packet, packet.Length, new IPEndPoint(IPAddress.Parse(broadcast), port));
        sw.Stop();
        return new DeviceCommandResult(true, $"Отправлен Wake-on-LAN пакет на {endpoint.ToUpperInvariant()} ({broadcast}:{port}).", false, (int)sw.ElapsedMilliseconds);
    }

    private async Task<DeviceCommandResult> SendTcpOrIcmpPingAsync(string endpoint, Stopwatch sw, CancellationToken ct)
    {
        var clean = endpoint.Replace("http://", "", StringComparison.OrdinalIgnoreCase)
            .Replace("https://", "", StringComparison.OrdinalIgnoreCase)
            .Split('/')[0];

        if (clean.Contains(':'))
        {
            var parts = clean.Split(':');
            var host = parts[0];
            var port = int.TryParse(parts[1], out var p) ? p : 80;
            var ok = await TryTcpConnectAsync(host, port, 2500, ct);
            sw.Stop();
            return ok
                ? new DeviceCommandResult(true, $"Устройство {host}:{port} в сети ({sw.ElapsedMilliseconds} мс).", false, (int)sw.ElapsedMilliseconds)
                : new DeviceCommandResult(false, $"Устройство {host}:{port} не отвечает.", true, (int)sw.ElapsedMilliseconds);
        }

        using var ping = new Ping();
        var reply = await ping.SendPingAsync(clean, 2500);
        sw.Stop();
        return reply.Status == IPStatus.Success
            ? new DeviceCommandResult(true, $"Устройство {clean} в сети (ответ за {reply.RoundtripTime} мс).", false, (int)reply.RoundtripTime)
            : new DeviceCommandResult(false, $"Устройство {clean} не отвечает ({reply.Status}).", true, (int)sw.ElapsedMilliseconds);
    }

    private async Task<DeviceCommandResult> ProbeHttpGetAsync(string url, Dictionary<string, string> cfg, Stopwatch sw, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, url);
        ApplyAuth(req, cfg);
        using var resp = await _http.SendAsync(req, ct);
        var body = await resp.Content.ReadAsStringAsync(ct);
        sw.Stop();
        if (resp.IsSuccessStatusCode)
        {
            decimal? watts = ExtractNumericValue(body, "apower") ?? ExtractNumericValue(body, "meters.0.power") ?? ExtractNumericValue(body, "power");
            bool? actualIsOn = null;
            try
            {
                using var doc = JsonDocument.Parse(body);
                var r = doc.RootElement;
                if (r.ValueKind == JsonValueKind.Object)
                {
                    if (r.TryGetProperty("output", out var oEl) && (oEl.ValueKind == JsonValueKind.True || oEl.ValueKind == JsonValueKind.False))
                        actualIsOn = oEl.GetBoolean();
                    else if (r.TryGetProperty("ison", out var iEl) && (iEl.ValueKind == JsonValueKind.True || iEl.ValueKind == JsonValueKind.False))
                        actualIsOn = iEl.GetBoolean();
                }
            }
            catch { }
            return new DeviceCommandResult(true, $"Устройство на связи: HTTP {(int)resp.StatusCode} за {sw.ElapsedMilliseconds} мс.", false, (int)sw.ElapsedMilliseconds, MeasuredPowerWatts: watts, RawResponse: TrimBody(body), ActualIsOn: actualIsOn);
        }
        return new DeviceCommandResult(false, $"Узел ответил ошибкой HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase}).", true, (int)sw.ElapsedMilliseconds, RawResponse: TrimBody(body));
    }

    // --- Helpers ---

    public static decimal? ExtractNumericValue(string raw, string? jsonPath)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var trimmed = raw.Trim();
        if (decimal.TryParse(trimmed.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out var direct))
            return direct;

        try
        {
            using var doc = JsonDocument.Parse(trimmed);
            var cur = doc.RootElement;
            if (!string.IsNullOrWhiteSpace(jsonPath))
            {
                foreach (var segment in jsonPath.Split('.', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (cur.ValueKind == JsonValueKind.Object)
                    {
                        if (cur.TryGetProperty(segment, out var prop)) cur = prop;
                        else
                        {
                            var match = cur.EnumerateObject().FirstOrDefault(p => p.Name.Equals(segment, StringComparison.OrdinalIgnoreCase));
                            if (match.Value.ValueKind == JsonValueKind.Undefined) return null;
                            cur = match.Value;
                        }
                    }
                    else if (cur.ValueKind == JsonValueKind.Array && int.TryParse(segment, out var idx) && idx >= 0 && idx < cur.GetArrayLength())
                    {
                        cur = cur[idx];
                    }
                    else return null;
                }
            }

            return cur.ValueKind switch
            {
                JsonValueKind.Number => cur.GetDecimal(),
                JsonValueKind.True => 1m,
                JsonValueKind.False => 0m,
                JsonValueKind.String when decimal.TryParse(cur.GetString()?.Replace(',', '.'), NumberStyles.Any, CultureInfo.InvariantCulture, out var parsed) => parsed,
                _ => null
            };
        }
        catch { return null; }
    }

    private static string MatchHeader(string text, string header)
    {
        var m = Regex.Match(text, $@"^{header}\s*:\s*(.+)$", RegexOptions.IgnoreCase | RegexOptions.Multiline);
        return m.Success ? m.Groups[1].Value.Trim() : string.Empty;
    }

    private static async Task<bool> TryTcpConnectAsync(string host, int port, int timeoutMs, CancellationToken ct)
    {
        try
        {
            using var tcp = new TcpClient();
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeoutMs);
            await tcp.ConnectAsync(host, port, cts.Token);
            return tcp.Connected;
        }
        catch { return false; }
    }

    private async Task<(string Protocol, string Hint, string Category)?> TryDetectHttpDeviceAsync(string ip, CancellationToken ct)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(650);
            using var resp = await _http.GetAsync($"http://{ip}/", cts.Token);
            var server = resp.Headers.Server?.ToString() ?? "";
            var body = await resp.Content.ReadAsStringAsync(cts.Token);
            var sample = (server + " " + (body.Length > 400 ? body[..400] : body)).ToLowerInvariant();
            if (sample.Contains("shelly")) return ("Shelly", "Умное реле / лампа Shelly", "Outlet");
            if (sample.Contains("tasmota")) return ("Tasmota", "Умное устройство Tasmota", "Outlet");
            if (sample.Contains("esphome")) return ("ESPHome", "Устройство ESPHome", "Outlet");
            return null;
        }
        catch { return null; }
    }

    private static string? DetectLocalSubnetPrefix()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            if (nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            foreach (var ua in nic.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = ua.Address.GetAddressBytes();
                if (b[0] == 192 && b[1] == 168 || b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31))
                    return $"{b[0]}.{b[1]}.{b[2]}";
            }
        }
        return "192.168.1";
    }

    private static byte[]? ParseMac(string mac)
    {
        var hex = mac.Replace(":", "").Replace("-", "").Replace(".", "").Trim();
        if (hex.Length != 12) return null;
        var bytes = new byte[6];
        for (int i = 0; i < 6; i++)
            if (!byte.TryParse(hex.AsSpan(i * 2, 2), NumberStyles.HexNumber, null, out bytes[i])) return null;
        return bytes;
    }

    private static string NormalizeBaseUrl(string endpoint)
    {
        var s = endpoint.Trim().TrimEnd('/');
        if (!s.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !s.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            s = "http://" + s;
        return s;
    }

    private static Dictionary<string, string> ParseSettings(string? json)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(json)) return dict;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
                foreach (var p in doc.RootElement.EnumerateObject())
                    dict[p.Name] = p.Value.ValueKind == JsonValueKind.String ? (p.Value.GetString() ?? "") : p.Value.ToString();
        }
        catch { }
        return dict;
    }

    private static string? GetCfg(Dictionary<string, string> cfg, string key) =>
        cfg.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : null;

    private static void ApplyAuth(HttpRequestMessage req, Dictionary<string, string> cfg)
    {
        var bearer = GetCfg(cfg, "bearerToken");
        var authHeader = GetCfg(cfg, "authHeader");
        if (!string.IsNullOrWhiteSpace(bearer)) req.Headers.TryAddWithoutValidation("Authorization", $"Bearer {bearer}");
        else if (!string.IsNullOrWhiteSpace(authHeader)) req.Headers.TryAddWithoutValidation("Authorization", authHeader);
    }

    private static bool TryGetInt(IDictionary<string, object?>? dict, string key, out int value)
    {
        value = 0;
        if (dict == null || !dict.TryGetValue(key, out var raw) || raw == null) return false;
        return int.TryParse(raw.ToString(), out value);
    }

    private static string TrimBody(string? body) =>
        string.IsNullOrEmpty(body) ? "" : (body.Length > 240 ? body[..240] + "…" : body);
}
