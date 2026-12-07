using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SmartHome.Domain.Interfaces;

namespace SmartHome.DeviceGateway;

/// <summary>
/// Official Tuya / Smart Life Cloud OpenAPI v1.0 client (HMAC-SHA256 signed requests).
/// Connects to the user's real Smart Life / Tuya Smart devices (smart plugs, bulbs, relays, climate)
/// once they are paired to home Wi-Fi in the Smart Life app!
/// </summary>
public class TuyaCloudClient : ITuyaCloudClient
{
    private readonly HttpClient _http;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private TuyaCloudConfig? _config;
    private string? _cachedToken;
    private string? _cachedTokenKey;
    private string? _cachedTokenUid;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public TuyaCloudClient(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
    }

    public void Configure(TuyaCloudConfig? config)
    {
        _config = config;
        _cachedToken = null;
        _tokenExpiresAt = DateTimeOffset.MinValue;
    }

    public TuyaCloudConfig? GetCurrentConfig() => _config;

    public static string GetBaseUrl(string? region) => (region ?? "eu").Trim().ToLowerInvariant() switch
    {
        "eu" or "central_eu" => "https://openapi.tuyaeu.com",
        "eu-west" or "west_eu" => "https://openapi-weaz.tuyaeu.com",
        "us" or "west_us" => "https://openapi.tuyaus.com",
        "us-east" or "east_us" => "https://openapi-ueaz.tuyaus.com",
        "cn" or "china" => "https://openapi.tuyacn.com",
        "in" or "india" => "https://openapi.tuyain.com",
        _ => "https://openapi.tuyaeu.com"
    };

    public async Task<(bool Ok, string Message, List<TuyaCloudDeviceDto> Devices)> DiscoverDevicesAsync(
        TuyaCloudConfig config,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(config.ClientId) || string.IsNullOrWhiteSpace(config.ClientSecret))
            return (false, "Укажите Access ID (Client ID) и Access Secret из проекта Tuya IoT Cloud.", new());

        var (tokOk, token, tokenUid, tokErr) = await AcquireTokenAsync(config, ct);
        if (!tokOk || string.IsNullOrWhiteSpace(token))
            return (false, tokErr ?? "Не удалось получить токен Tuya Cloud.", new());

        var uid = !string.IsNullOrWhiteSpace(config.UserUid) ? config.UserUid.Trim() : tokenUid;
        var baseUrl = GetBaseUrl(config.Region);
        var rawDevices = new List<JsonElement>();
        string? lastError = null;

        // Try standard Tuya Smart Home endpoints in order of reliability
        var candidatePaths = new List<string>();
        if (!string.IsNullOrWhiteSpace(uid))
            candidatePaths.Add($"/v1.0/users/{Uri.EscapeDataString(uid)}/devices");
        candidatePaths.Add("/v2.0/cloud/thing/device?page_size=20");
        candidatePaths.Add("/v1.0/iot-01/associated-users/devices?last_row_key=");

