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
            var powerWatts = ExtractPowerWatts(statuses, isOn);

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

        // When turning OFF, power is immediately 0 W (don't read stale pre-off cur_power from Tuya Cloud!)
        if (cmdLower is "turn_off" or "unlock")
            return new DeviceCommandResult(true, $"Tuya Cloud выключил устройство ({dpSwitch}) за {sw.ElapsedMilliseconds} мс.", false, (int)sw.ElapsedMilliseconds, MeasuredPowerWatts: 0m, ActualIsOn: false);

        // On real network calls, give the smart plug a brief moment to energize the load before reading cur_power
        if (sw.ElapsedMilliseconds > 15)
        {
            try { await Task.Delay(450, ct); } catch { }
        }

        decimal? watts = null;
        decimal? volts = null;
        decimal? ampsMa = null;
        try
        {
            var st = await GetDeviceStatusAsync(tuyaDeviceId, cfg, ct);
            watts = st.MeasuredPowerWatts;
            volts = st.MeasuredVoltageV;
            ampsMa = st.MeasuredCurrentMa;
        }
        catch { }

        return new DeviceCommandResult(true, $"Tuya Cloud выполнил команду ({dpSwitch}) за {sw.ElapsedMilliseconds} мс.", false, (int)sw.ElapsedMilliseconds, MeasuredPowerWatts: watts, ActualIsOn: true, MeasuredVoltageV: volts, MeasuredCurrentMa: ampsMa);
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
        var statuses = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        bool? onlineFlag = null;
        string tuyaCat = "cz";

        // 1. Device details (real online flag + baseline status DPs)
        var (detOk, detRoot, _) = await SendSignedAsync(cfg, token, HttpMethod.Get, baseUrl, $"/v1.0/devices/{tuyaDeviceId}", null, ct);
        if (detOk && detRoot.TryGetProperty("result", out var detRes) && detRes.ValueKind == JsonValueKind.Object)
        {
            if (detRes.TryGetProperty("online", out var onEl) && (onEl.ValueKind == JsonValueKind.True || onEl.ValueKind == JsonValueKind.False))
                onlineFlag = onEl.GetBoolean();
            tuyaCat = (GetStr(detRes, "category") ?? "cz").ToLowerInvariant();
            if (detRes.TryGetProperty("status", out var detSt) && detSt.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in detSt.EnumerateArray())
                {
                    var code = GetStr(item, "code");
                    if (!string.IsNullOrWhiteSpace(code) && item.TryGetProperty("value", out var v))
                        statuses[code] = v.Clone();
                }
            }
        }

        // 2. Always overlay freshest real-time shadow from Tuya IoT Core v2.0 shadow/properties (or v1.0 /status)
        //    so external manual button presses & Smart Life toggles are detected immediately!
        var shadowUpdated = false;
        var (shOk, shRoot, _) = await SendSignedAsync(cfg, token, HttpMethod.Get, baseUrl, $"/v2.0/cloud/thing/{tuyaDeviceId}/shadow/properties", null, ct);
        if (shOk && shRoot.TryGetProperty("result", out var shRes) && shRes.ValueKind == JsonValueKind.Object &&
            shRes.TryGetProperty("properties", out var propsArr) && propsArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in propsArr.EnumerateArray())
            {
                var code = GetStr(item, "code");
                if (!string.IsNullOrWhiteSpace(code) && item.TryGetProperty("value", out var v))
                {
                    statuses[code] = v.Clone();
                    shadowUpdated = true;
                }
            }
        }

        if (!shadowUpdated)
        {
            var (ok, root, err) = await SendSignedAsync(cfg, token, HttpMethod.Get, baseUrl, $"/v1.0/devices/{tuyaDeviceId}/status", null, ct);
            if (!ok && statuses.Count == 0)
            {
                sw.Stop();
                return new DeviceCommandResult(false, $"Tuya статус: {err}", true, (int)sw.ElapsedMilliseconds);
            }
            if (ok && root.TryGetProperty("result", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var code = GetStr(item, "code");
                    if (!string.IsNullOrWhiteSpace(code) && item.TryGetProperty("value", out var v))
                        statuses[code] = v.Clone();
                }
            }
        }
        sw.Stop();

        if (onlineFlag == false)
            return new DeviceCommandResult(false, "Устройство Tuya не в сети (отключено от питания или Wi-Fi).", true, (int)sw.ElapsedMilliseconds, MeasuredPowerWatts: 0m, ActualIsOn: false, MeasuredVoltageV: 0m, MeasuredCurrentMa: 0m);

        var switchCode = PickSwitchCode(statuses, tuyaCat);
        bool? actualIsOn = null;
        if (statuses.TryGetValue(switchCode, out var swEl) && (swEl.ValueKind == JsonValueKind.True || swEl.ValueKind == JsonValueKind.False))
            actualIsOn = swEl.GetBoolean();

        var isOnEff = actualIsOn ?? true;
        var powerWatts = ExtractPowerWatts(statuses, isOnEff);
        decimal? voltageV = null;
        decimal? currentMa = null;
        if (statuses.TryGetValue("cur_voltage", out var vEl) && vEl.ValueKind == JsonValueKind.Number)
            voltageV = Math.Round(vEl.GetDecimal() / 10m, 1);
        if (statuses.TryGetValue("cur_current", out var cEl) && cEl.ValueKind == JsonValueKind.Number)
            currentMa = isOnEff ? Math.Max(0m, Math.Round(cEl.GetDecimal(), 0)) : 0m;

        var stateRu = actualIsOn.HasValue ? (actualIsOn.Value ? "Включено" : "Выключено") : "Онлайн";
        var powerRu = powerWatts.HasValue ? $", {powerWatts.Value:0.0} Вт" : "";
        var voltRu = voltageV.HasValue ? $", {voltageV.Value:0.0} В" : "";

        return new DeviceCommandResult(true, $"Tuya Cloud: {stateRu}{powerRu}{voltRu} ({sw.ElapsedMilliseconds} мс).", false, (int)sw.ElapsedMilliseconds,
            MeasuredPowerWatts: powerWatts, ActualIsOn: actualIsOn, MeasuredVoltageV: voltageV, MeasuredCurrentMa: currentMa);
    }

    public async Task<(decimal? TodayKwh, decimal? TotalKwh)> GetDeviceEnergyStatsAsync(
        string tuyaDeviceId,
        int tzOffsetMinutes,
        TuyaCloudConfig? overrideConfig = null,
        CancellationToken ct = default)
    {
        var cfg = overrideConfig ?? _config;
        if (cfg == null || string.IsNullOrWhiteSpace(cfg.ClientId)) return (null, null);

        var (tokOk, token, _, _) = await AcquireTokenAsync(cfg, ct);
        if (!tokOk || string.IsNullOrWhiteSpace(token)) return (null, null);

        var baseUrl = GetBaseUrl(cfg.Region);
        var localToday = DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromMinutes(tzOffsetMinutes)).ToString("yyyyMMdd");
        decimal? todayKwh = null;
        decimal? totalKwh = null;

        try
        {
            var (dayOk, dayRoot, _) = await SendSignedAsync(cfg, token, HttpMethod.Get, baseUrl,
                $"/v1.0/devices/{tuyaDeviceId}/statistics/days?code=add_ele&start_day={localToday}&end_day={localToday}&stat_type=sum", null, ct);
            if (dayOk && dayRoot.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object &&
                res.TryGetProperty("days", out var daysObj) && daysObj.ValueKind == JsonValueKind.Object)
            {
                foreach (var prop in daysObj.EnumerateObject())
                {
                    if (TryParseDecimal(prop.Value, out var val))
                        todayKwh = Math.Round(val, 3);
                }
            }
        }
        catch { }

        try
        {
            var (totOk, totRoot, _) = await SendSignedAsync(cfg, token, HttpMethod.Get, baseUrl,
                $"/v1.0/devices/{tuyaDeviceId}/statistics/total?code=add_ele&stat_type=sum", null, ct);
            if (totOk && totRoot.TryGetProperty("result", out var res) && res.ValueKind == JsonValueKind.Object &&
                res.TryGetProperty("total", out var totEl) && TryParseDecimal(totEl, out var val))
            {
                totalKwh = Math.Round(val, 3);
            }
        }
        catch { }

        return (todayKwh, totalKwh);
    }

    private static bool TryParseDecimal(JsonElement el, out decimal value)
    {
        value = 0m;
        if (el.ValueKind == JsonValueKind.Number) { value = el.GetDecimal(); return true; }
        if (el.ValueKind == JsonValueKind.String)
            return decimal.TryParse(el.GetString()?.Replace(',', '.'), System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out value);
        return false;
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

    private static decimal? ExtractPowerWatts(Dictionary<string, JsonElement> statuses, bool isOn)
    {
        if (!isOn) return 0m;

        // Tuya standard smart plugs (category cz/pc) report cur_power in 0.1 W units (scale=1)
        if (statuses.TryGetValue("cur_power", out var pVal) && pVal.ValueKind == JsonValueKind.Number)
            return Math.Max(0m, Math.Round(pVal.GetDecimal() / 10m, 1));

        // Fallback: compute from cur_current (mA) * cur_voltage (0.1 V) / 10000 = W
        if (statuses.TryGetValue("cur_current", out var cVal) && cVal.ValueKind == JsonValueKind.Number &&
            statuses.TryGetValue("cur_voltage", out var vVal) && vVal.ValueKind == JsonValueKind.Number)
        {
            return Math.Max(0m, Math.Round(cVal.GetDecimal() * vVal.GetDecimal() / 10000m, 1));
        }

        return null;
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
