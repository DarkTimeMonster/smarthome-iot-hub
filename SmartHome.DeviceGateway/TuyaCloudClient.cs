using System.Collections.Concurrent;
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
    public const string SharingClientId = "HA_3y9q4ak7g4ephrvke";
    public const string SharingSchema = "haauthorize";
    public const string SharingLoginBaseUrl = "https://apigw.iotbing.com";

    private readonly HttpClient _http;
    private readonly SemaphoreSlim _tokenLock = new(1, 1);
    private readonly SemaphoreSlim _sharingRefreshLock = new(1, 1);
    private readonly ConcurrentDictionary<string, string> _resolvedSwitchCodes = new(StringComparer.OrdinalIgnoreCase);
    private TuyaCloudConfig? _config;
    private TuyaSharingSession? _sharingSession;
    private Func<TuyaSharingSession, Task>? _onSharingSessionRefreshed;
    private string? _cachedToken;
    private string? _cachedTokenKey;
    private string? _cachedTokenUid;
    private DateTimeOffset _tokenExpiresAt = DateTimeOffset.MinValue;

    public TuyaCloudClient(HttpClient? httpClient = null)
    {
        _http = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
    }

    public bool IsReady =>
        HasValidSharingSession(_sharingSession) ||
        (_config != null && !string.IsNullOrWhiteSpace(_config.ClientId) && !string.IsNullOrWhiteSpace(_config.ClientSecret));

    public void Configure(TuyaCloudConfig? config)
    {
        _config = config;
        _cachedToken = null;
        _tokenExpiresAt = DateTimeOffset.MinValue;
    }

    public TuyaCloudConfig? GetCurrentConfig() => _config;

    public void ConfigureSharing(TuyaSharingSession? session, Func<TuyaSharingSession, Task>? onSessionRefreshed = null)
    {
        _sharingSession = session;
        if (onSessionRefreshed != null)
            _onSharingSessionRefreshed = onSessionRefreshed;
    }

    public TuyaSharingSession? GetSharingSession() => _sharingSession;

    private static bool HasValidSharingSession(TuyaSharingSession? s) =>
        s != null &&
        !string.IsNullOrWhiteSpace(s.Endpoint) &&
        !string.IsNullOrWhiteSpace(s.AccessToken) &&
        !string.IsNullOrWhiteSpace(s.RefreshToken);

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
        TuyaCloudConfig? config = null,
        CancellationToken ct = default)
    {
        var hasExplicitOpenApi = config != null &&
                                 !string.IsNullOrWhiteSpace(config.ClientId) &&
                                 !string.IsNullOrWhiteSpace(config.ClientSecret);

        // Prefer zero-key Smart Life QR Sharing session unless caller explicitly supplied OpenAPI credentials
        if (!hasExplicitOpenApi && HasValidSharingSession(_sharingSession))
            return await DiscoverSharingDevicesAsync(ct);

        var effCfg = hasExplicitOpenApi ? config! : _config;
        if (effCfg == null || string.IsNullOrWhiteSpace(effCfg.ClientId) || string.IsNullOrWhiteSpace(effCfg.ClientSecret))
            return (false, "Подключите Smart Life по QR-коду (без ключей) или укажите Access ID и Access Secret проекта Tuya.", new());

        config = effCfg;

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
        var hasOverrideOpenApi = overrideConfig != null &&
                                 !string.IsNullOrWhiteSpace(overrideConfig.ClientId) &&
                                 !string.IsNullOrWhiteSpace(overrideConfig.ClientSecret);

        if (!hasOverrideOpenApi && HasValidSharingSession(_sharingSession))
            return await SendSharingCommandAsync(tuyaDeviceId, switchCode, command, parameters, ct);

        var sw = Stopwatch.StartNew();
        var cfg = overrideConfig ?? _config;
        if (cfg == null || string.IsNullOrWhiteSpace(cfg.ClientId) || string.IsNullOrWhiteSpace(cfg.ClientSecret))
            return new DeviceCommandResult(false, "Smart Life не подключен. Откройте «Устройства → Добавить устройство → Smart Life QR».", true, 0);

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
        var hasOverrideOpenApi = overrideConfig != null &&
                                 !string.IsNullOrWhiteSpace(overrideConfig.ClientId) &&
                                 !string.IsNullOrWhiteSpace(overrideConfig.ClientSecret);

        if (!hasOverrideOpenApi && HasValidSharingSession(_sharingSession))
            return await GetSharingDeviceStatusAsync(tuyaDeviceId, ct);

        var sw = Stopwatch.StartNew();
        var cfg = overrideConfig ?? _config;
        if (cfg == null || string.IsNullOrWhiteSpace(cfg.ClientId))
            return new DeviceCommandResult(false, "Tuya / Smart Life не подключен.", true, 0);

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

    // =========================================================================
    // TUYA DEVICE SHARING (QR LOGIN — HOME ASSISTANT PROTOCOL, ZERO DEV KEYS!)
    // =========================================================================

    public async Task<TuyaQrStartResult> StartQrLoginAsync(string userCode, CancellationToken ct = default)
    {
        var cleanCode = (userCode ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanCode))
            return new TuyaQrStartResult(false, null, null, "Введите «Код пользователя» (User Code) из приложения Smart Life.");

        var url = $"{SharingLoginBaseUrl}/v1.0/m/life/home-assistant/qrcode/tokens?clientid={Uri.EscapeDataString(SharingClientId)}&usercode={Uri.EscapeDataString(cleanCode)}&schema={Uri.EscapeDataString(SharingSchema)}";
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            using var resp = await _http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var ok = root.TryGetProperty("success", out var sEl) && sEl.ValueKind == JsonValueKind.True;
            if (!resp.IsSuccessStatusCode || !ok)
            {
                var msg = GetStr(root, "msg") ?? $"HTTP {(int)resp.StatusCode}";
                return new TuyaQrStartResult(false, null, null, $"Не удалось создать QR-код: {msg}. Проверьте правильность «Кода пользователя» в Smart Life.");
            }
            string? qrToken = null;
            if (root.TryGetProperty("result", out var resEl) && resEl.ValueKind == JsonValueKind.Object)
                qrToken = GetStr(resEl, "qrcode");

            if (string.IsNullOrWhiteSpace(qrToken))
                return new TuyaQrStartResult(false, null, null, "Tuya вернула пустой QR-токен.");

            var payload = $"tuyaSmart--qrLogin?token={qrToken}";
            return new TuyaQrStartResult(true, qrToken, payload, "Отсканируйте QR-код в приложении Smart Life (значок сканера вверху справа) и нажмите «Подтвердить».");
        }
        catch (Exception ex)
        {
            return new TuyaQrStartResult(false, null, null, $"Ошибка связи с сервером Tuya QR: {ex.Message}");
        }
    }

    public async Task<TuyaQrPollResult> PollQrLoginAsync(string qrToken, string userCode, CancellationToken ct = default)
    {
        var cleanToken = (qrToken ?? string.Empty).Trim();
        var cleanCode = (userCode ?? string.Empty).Trim();
        if (string.IsNullOrWhiteSpace(cleanToken) || string.IsNullOrWhiteSpace(cleanCode))
            return new TuyaQrPollResult(false, false, false, null, "Отсутствует QR-токен или User Code.");

        var url = $"{SharingLoginBaseUrl}/v1.0/m/life/home-assistant/qrcode/tokens/{Uri.EscapeDataString(cleanToken)}?clientid={Uri.EscapeDataString(SharingClientId)}&usercode={Uri.EscapeDataString(cleanCode)}";
        try
        {
            using var resp = await _http.GetAsync(url, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var ok = root.TryGetProperty("success", out var sEl) && sEl.ValueKind == JsonValueKind.True;

            if (!ok)
            {
                var msg = GetStr(root, "msg") ?? "Ожидание сканирования...";
                var msgLower = msg.ToLowerInvariant();
                if (msgLower.Contains("expire") || msgLower.Contains("cancel") || msgLower.Contains("invalid"))
                    return new TuyaQrPollResult(false, false, false, null, $"QR-код истёк или отменён ({msg}). Создайте новый QR-код.");

                return new TuyaQrPollResult(true, false, true, null, "Ожидание подтверждения входа в Smart Life...");
            }

            if (!root.TryGetProperty("result", out var res) || res.ValueKind != JsonValueKind.Object)
                return new TuyaQrPollResult(false, false, false, null, "Пустой результат авторизации Tuya.");

            var accessToken = GetStr(res, "access_token") ?? GetStr(res, "accessToken") ?? "";
            var refreshToken = GetStr(res, "refresh_token") ?? GetStr(res, "refreshToken") ?? "";
            var uid = GetStr(res, "uid") ?? "";
            var endpoint = GetStr(res, "endpoint") ?? "https://apigw.tuyaeu.com";
            if (!endpoint.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !endpoint.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                endpoint = "https://" + endpoint;
            endpoint = endpoint.TrimEnd('/');

            long serverMs = root.TryGetProperty("t", out var tEl) && tEl.ValueKind == JsonValueKind.Number
                ? tEl.GetInt64()
                : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            long expireSec = res.TryGetProperty("expire_time", out var exEl) && exEl.ValueKind == JsonValueKind.Number
                ? exEl.GetInt64()
                : (res.TryGetProperty("expireTime", out var exEl2) && exEl2.ValueKind == JsonValueKind.Number ? exEl2.GetInt64() : 7200);

            if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(refreshToken))
                return new TuyaQrPollResult(false, false, false, null, "Tuya не вернула токены доступа.");

            var session = new TuyaSharingSession(
                UserCode: cleanCode,
                Endpoint: endpoint,
                AccessToken: accessToken,
                RefreshToken: refreshToken,
                Uid: uid,
                ExpireAtUtc: DateTimeOffset.FromUnixTimeMilliseconds(serverMs + expireSec * 1000L));

            return new TuyaQrPollResult(true, true, false, session, "Вход в Smart Life успешно подтверждён!");
        }
        catch (Exception ex)
        {
            return new TuyaQrPollResult(false, false, false, null, $"Ошибка проверки QR-входа: {ex.Message}");
        }
    }

    private async Task<(bool Ok, string Message, List<TuyaCloudDeviceDto> Devices)> DiscoverSharingDevicesAsync(CancellationToken ct)
    {
        var (homesOk, homesRes, homesErr) = await SendSharingRequestAsync(HttpMethod.Get, "/v1.0/m/life/users/homes", null, null, false, ct);
        if (!homesOk)
            return (false, $"Не удалось получить дома Smart Life: {homesErr}. Попробуйте заново войти по QR-коду.", new());

        var homeIds = new List<string>();
        if (homesRes.ValueKind == JsonValueKind.Array)
        {
            foreach (var h in homesRes.EnumerateArray())
            {
                if (h.ValueKind == JsonValueKind.Object && h.TryGetProperty("ownerId", out var oidEl))
                {
                    var hid = oidEl.ValueKind == JsonValueKind.String ? oidEl.GetString() : oidEl.ToString();
                    if (!string.IsNullOrWhiteSpace(hid)) homeIds.Add(hid);
                }
            }
        }

        if (homeIds.Count == 0)
            return (true, "Вход в Smart Life выполнен, но дома не найдены. Добавьте розетку в приложении Smart Life.", new());

        var parsed = new List<TuyaCloudDeviceDto>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var homeId in homeIds)
        {
            var (devOk, devRes, _) = await SendSharingRequestAsync(
                HttpMethod.Get,
                "/v1.0/m/life/ha/home/devices",
                new Dictionary<string, object?> { ["homeId"] = homeId },
                null,
                false,
                ct);
            if (!devOk || devRes.ValueKind != JsonValueKind.Array) continue;

            foreach (var d in devRes.EnumerateArray())
            {
                var id = GetStr(d, "id") ?? GetStr(d, "uuid") ?? "";
                if (string.IsNullOrWhiteSpace(id) || !seenIds.Add(id)) continue;

                var name = GetStr(d, "custom_name");
                if (string.IsNullOrWhiteSpace(name)) name = GetStr(d, "name") ?? $"SmartLife {id[..Math.Min(6, id.Length)]}";
                var productName = GetStr(d, "product_name") ?? "Smart Life Device";
                var tuyaCat = (GetStr(d, "category") ?? "cz").ToLowerInvariant();
                var isOnline = d.TryGetProperty("online", out var onEl) && onEl.ValueKind == JsonValueKind.True;

                var statuses = ExtractStatusDict(d);
                var switchCode = PickSwitchCode(statuses, tuyaCat);
                // Query device specifications to obtain the exact writable switch/start DP (kettles, boilers, fans often use 'start', 'switch', 'power', not 'switch_1')
                var (specSwitch, _) = await ResolveSharingSwitchCodeFromSpecAsync(id, ct);
                if (!string.IsNullOrWhiteSpace(specSwitch))
                {
                    switchCode = specSwitch;
                    _resolvedSwitchCodes[id] = specSwitch;
                }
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
        }

        return (true,
            parsed.Count > 0
                ? $"Подключено по QR Smart Life! Найдено устройств: {parsed.Count}."
                : "Вход в Smart Life выполнен, но устройств пока 0. Сначала добавьте розетку в приложение Smart Life.",
            parsed);
    }

    private async Task<DeviceCommandResult> GetSharingDeviceStatusAsync(string tuyaDeviceId, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var (ok, res, err) = await SendSharingRequestAsync(
            HttpMethod.Get,
            "/v1.0/m/life/ha/devices/detail",
            new Dictionary<string, object?> { ["devIds"] = tuyaDeviceId },
            null,
            false,
            ct);
        sw.Stop();

        if (!ok)
            return new DeviceCommandResult(false, $"Smart Life QR статус: {err}", true, (int)sw.ElapsedMilliseconds);

        JsonElement devEl = default;
        if (res.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in res.EnumerateArray())
            {
                devEl = item;
                break;
            }
        }
        else if (res.ValueKind == JsonValueKind.Object)
        {
            devEl = res;
        }

        if (devEl.ValueKind != JsonValueKind.Object)
            return new DeviceCommandResult(false, "Устройство не найдено в аккаунте Smart Life.", true, (int)sw.ElapsedMilliseconds);

        bool? onlineFlag = null;
        if (devEl.TryGetProperty("online", out var onEl) && (onEl.ValueKind == JsonValueKind.True || onEl.ValueKind == JsonValueKind.False))
            onlineFlag = onEl.GetBoolean();

        if (onlineFlag == false)
            return new DeviceCommandResult(false, "Устройство Smart Life не в сети (отключено от питания или Wi-Fi).", true, (int)sw.ElapsedMilliseconds, MeasuredPowerWatts: 0m, ActualIsOn: false, MeasuredVoltageV: 0m, MeasuredCurrentMa: 0m);

        var tuyaCat = (GetStr(devEl, "category") ?? "cz").ToLowerInvariant();
        var statuses = ExtractStatusDict(devEl);
        var switchCode = _resolvedSwitchCodes.TryGetValue(tuyaDeviceId, out var cachedSw) && statuses.ContainsKey(cachedSw)
            ? cachedSw
            : PickSwitchCode(statuses, tuyaCat);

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

        return new DeviceCommandResult(true, $"Smart Life QR: {stateRu}{powerRu}{voltRu} ({sw.ElapsedMilliseconds} мс).", false, (int)sw.ElapsedMilliseconds,
            MeasuredPowerWatts: powerWatts, ActualIsOn: actualIsOn, MeasuredVoltageV: voltageV, MeasuredCurrentMa: currentMa);
    }

    private async Task<(string? SwitchCode, List<string> AvailableFunctions)> ResolveSharingSwitchCodeFromSpecAsync(string tuyaDeviceId, CancellationToken ct)
    {
        var allFuncs = new List<string>();
        var boolFuncs = new List<string>();
        try
        {
            var (ok, res, _) = await SendSharingRequestAsync(
                HttpMethod.Get,
                $"/v1.1/m/life/{Uri.EscapeDataString(tuyaDeviceId)}/specifications",
                null,
                null,
                false,
                ct);

            if (ok && res.ValueKind == JsonValueKind.Object &&
                res.TryGetProperty("functions", out var fnArr) && fnArr.ValueKind == JsonValueKind.Array)
            {
                foreach (var fn in fnArr.EnumerateArray())
                {
                    var code = GetStr(fn, "code");
                    var type = (GetStr(fn, "type") ?? "").ToLowerInvariant();
                    if (string.IsNullOrWhiteSpace(code)) continue;
                    allFuncs.Add(code);
                    if (type == "boolean")
                        boolFuncs.Add(code);
                }
            }
        }
        catch { }

        if (boolFuncs.Count == 0)
            return (null, allFuncs);

        string[] priority =
        [
            "switch_1", "switch", "start", "power", "switch_power", "power_go",
            "switch_all", "switch_led", "switch_fan", "power_switch", "master_switch"
        ];
        foreach (var p in priority)
        {
            var match = boolFuncs.FirstOrDefault(c => c.Equals(p, StringComparison.OrdinalIgnoreCase));
            if (match != null) return (match, allFuncs);
        }

        var partial = boolFuncs.FirstOrDefault(c =>
            c.Contains("switch", StringComparison.OrdinalIgnoreCase) ||
            c.Contains("power", StringComparison.OrdinalIgnoreCase) ||
            c.Contains("start", StringComparison.OrdinalIgnoreCase));
        return (partial ?? boolFuncs[0], allFuncs);
    }

    private static List<object> BuildSharingCommands(string dpSwitch, string cmdLower, IDictionary<string, object?>? parameters)
    {
        var cmds = new List<object>();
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
        return cmds;
    }

    private async Task<DeviceCommandResult> SendSharingCommandAsync(
        string tuyaDeviceId,
        string switchCode,
        string command,
        IDictionary<string, object?>? parameters,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var dpSwitch = string.IsNullOrWhiteSpace(switchCode) ? "switch_1" : switchCode.Trim();
        if (_resolvedSwitchCodes.TryGetValue(tuyaDeviceId, out var cachedSwitch) &&
            !string.IsNullOrWhiteSpace(cachedSwitch) &&
            dpSwitch.Equals("switch_1", StringComparison.OrdinalIgnoreCase))
        {
            dpSwitch = cachedSwitch;
        }

        var cmdLower = command.ToLowerInvariant();
        var cmds = BuildSharingCommands(dpSwitch, cmdLower, parameters);

        var (ok, _, err) = await SendSharingRequestAsync(
            HttpMethod.Post,
            $"/v1.1/m/thing/{Uri.EscapeDataString(tuyaDeviceId)}/commands",
            null,
            new Dictionary<string, object?> { ["commands"] = cmds },
            false,
            ct);

        string? newlyResolvedSwitch = null;

        // Tuya error 2008 = command or value not support -> auto-discover the real writable DP from device specifications and retry!
        if (!ok && err != null && (err.Contains("2008", StringComparison.OrdinalIgnoreCase) || err.Contains("not support", StringComparison.OrdinalIgnoreCase)))
        {
            var (specSwitch, availFuncs) = await ResolveSharingSwitchCodeFromSpecAsync(tuyaDeviceId, ct);
            var candidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(specSwitch)) candidates.Add(specSwitch);
            foreach (var fallback in new[] { "switch", "start", "power", "switch_1", "switch_power", "power_go", "switch_led", "switch_fan" })
            {
                if (availFuncs.Count == 0 || availFuncs.Any(f => f.Equals(fallback, StringComparison.OrdinalIgnoreCase)))
                    candidates.Add(fallback);
            }

            foreach (var cand in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (cand.Equals(dpSwitch, StringComparison.OrdinalIgnoreCase)) continue;
                var retryCmds = BuildSharingCommands(cand, cmdLower, parameters);
                var (rOk, _, rErr) = await SendSharingRequestAsync(
                    HttpMethod.Post,
                    $"/v1.1/m/thing/{Uri.EscapeDataString(tuyaDeviceId)}/commands",
                    null,
                    new Dictionary<string, object?> { ["commands"] = retryCmds },
                    false,
                    ct);
                if (rOk)
                {
                    ok = true;
                    err = null;
                    dpSwitch = cand;
                    newlyResolvedSwitch = cand;
                    _resolvedSwitchCodes[tuyaDeviceId] = cand;
                    break;
                }
                err = rErr;
            }

            if (!ok)
            {
                sw.Stop();
                var fnHint = availFuncs.Count > 0
                    ? $" (поддерживаемые команды: {string.Join(", ", availFuncs.Take(5))})"
                    : "";
                return new DeviceCommandResult(
                    false,
                    $"Устройство не поддерживает команду «{dpSwitch}»{fnHint}. Возможно, оно управляется только в специальном режиме или снято с базы.",
                    DeviceOffline: false,
                    LatencyMs: (int)sw.ElapsedMilliseconds);
            }
        }

        sw.Stop();

        if (!ok)
        {
            var isOfflineErr = err != null && (err.Contains("2001", StringComparison.OrdinalIgnoreCase) || err.Contains("offline", StringComparison.OrdinalIgnoreCase));
            var humanMsg = isOfflineErr
                ? "Устройство Smart Life не в сети (отключено от питания или Wi-Fi)."
                : $"Smart Life: {err}";
            return new DeviceCommandResult(false, humanMsg, DeviceOffline: isOfflineErr, LatencyMs: (int)sw.ElapsedMilliseconds);
        }

        if (cmdLower is "turn_off" or "unlock")
            return new DeviceCommandResult(true, $"Smart Life выключил устройство ({dpSwitch}) за {sw.ElapsedMilliseconds} мс.", false, (int)sw.ElapsedMilliseconds, MeasuredPowerWatts: 0m, ActualIsOn: false, ResolvedSwitchCode: newlyResolvedSwitch);

        if (sw.ElapsedMilliseconds > 15)
        {
            try { await Task.Delay(450, ct); } catch { }
        }

        decimal? watts = null, volts = null, ampsMa = null;
        try
        {
            var st = await GetSharingDeviceStatusAsync(tuyaDeviceId, ct);
            watts = st.MeasuredPowerWatts;
            volts = st.MeasuredVoltageV;
            ampsMa = st.MeasuredCurrentMa;
        }
        catch { }

        return new DeviceCommandResult(true, $"Smart Life выполнил команду ({dpSwitch}) за {sw.ElapsedMilliseconds} мс.", false, (int)sw.ElapsedMilliseconds,
            MeasuredPowerWatts: watts, ActualIsOn: true, MeasuredVoltageV: volts, MeasuredCurrentMa: ampsMa, ResolvedSwitchCode: newlyResolvedSwitch);
    }

    private async Task RefreshSharingTokenIfNeededAsync(CancellationToken ct, bool force = false)
    {
        var cur = _sharingSession;
        if (!HasValidSharingSession(cur) || (!force && DateTimeOffset.UtcNow < cur!.ExpireAtUtc.AddSeconds(-60)))
            return;

        await _sharingRefreshLock.WaitAsync(ct);
        try
        {
            cur = _sharingSession;
            if (!HasValidSharingSession(cur) || (!force && DateTimeOffset.UtcNow < cur!.ExpireAtUtc.AddSeconds(-60)))
                return;

            var (ok, res, _) = await SendSharingRequestAsync(
                HttpMethod.Get,
                $"/v1.0/m/token/{Uri.EscapeDataString(cur!.RefreshToken)}",
                null,
                null,
                skipRefreshCheck: true,
                ct);

            if (ok && res.ValueKind == JsonValueKind.Object)
            {
                var newAccess = GetStr(res, "accessToken") ?? GetStr(res, "access_token");
                var newRefresh = GetStr(res, "refreshToken") ?? GetStr(res, "refresh_token") ?? cur.RefreshToken;
                var newUid = GetStr(res, "uid") ?? cur.Uid;
                long expireSec = res.TryGetProperty("expireTime", out var ex1) && ex1.ValueKind == JsonValueKind.Number
                    ? ex1.GetInt64()
                    : (res.TryGetProperty("expire_time", out var ex2) && ex2.ValueKind == JsonValueKind.Number ? ex2.GetInt64() : 7200);

                if (!string.IsNullOrWhiteSpace(newAccess))
                {
                    var updated = cur with
                    {
                        AccessToken = newAccess,
                        RefreshToken = newRefresh,
                        Uid = newUid,
                        ExpireAtUtc = DateTimeOffset.UtcNow.AddSeconds(Math.Max(120, expireSec))
                    };
                    _sharingSession = updated;
                    if (_onSharingSessionRefreshed != null)
                    {
                        try { await _onSharingSessionRefreshed(updated); } catch { }
                    }
                }
            }
        }
        finally
        {
            _sharingRefreshLock.Release();
        }
    }

    private async Task<(bool Ok, JsonElement Result, string? Error)> SendSharingRequestAsync(
        HttpMethod method,
        string path,
        Dictionary<string, object?>? queryParams,
        Dictionary<string, object?>? bodyObj,
        bool skipRefreshCheck,
        CancellationToken ct)
    {
        if (!skipRefreshCheck)
            await RefreshSharingTokenIfNeededAsync(ct);

        var session = _sharingSession;
        if (!HasValidSharingSession(session))
            return (false, default, "Сессия Smart Life QR не активна.");

        var rid = Guid.NewGuid().ToString();
        var hashKey = ComputeSharingHashKey(rid, session!.RefreshToken);
        var secret = ComputeSharingSecret(rid, string.Empty, hashKey);

        var queryEncdata = string.Empty;
        var fullUrl = session.Endpoint.TrimEnd('/') + path;
        if (queryParams != null && queryParams.Count > 0)
        {
            var rawQ = JsonSerializer.Serialize(queryParams);
            queryEncdata = AesGcmEncryptSharing(rawQ, secret);
            fullUrl += (fullUrl.Contains('?') ? "&" : "?") + "encdata=" + Uri.EscapeDataString(queryEncdata);
        }

        var bodyEncdata = string.Empty;
        string? bodyPayload = null;
        if (bodyObj != null && bodyObj.Count > 0)
        {
            var rawB = JsonSerializer.Serialize(bodyObj);
            bodyEncdata = AesGcmEncryptSharing(rawB, secret);
            bodyPayload = JsonSerializer.Serialize(new { encdata = bodyEncdata });
        }

        var t = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString();
        var sign = ComputeSharingSign(hashKey, queryEncdata, bodyEncdata, SharingClientId, rid, string.Empty, t, session.AccessToken);

        using var req = new HttpRequestMessage(method, fullUrl);
        req.Headers.TryAddWithoutValidation("X-appKey", SharingClientId);
        req.Headers.TryAddWithoutValidation("X-requestId", rid);
        req.Headers.TryAddWithoutValidation("X-sid", string.Empty);
        req.Headers.TryAddWithoutValidation("X-time", t);
        if (!string.IsNullOrEmpty(session.AccessToken))
            req.Headers.TryAddWithoutValidation("X-token", session.AccessToken);
        req.Headers.TryAddWithoutValidation("X-sign", sign);

        if (bodyPayload != null)
            req.Content = new StringContent(bodyPayload, Encoding.UTF8, "application/json");

        try
        {
            using var resp = await _http.SendAsync(req, ct);
            var text = await resp.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(text);
            var root = doc.RootElement;
            var ok = root.TryGetProperty("success", out var sEl) && sEl.ValueKind == JsonValueKind.True;
            if (!resp.IsSuccessStatusCode || !ok)
            {
                var msg = GetStr(root, "msg") ?? $"HTTP {(int)resp.StatusCode}";
                var code = root.TryGetProperty("code", out var cEl) ? cEl.ToString() : "";
                var isTokenErr = code == "1010" ||
                                 msg.Contains("token invalid", StringComparison.OrdinalIgnoreCase) ||
                                 msg.Contains("token expired", StringComparison.OrdinalIgnoreCase);
                if (!skipRefreshCheck && isTokenErr)
                {
                    await RefreshSharingTokenIfNeededAsync(ct, force: true);
                    return await SendSharingRequestAsync(method, path, queryParams, bodyObj, skipRefreshCheck: true, ct);
                }
                return (false, default, string.IsNullOrEmpty(code) ? msg : $"{msg} (код {code})");
            }

            if (!root.TryGetProperty("result", out var resEl))
                return (true, default, null);

            if (resEl.ValueKind == JsonValueKind.String)
            {
                var encResult = resEl.GetString() ?? "";
                if (string.IsNullOrEmpty(encResult))
                    return (true, default, null);
                var plain = AesGcmDecryptSharing(encResult, secret);
                try
                {
                    using var decDoc = JsonDocument.Parse(plain);
                    return (true, decDoc.RootElement.Clone(), null);
                }
                catch
                {
                    using var strDoc = JsonDocument.Parse(JsonSerializer.Serialize(plain));
                    return (true, strDoc.RootElement.Clone(), null);
                }
            }

            return (true, resEl.Clone(), null);
        }
        catch (Exception ex)
        {
            return (false, default, ex.Message);
        }
    }

    private static Dictionary<string, JsonElement> ExtractStatusDict(JsonElement devEl)
    {
        var statuses = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        if (devEl.TryGetProperty("status", out var stArr) && stArr.ValueKind == JsonValueKind.Array)
        {
            foreach (var s in stArr.EnumerateArray())
            {
                var code = GetStr(s, "code");
                if (!string.IsNullOrWhiteSpace(code) && s.TryGetProperty("value", out var v))
                    statuses[code] = v.Clone();
            }
        }
        return statuses;
    }

    public static string ComputeSharingHashKey(string rid, string refreshToken)
    {
        var hash = MD5.HashData(Encoding.UTF8.GetBytes(rid + refreshToken));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static string ComputeSharingSecret(string rid, string sid, string hashKey)
    {
        var message = hashKey;
        if (!string.IsNullOrEmpty(sid))
        {
            const int mod = 16;
            var len = Math.Min(sid.Length, mod);
            var sb = new StringBuilder(len);
            for (int i = 0; i < len; i++)
                sb.Append(sid[sid[i] % mod]);
            message = $"{hashKey}_{sb}";
        }
        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(rid));
        var hex = Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(message))).ToLowerInvariant();
        return hex[..16];
    }

    public static string AesGcmEncryptSharing(string plainText, string secret16, string? fixedNonce12 = null)
    {
        const string chars = "ABCDEFGHJKMNPQRSTWXYZabcdefhijkmnprstwxyz2345678";
        string nonceStr;
        if (!string.IsNullOrEmpty(fixedNonce12) && fixedNonce12.Length == 12)
        {
            nonceStr = fixedNonce12;
        }
        else
        {
            var buf = new char[12];
            for (int i = 0; i < 12; i++)
                buf[i] = chars[RandomNumberGenerator.GetInt32(chars.Length)];
            nonceStr = new string(buf);
        }

        var nonce = Encoding.UTF8.GetBytes(nonceStr);
        var key = Encoding.UTF8.GetBytes(secret16);
        var plain = Encoding.UTF8.GetBytes(plainText);
        var cipher = new byte[plain.Length];
        var tag = new byte[16];

        using var aes = new AesGcm(key, 16);
        aes.Encrypt(nonce, plain, cipher, tag);

        var cipherWithTag = new byte[cipher.Length + tag.Length];
        Buffer.BlockCopy(cipher, 0, cipherWithTag, 0, cipher.Length);
        Buffer.BlockCopy(tag, 0, cipherWithTag, cipher.Length, tag.Length);

        return Convert.ToBase64String(nonce) + Convert.ToBase64String(cipherWithTag);
    }

    public static string AesGcmDecryptSharing(string cipherBase64, string secret16)
    {
        var raw = Convert.FromBase64String(cipherBase64);
        if (raw.Length < 28)
            throw new CryptographicException("Invalid AES-GCM payload length.");
        var nonce = raw[..12];
        var cipherLen = raw.Length - 12 - 16;
        var cipher = raw[12..(12 + cipherLen)];
        var tag = raw[(12 + cipherLen)..];

        var key = Encoding.UTF8.GetBytes(secret16);
        var plain = new byte[cipherLen];
        using var aes = new AesGcm(key, 16);
        aes.Decrypt(nonce, cipher, tag, plain);
        return Encoding.UTF8.GetString(plain);
    }

    public static string ComputeSharingSign(
        string hashKey,
        string queryEncdata,
        string bodyEncdata,
        string appKey,
        string requestId,
        string sid,
        string timeMs,
        string accessToken)
    {
        var parts = new List<string>(5);
        if (!string.IsNullOrEmpty(appKey)) parts.Add("X-appKey=" + appKey);
        if (!string.IsNullOrEmpty(requestId)) parts.Add("X-requestId=" + requestId);
        if (!string.IsNullOrEmpty(sid)) parts.Add("X-sid=" + sid);
        if (!string.IsNullOrEmpty(timeMs)) parts.Add("X-time=" + timeMs);
        if (!string.IsNullOrEmpty(accessToken)) parts.Add("X-token=" + accessToken);

        var signStr = string.Join("||", parts);
        if (!string.IsNullOrEmpty(queryEncdata)) signStr += queryEncdata;
        if (!string.IsNullOrEmpty(bodyEncdata)) signStr += bodyEncdata;

        using var hmac = new HMACSHA256(Encoding.UTF8.GetBytes(hashKey));
        return Convert.ToHexString(hmac.ComputeHash(Encoding.UTF8.GetBytes(signStr))).ToLowerInvariant();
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
            : ["switch_1", "switch", "start", "power", "switch_power", "power_go", "switch_all", "switch_led", "switch_fan", "power_switch"];

        foreach (var p in preferred)
            if (statuses.ContainsKey(p)) return p;

        var firstBoolSwitch = statuses
            .FirstOrDefault(kv =>
                (kv.Value.ValueKind == JsonValueKind.True || kv.Value.ValueKind == JsonValueKind.False) &&
                (kv.Key.Contains("switch", StringComparison.OrdinalIgnoreCase) ||
                 kv.Key.Contains("power", StringComparison.OrdinalIgnoreCase) ||
                 kv.Key.Equals("start", StringComparison.OrdinalIgnoreCase)))
            .Key;
        return firstBoolSwitch ?? (tuyaCat is "dj" or "dd" ? "switch_led" : (tuyaCat is "bh" ? "start" : (tuyaCat is "fs" or "rs" ? "switch" : "switch_1")));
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