        foreach (var path in candidatePaths)
        {
            var (ok, root, err) = await SendSignedAsync(config, token, HttpMethod.Get, baseUrl, path, null, ct);
            if (!ok)
            {
                lastError = err;
                continue;
            }
            if (root.TryGetProperty("result", out var resEl))
            {
                if (resEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in resEl.EnumerateArray()) rawDevices.Add(item.Clone());
                    if (rawDevices.Count > 0) break;
                }
                else if (resEl.ValueKind == JsonValueKind.Object)
                {
                    if (resEl.TryGetProperty("devices", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in arr.EnumerateArray()) rawDevices.Add(item.Clone());
                        if (rawDevices.Count > 0) break;
                    }
                    if (resEl.TryGetProperty("list", out var listArr) && listArr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var item in listArr.EnumerateArray()) rawDevices.Add(item.Clone());
                        if (rawDevices.Count > 0) break;
                    }
                }
            }
        }

        if (rawDevices.Count == 0 && !string.IsNullOrWhiteSpace(lastError))
            return (false, $"Авторизация в Tuya успешна, но список устройств не получен: {lastError}. Проверьте User UID (вкладка Devices → Link Tuya App Account) и что подключен API «IoT Core».", new());

        var parsed = new List<TuyaCloudDeviceDto>();
        foreach (var d in rawDevices)
        {
            var id = GetStr(d, "id") ?? GetStr(d, "uuid") ?? "";
            if (string.IsNullOrWhiteSpace(id)) continue;

            var name = GetStr(d, "custom_name");
            if (string.IsNullOrWhiteSpace(name)) name = GetStr(d, "name") ?? $"Tuya {id[..Math.Min(6, id.Length)]}";
            var productName = GetStr(d, "product_name") ?? "Tuya Device";
            var tuyaCat = (GetStr(d, "category") ?? "cz").ToLowerInvariant();
            var isOnline = d.TryGetProperty("online", out var onEl) && onEl.ValueKind == JsonValueKind.True
                        || d.TryGetProperty("is_online", out var ioEl) && ioEl.ValueKind == JsonValueKind.True;

            // Extract status DPs if present (or query live status)
            var statuses = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
            if (d.TryGetProperty("status", out var stArr) && stArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in stArr.EnumerateArray())
                {
                    var code = GetStr(s, "code");
                    if (!string.IsNullOrWhiteSpace(code) && s.TryGetProperty("value", out var val))
                        statuses[code] = val;
                }
            }
            if (statuses.Count == 0)
            {
                var (stOk, stRoot, _) = await SendSignedAsync(config, token, HttpMethod.Get, baseUrl, $"/v1.0/devices/{id}/status", null, ct);
                if (stOk && stRoot.TryGetProperty("result", out var sArr) && sArr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var s in sArr.EnumerateArray())
                    {
                        var code = GetStr(s, "code");
                        if (!string.IsNullOrWhiteSpace(code) && s.TryGetProperty("value", out var val))
                            statuses[code] = val;
                    }
                }
            }

            var switchCode = PickSwitchCode(statuses, tuyaCat);
            var isOn = statuses.TryGetValue(switchCode, out var swVal) && swVal.ValueKind == JsonValueKind.True;
            decimal? powerWatts = null;
            if (statuses.TryGetValue("cur_power", out var pVal) && pVal.ValueKind == JsonValueKind.Number)
                powerWatts = Math.Round(pVal.GetDecimal() / 10m, 1);

            var supportsDim = statuses.ContainsKey("bright_value_v2") || statuses.ContainsKey("bright_value");
            var supportsColor = statuses.ContainsKey("colour_data_v2") || statuses.ContainsKey("colour_data");

            parsed.Add(new TuyaCloudDeviceDto(
                DeviceId: id,
                Name: name,
                ProductName: productName,
                TuyaCategory: tuyaCat,
                SuggestedCategory: MapTuyaCategory(tuyaCat),
                IsOnline: isOnline,
                IsOn: isOn,
                SwitchCode: switchCode,
                PowerWatts: powerWatts,
                SupportsDimming: supportsDim,
                SupportsColor: supportsColor));
        }

        return (true,
            parsed.Count > 0
                ? $"Подключено к Tuya Cloud! Найдено устройств: {parsed.Count}."
                : "Авторизация в Tuya успешна, но в аккаунте пока 0 устройств. Сначала добавьте розетку в приложение Smart Life и привяжите аккаунт на iot.tuya.com.",
            parsed);
    }

    public async Task<DeviceCommandResult> SendCommandAsync(
        string tuyaDeviceId,
        string switchCode,
        string command,
        IDictionary<string, object?>? parameters = null,
        TuyaCloudConfig? overrideConfig = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var cfg = overrideConfig ?? _config;
        if (cfg == null || string.IsNullOrWhiteSpace(cfg.ClientId) || string.IsNullOrWhiteSpace(cfg.ClientSecret))
            return new DeviceCommandResult(false, "Учетные данные Tuya Cloud не настроены. Откройте «Устройства → Tuya / Smart Life».", true, 0);

        var (tokOk, token, _, tokErr) = await AcquireTokenAsync(cfg, ct);
        if (!tokOk || string.IsNullOrWhiteSpace(token))
            return new DeviceCommandResult(false, tokErr ?? "Ошибка авторизации Tuya Cloud.", true, (int)sw.ElapsedMilliseconds);

        var dpSwitch = string.IsNullOrWhiteSpace(switchCode) ? "switch_1" : switchCode;
        var cmds = new List<object>();
        var cmdLower = command.ToLowerInvariant();

        switch (cmdLower)
        {
            case "turn_on":
            case "lock":
                cmds.Add(new { code = dpSwitch, value = true });
                break;
            case "turn_off":
            case "unlock":
                cmds.Add(new { code = dpSwitch, value = false });
                break;
            case "set_light":
                if (parameters != null && parameters.TryGetValue("brightness", out var brObj) && brObj != null && int.TryParse(brObj.ToString(), out var br))
                {
                    cmds.Add(new { code = dpSwitch, value = br > 0 });
                    if (br > 0) cmds.Add(new { code = "bright_value_v2", value = Math.Clamp(br * 10, 10, 1000) });
                }
                else
                {
                    cmds.Add(new { code = dpSwitch, value = true });
                }
                break;
            default:
                cmds.Add(new { code = dpSwitch, value = true });
                break;
        }

        var bodyJson = JsonSerializer.Serialize(new { commands = cmds });
        var baseUrl = GetBaseUrl(cfg.Region);
        var (ok, _, err) = await SendSignedAsync(cfg, token, HttpMethod.Post, baseUrl, $"/v1.0/iot-03/devices/{tuyaDeviceId}/commands", bodyJson, ct);
        sw.Stop();

        if (!ok)
            return new DeviceCommandResult(false, $"Tuya Cloud: {err}", true, (int)sw.ElapsedMilliseconds);

        // Optionally fetch fresh power draw for smart plugs
        decimal? watts = null;
        try
        {
            var st = await GetDeviceStatusAsync(tuyaDeviceId, cfg, ct);
            watts = st.MeasuredPowerWatts;
        }
        catch { }

        return new DeviceCommandResult(true, $"Tuya Cloud выполнил команду ({dpSwitch}) за {sw.ElapsedMilliseconds} мс.", false, (int)sw.ElapsedMilliseconds, watts);
    }

    public async Task<DeviceCommandResult> GetDeviceStatusAsync(
        string tuyaDeviceId,
        TuyaCloudConfig? overrideConfig = null,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        var cfg = overrideConfig ?? _config;
        if (cfg == null || string.IsNullOrWhiteSpace(cfg.ClientId))
            return new DeviceCommandResult(false, "Tuya Cloud не настроен.", true, 0);

        var (tokOk, token, _, tokErr) = await AcquireTokenAsync(cfg, ct);
        if (!tokOk || string.IsNullOrWhiteSpace(token))
            return new DeviceCommandResult(false, tokErr ?? "Ошибка токена Tuya.", true, (int)sw.ElapsedMilliseconds);

        var baseUrl = GetBaseUrl(cfg.Region);
        var (ok, root, err) = await SendSignedAsync(cfg, token, HttpMethod.Get, baseUrl, $"/v1.0/devices/{tuyaDeviceId}/status", null, ct);
        sw.Stop();

        if (!ok)
            return new DeviceCommandResult(false, $"Tuya статус: {err}", true, (int)sw.ElapsedMilliseconds);

        decimal? powerWatts = null;
        if (root.TryGetProperty("result", out var arr) && arr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in arr.EnumerateArray())
            {
                if (GetStr(item, "code") == "cur_power" && item.TryGetProperty("value", out var v) && v.ValueKind == JsonValueKind.Number)
                    powerWatts = Math.Round(v.GetDecimal() / 10m, 1);
            }
        }

        return new DeviceCommandResult(true, $"Tuya Cloud: устройство на связи ({sw.ElapsedMilliseconds} мс).", false, (int)sw.ElapsedMilliseconds, powerWatts);
    }

    private async Task<(bool Ok, string? Token, string? Uid, string? Error)> AcquireTokenAsync(TuyaCloudConfig cfg, CancellationToken ct)
    {
        var key = $"{cfg.Region}|{cfg.ClientId}|{cfg.ClientSecret}";
        if (_cachedToken != null && _cachedTokenKey == key && DateTimeOffset.UtcNow < _tokenExpiresAt)
            return (true, _cachedToken, _cachedTokenUid, null);

        await _tokenLock.WaitAsync(ct);
        try
        {
            if (_cachedToken != null && _cachedTokenKey == key && DateTimeOffset.UtcNow < _tokenExpiresAt)
                return (true, _cachedToken, _cachedTokenUid, null);

            var baseUrl = GetBaseUrl(cfg.Region);
            const string path = "/v1.0/token?grant_type=1";
            var (ok, root, err) = await SendSignedAsync(cfg, null, HttpMethod.Get, baseUrl, path, null, ct);
            if (!ok) return (false, null, null, err);

            if (!root.TryGetProperty("result", out var res))
                return (false, null, null, "Пустой ответ токена от Tuya Cloud.");

            var token = GetStr(res, "access_token");
            var uid = GetStr(res, "uid");
            var expireSec = res.TryGetProperty("expire_time", out var exEl) && exEl.ValueKind == JsonValueKind.Number ? exEl.GetInt32() : 7200;

            _cachedToken = token;
            _cachedTokenKey = key;
            _cachedTokenUid = uid;
            _tokenExpiresAt = DateTimeOffset.UtcNow.AddSeconds(Math.Max(60, expireSec - 120));
            return (true, token, uid, null);
        }
        finally
        {
            _tokenLock.Release();
        }
    }

    private async Task<(bool Ok, JsonElement Root, string? Error)> SendSignedAsync(
        TuyaCloudConfig cfg,
        string? accessToken,
        HttpMethod method,
        string baseUrl,
        string pathAndQuery,
        string? bodyJson,
        CancellationToken ct)
    {
        var t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var contentHash = Sha256Hex(bodyJson ?? string.Empty);
        var stringToSign = $"{method.Method.ToUpperInvariant()}\n{contentHash}\n\n{pathAndQuery}";
        var signPayload = string.IsNullOrEmpty(accessToken)
            ? cfg.ClientId.Trim() + t + stringToSign
            : cfg.ClientId.Trim() + accessToken + t + stringToSign;
        var sign = HmacSha256UpperHex(signPayload, cfg.ClientSecret.Trim());

        using var req = new HttpRequestMessage(method, baseUrl.TrimEnd('/') + pathAndQuery);
        req.Headers.TryAddWithoutValidation("client_id", cfg.ClientId.Trim());
        req.Headers.TryAddWithoutValidation("t", t);
        req.Headers.TryAddWithoutValidation("sign_method", "HMAC-SHA256");
        req.Headers.TryAddWithoutValidation("sign", sign);
        if (!string.IsNullOrEmpty(accessToken))
            req.Headers.TryAddWithoutValidation("access_token", accessToken);

        if (bodyJson != null)
            req.Content = new StringContent(bodyJson, Encoding.UTF8, "application/json");

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement.Clone();
            var success = root.TryGetProperty("success", out var sEl) && sEl.ValueKind == JsonValueKind.True;
            if (!resp.IsSuccessStatusCode || !success)
            {
                var msg = GetStr(root, "msg") ?? $"HTTP {(int)resp.StatusCode}";
                var code = root.TryGetProperty("code", out var cEl) ? cEl.ToString() : "";
                return (false, root, string.IsNullOrEmpty(code) ? msg : $"{msg} (код {code})");
            }
            return (true, root, null);
        }
        catch (Exception ex)
        {
            return (false, default, ex.Message);
        }
    }

    public static string Sha256Hex(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string HmacSha256UpperHex(string message, string secret)
    {
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(secret));
        var hash = hmac.ComputeHash(Encoding.UTF8.GetBytes(message));
        return Convert.ToHexString(hash).ToUpperInvariant();
    }

    private static string PickSwitchCode(Dictionary<string, JsonElement> statuses, string tuyaCat)
    {
        string[] preferred = tuyaCat is "dj" or "dd" or "fwd" or "xdd"
            ? ["switch_led", "switch_1", "switch"]
            : ["switch_1", "switch", "switch_all", "switch_led", "power"];

        foreach (var p in preferred)
            if (statuses.ContainsKey(p)) return p;

        var firstSwitch = statuses.Keys.FirstOrDefault(k => k.StartsWith("switch", StringComparison.OrdinalIgnoreCase));
        return firstSwitch ?? (tuyaCat is "dj" or "dd" ? "switch_led" : "switch_1");
    }

    private static string MapTuyaCategory(string cat) => cat switch
    {
        "dj" or "dd" or "fwd" or "xdd" or "dc" => "Lighting",
        "cz" or "pc" or "kg" or "tdq" => "Outlet",
        "kt" or "wk" or "qn" or "fs" => "Climate",
        "ms" or "jtmspro" => "Lock",
        "sgbj" or "pir" or "mcs" => "Security",
        _ => "Appliance"
    };

    private static string? GetStr(JsonElement el, string prop) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;
}
