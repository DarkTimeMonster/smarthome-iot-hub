using System.Net;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;
using Microsoft.EntityFrameworkCore;
using SmartHome.Application.DTOs;
using SmartHome.Application.Services;
using SmartHome.DeviceGateway;
using SmartHome.Domain.Entities;
using SmartHome.Domain.Enums;
using SmartHome.Domain.Interfaces;

namespace SmartHome.Tests;

public class CoreServicesAndFlowEngineTests
{
    private static (EventAndNotificationService Events, AuthService Auth, DeviceService Devices,
        VisualFlowEngineService Flow, SensorService Sensors, AnalyticsReportService Analytics,
        StorageAndHubService Hub, RealDeviceGateway Gateway, TestHttpTransportHandler Http,
        NullRealtimeNotifier Notifier) CreateServices(DAL.SmartHomeDbContext db)
    {
        var notifier = new NullRealtimeNotifier();
        var mqtt = new RealMqttClientManager();
        var handler = new TestHttpTransportHandler();
        var gateway = new RealDeviceGateway(mqtt, new HttpClient(handler));
        var events = new EventAndNotificationService(db, notifier);
        var auth = new AuthService(db, events);
        var devices = new DeviceService(db, gateway, events, notifier);
        var flow = new VisualFlowEngineService(db, devices, events, notifier);
        var sensors = new SensorService(db, events, flow, devices, gateway, mqtt, notifier);
        var analytics = new AnalyticsReportService(db, events);
        var hub = new StorageAndHubService(db, mqtt, events);
        return (events, auth, devices, flow, sensors, analytics, hub, gateway, handler, notifier);
    }

    [Fact]
    public async Task CleanStartup_HasZeroRooms_ZeroFakeDevices_And_TwoCleanRoles()
    {
        await using var db = await TestDbFactory.CreateCleanSeededAsync();
        Assert.Empty(await db.Rooms.ToListAsync());
        Assert.Empty(await db.Devices.ToListAsync());
        Assert.Empty(await db.Sensors.ToListAsync());
        Assert.Empty(await db.SensorReadings.ToListAsync());
        Assert.Empty(await db.EnergyMetrics.ToListAsync());
        Assert.Empty(await db.AutomationScenarios.ToListAsync());
        Assert.Equal(2, await db.Users.CountAsync());
    }

    [Fact]
    public async Task RealDeviceDrivers_Shelly_Tasmota_ESPHome_And_JsonPath_Work()
    {
        await using var db = await TestDbFactory.CreateCleanSeededAsync();
        var (_, _, devices, _, _, _, _, gateway, http, _) = CreateServices(db);
        var room = await devices.CreateRoomAsync(new RoomCreateDto("Гостиная", 1), 1);

        // 1. Shelly Gen2 RPC
        var shelly = await devices.CreateDeviceAsync(new DeviceCreateUpdateDto(
            "Реле Shelly Plus 1PM", room.Id, DeviceCategory.Outlet, false, false, 0m,
            Protocol: "Shelly", EndpointAddress: "http://192.168.1.50", SettingsJson: "{\"generation\":\"gen2\",\"channel\":\"0\"}"), 1);
        Assert.True(shelly.IsOnline);

        var (okOn, _, updated) = await devices.ExecuteCommandAsync(shelly.Id, new DeviceCommandDto("turn_on"), 1);
        Assert.True(okOn);
        Assert.Equal(42.5m, updated!.CurrentPowerWatts); // real apower parsed from Shelly JSON response!
        Assert.Contains(http.CapturedRequests, r => r.Url == "http://192.168.1.50/rpc/Switch.Set?id=0&on=true");

        // 2. Tasmota HTTP
        var tasmota = await devices.CreateDeviceAsync(new DeviceCreateUpdateDto(
            "Лампа Tasmota", room.Id, DeviceCategory.Lighting, true, false, 15m,
            Protocol: "Tasmota", EndpointAddress: "http://192.168.1.55", SettingsJson: "{\"relayIndex\":\"1\"}"), 1);
        await devices.ExecuteCommandAsync(tasmota.Id, new DeviceCommandDto("set_light", Brightness: 70), 1);
        Assert.Contains(http.CapturedRequests, r => r.Url == "http://192.168.1.55/cm?cmnd=Dimmer%2070");

        // 3. Unreachable device returns genuine offline error
        http.Responder = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        var (okFail, errMsg, devFail) = await devices.ExecuteCommandAsync(shelly.Id, new DeviceCommandDto("turn_off"), 1);
        Assert.False(okFail);
        Assert.Contains("503", errMsg);
        Assert.False(devFail!.IsOnline);
        Assert.Equal(DeviceStatus.Unavailable, devFail.Status);

        // 4. Nested JSONPath extraction (e.g. Open-Meteo / Shelly / Tasmota)
        var sampleJson = "{\"current\":{\"temperature_2m\":18.6},\"AM2301\":{\"Humidity\":54.2}}";
        Assert.Equal(18.6m, RealDeviceGateway.ExtractNumericValue(sampleJson, "current.temperature_2m"));
        Assert.Equal(54.2m, RealDeviceGateway.ExtractNumericValue(sampleJson, "AM2301.Humidity"));

        // 5. Open-Meteo HTTP 429 fallback to MET Norway
        http.Responder = req =>
        {
            var u = req.RequestUri!.ToString();
            if (u.Contains("api.open-meteo.com", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            if (u.Contains("api.met.no", StringComparison.OrdinalIgnoreCase))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"properties\":{\"timeseries\":[{\"data\":{\"instant\":{\"details\":{\"air_temperature\":7.4,\"relative_humidity\":68}}}}]}}", Encoding.UTF8, "application/json")
                };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        var (wOk, wVal, wMsg) = await gateway.PollHttpSensorAsync(
            "https://api.open-meteo.com/v1/forecast?latitude=46.84&longitude=29.64&current=temperature_2m",
            "current.temperature_2m");
        Assert.True(wOk);
        Assert.Equal(7.4m, wVal);
        Assert.Contains("MET Norway", wMsg);
    }

    [Fact]
    public async Task RealSensorWebhook_Deduplication_VisualFlowBranching_And_RecorderPurge()
    {
        await using var db = await TestDbFactory.CreateCleanSeededAsync();
        var (_, _, devices, flow, sensors, _, hub, _, _, _) = CreateServices(db);
        var room = await devices.CreateRoomAsync(new RoomCreateDto("Прихожая", 1), 1);

        var lamp = await devices.CreateDeviceAsync(new DeviceCreateUpdateDto(
            "Свет прихожей", room.Id, DeviceCategory.Lighting, true, false, 20m,
            "HttpWebhook", "http://192.168.1.80/light"), 1);

        var motion = await sensors.CreateSensorAsync(new SensorCreateUpdateDto(
            "ESP32 Движение", room.Id, SensorType.Motion, "событие", null, 0.5m, true, "Webhook", ""), 1);
        var lux = await sensors.CreateSensorAsync(new SensorCreateUpdateDto(
            "ESP32 Люксметр", room.Id, SensorType.Luminance, "лк", null, null, false, "Webhook", ""), 1);

        Assert.False(string.IsNullOrWhiteSpace(motion.ApiKey));

        // Create Node-RED scenario with conditional true/false branch
        var graphJson = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "n1", type = "trigger_sensor", label = "Движение", x = 50, y = 100, config = new Dictionary<string, object?> { ["sensorId"] = motion.Id, ["operator"] = ">=", ["threshold"] = 1 } },
                new { id = "n2", type = "cond_threshold", label = "Темно < 150?", x = 300, y = 100, config = new Dictionary<string, object?> { ["sensorId"] = lux.Id, ["operator"] = "<", ["threshold"] = 150 } },
                new { id = "n3", type = "action_light", label = "Вкл свет", x = 560, y = 50, config = new Dictionary<string, object?> { ["deviceId"] = lamp.Id, ["command"] = "turn_on", ["brightness"] = 90 } },
                new { id = "n4", type = "action_log", label = "Свет не нужен", x = 560, y = 170, config = new Dictionary<string, object?> { ["title"] = "Пропущено", ["message"] = "Достаточно светло" } }
            },
            edges = new object[]
            {
                new { id = "e1", source = "n1", sourcePort = "out", target = "n2" },
                new { id = "e2", source = "n2", sourcePort = "true", target = "n3" },
                new { id = "e3", source = "n2", sourcePort = "false", target = "n4" }
            }
        });
        await flow.SaveScenarioAsync(new ScenarioSaveDto(null, "Автосвет", "", ScenarioTriggerType.SensorEvent, null, true, graphJson), 1);

        // Push real webhook readings via ApiKey + verify deduplication (two identical lux readings -> only 1 row persisted!)
        await sensors.RecordReadingByApiKeyAsync(lux.ApiKey, 80m, triggerScenarios: false);
        await sensors.RecordReadingByApiKeyAsync(lux.ApiKey, 80m, triggerScenarios: false);
        Assert.Equal(1, await db.SensorReadings.CountAsync(r => r.SensorId == lux.Id));

        // Push motion via ApiKey -> TRUE branch turns lamp ON!
        var (_, _, flowsDark) = await sensors.RecordReadingByApiKeyAsync(motion.ApiKey, 1m, triggerScenarios: true);
        Assert.Single(flowsDark);
        Assert.Contains(flowsDark[0].Steps, s => s.NodeType == "cond_threshold" && s.Status == "true");
        Assert.Equal(DeviceStatus.On, (await db.Devices.AsNoTracking().FirstAsync(d => d.Id == lamp.Id)).Status);

        // Recorder Purge removes readings older than RetentionDays
        db.SensorReadings.Add(new SensorReading { SensorId = lux.Id, Value = 55m, RecordedAt = DateTimeOffset.UtcNow.AddDays(-25) });
        await db.SaveChangesAsync();
        var purged = await hub.PurgeExpiredDataAsync(1);
        Assert.Equal(1, purged.DeletedReadings);
    }

    [Fact]
    public async Task Analytics_Excel_Csv_And_BackupRestore_Work()
    {
        await using var db = await TestDbFactory.CreateCleanSeededAsync();
        var (events, _, devices, _, _, analytics, _, _, _, _) = CreateServices(db);
        var room = await devices.CreateRoomAsync(new RoomCreateDto("Кухня", 1), 1);
        var dev = await devices.CreateDeviceAsync(new DeviceCreateUpdateDto("Розетка Shelly", room.Id, DeviceCategory.Outlet, false, false, 100m, "Shelly", "http://192.168.1.50"), 1);

        // Two samples of 40W in the same hour must average to 40W (NOT sum to 80W!)
        var now = DateTimeOffset.UtcNow;
        db.EnergyMetrics.AddRange(
            new EnergyMetric { DeviceId = dev.Id, PowerWatts = 40m, ConsumedKwh = 0.01m, RecordedAt = now.AddMinutes(-2) },
            new EnergyMetric { DeviceId = dev.Id, PowerWatts = 40m, ConsumedKwh = 0.01m, RecordedAt = now.AddMinutes(-1) });
        await db.SaveChangesAsync();
        var energySummary = await analytics.GetEnergyAnalyticsAsync(24);
        Assert.Equal(24, energySummary.HourlyDynamics.Count);
        var activeBucket = Assert.Single(energySummary.HourlyDynamics, p => p.TotalWatts > 0m);
        Assert.Equal(40m, activeBucket.TotalWatts);

        var xlsxBytes = await analytics.ExportExcelReportAsync();
        using (var ms = new MemoryStream(xlsxBytes))
        using (var wb = new XLWorkbook(ms))
        {
            Assert.Equal(5, wb.Worksheets.Count);
            Assert.NotNull(wb.Worksheet("Устройства"));
        }

        var csvBytes = await analytics.ExportCsvReportAsync("devices");
        Assert.Equal(0xEF, csvBytes[0]);
        Assert.Contains("Розетка Shelly", Encoding.UTF8.GetString(csvBytes));

        var tmpDir = Path.Combine(Path.GetTempPath(), "SmartHomeBackupV2_" + Guid.NewGuid());
        try
        {
            var backupSvc = new BackupService(db, events, tmpDir, "InMemory");
            var created = await backupSvc.CreateBackupAsync(1);
            Assert.EndsWith(".json", created.FileName);
            var (okRestore, _) = await backupSvc.RestoreFromJsonBackupAsync(created.FileName, 1);
            Assert.True(okRestore);
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, true);
        }
    }

    [Fact]
    public async Task TuyaCloudClient_SignsRequests_DiscoversDevices_And_SendsCommands()
    {
        Assert.Equal("https://openapi.tuyaeu.com", TuyaCloudClient.GetBaseUrl("eu"));
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", TuyaCloudClient.Sha256Hex(""));
        var sampleSig = TuyaCloudClient.HmacSha256UpperHex("payload", "secret");
        Assert.Equal(64, sampleSig.Length);
        Assert.Equal(sampleSig.ToUpperInvariant(), sampleSig);

        var httpHandler = new TestHttpTransportHandler();
        var seenAuthHeaders = new List<(string Url, bool HasSign, bool HasToken)>();
        httpHandler.Responder = req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            seenAuthHeaders.Add((url, req.Headers.Contains("sign") && req.Headers.Contains("client_id"), req.Headers.Contains("access_token")));

            if (url.Contains("/v1.0/token"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"success\":true,\"result\":{\"access_token\":\"tok_test_123\",\"uid\":\"eu123\",\"expire_time\":7200}}",
                        Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("/v1.0/users/eu123/devices"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"success\":true,\"result\":[{\"id\":\"bfplug001\",\"name\":\"Умная розетка TY\",\"product_name\":\"Smart Plug 16A\",\"category\":\"cz\",\"online\":true,\"status\":[{\"code\":\"switch_1\",\"value\":false},{\"code\":\"cur_power\",\"value\":425}]}]}",
                        Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("/v1.0/iot-03/devices/bfplug001/commands"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"result\":true}", Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("/v1.0/devices/bfplug001/status"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"success\":true,\"result\":[{\"code\":\"switch_1\",\"value\":true},{\"code\":\"cur_power\",\"value\":425}]}",
                        Encoding.UTF8, "application/json")
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var tuya = new TuyaCloudClient(new HttpClient(httpHandler));
        var cfg = new TuyaCloudConfig("eu", "test_client_id", "test_client_secret", "eu123");

        var (ok, _, list) = await tuya.DiscoverDevicesAsync(cfg);
        Assert.True(ok);
        var plug = Assert.Single(list);
        Assert.Equal("bfplug001", plug.DeviceId);
        Assert.Equal("Outlet", plug.SuggestedCategory);
        Assert.Equal("switch_1", plug.SwitchCode);
        Assert.Equal(0m, plug.PowerWatts); // Plug is OFF (switch_1=false) so stale cur_power is clamped to 0 W!

        tuya.Configure(cfg);
        var cmdRes = await tuya.SendCommandAsync("bfplug001", "switch_1", "turn_on");
        Assert.True(cmdRes.Success);
        Assert.Equal(true, cmdRes.ActualIsOn);
        Assert.Equal(42.5m, cmdRes.MeasuredPowerWatts);

        var offRes = await tuya.SendCommandAsync("bfplug001", "switch_1", "turn_off");
        Assert.True(offRes.Success);
        Assert.Equal(false, offRes.ActualIsOn);
        Assert.Equal(0m, offRes.MeasuredPowerWatts);

        Assert.Contains(httpHandler.CapturedRequests, r =>
            r.Method == HttpMethod.Post &&
            r.Url.Contains("/v1.0/iot-03/devices/bfplug001/commands") &&
            r.Body != null && r.Body.Contains("\"switch_1\"") && r.Body.Contains("true"));
        Assert.All(seenAuthHeaders, h => Assert.True(h.HasSign));
        Assert.Contains(seenAuthHeaders, h => h.Url.Contains("/commands") && h.HasToken);
    }

    [Fact]
    public async Task TuyaSharingQrLogin_EncryptsAesGcm_DiscoversDevices_And_ControlsPlug()
    {
        // 1. Verify AES-128-GCM & HMAC-SHA256 helpers round-trip cleanly
        var rid = "11111111-2222-3333-4444-555555555555";
        var refreshTok = "rt_test_secret_999";
        var hashKey = TuyaCloudClient.ComputeSharingHashKey(rid, refreshTok);
        var secret16 = TuyaCloudClient.ComputeSharingSecret(rid, "", hashKey);
        Assert.Equal(32, hashKey.Length);
        Assert.Equal(16, secret16.Length);
        var enc = TuyaCloudClient.AesGcmEncryptSharing("{\"homeId\":\"777\"}", secret16);
        Assert.Equal("{\"homeId\":\"777\"}", TuyaCloudClient.AesGcmDecryptSharing(enc, secret16));

        // 2. Full mocked Smart Life QR flow (no iot.tuya.com developer keys!)
        var pollCount = 0;
        var http = new TestHttpTransportHandler();
        http.Responder = req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/v1.0/m/life/home-assistant/qrcode/tokens?") && req.Method == HttpMethod.Post)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"t\":1735000000000,\"result\":{\"qrcode\":\"EU_QR_999\"}}", Encoding.UTF8, "application/json")
                };
            }
            if (url.Contains("/v1.0/m/life/home-assistant/qrcode/tokens/EU_QR_999"))
            {
                pollCount++;
                if (pollCount == 1)
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent("{\"success\":false,\"code\":2406,\"msg\":\"waiting\"}", Encoding.UTF8, "application/json")
                    };
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        "{\"success\":true,\"t\":1735000005000,\"result\":{\"access_token\":\"at_qr_1\",\"refresh_token\":\"" + refreshTok + "\",\"expire_time\":7200,\"uid\":\"eu_user_1\",\"endpoint\":\"https://apigw.tuyaeu.com\"}}",
                        Encoding.UTF8, "application/json")
                };
            }

            // Authenticated Sharing API requests carry X-requestId, X-token, X-sign
            Assert.True(req.Headers.Contains("X-appKey"));
            Assert.True(req.Headers.Contains("X-requestId"));
            Assert.True(req.Headers.Contains("X-sign"));
            var reqRid = req.Headers.GetValues("X-requestId").First();
            var hk = TuyaCloudClient.ComputeSharingHashKey(reqRid, refreshTok);
            var sec = TuyaCloudClient.ComputeSharingSecret(reqRid, "", hk);

            string EncryptResult(string json) =>
                JsonSerializer.Serialize(new { success = true, t = 1735000010000L, result = TuyaCloudClient.AesGcmEncryptSharing(json, sec) });

            if (url.Contains("/v1.0/m/life/users/homes"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(EncryptResult("[{\"ownerId\":\"777\",\"name\":\"Мой дом\"}]"), Encoding.UTF8, "application/json")
                };
            if (url.Contains("/v1.0/m/life/ha/home/devices"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(EncryptResult("[{\"id\":\"bf11b390317ee528d7omht\",\"name\":\"PNI-WP800\",\"product_name\":\"Smart Plug\",\"category\":\"cz\",\"online\":true,\"status\":[{\"code\":\"switch_1\",\"value\":true},{\"code\":\"cur_power\",\"value\":147},{\"code\":\"cur_voltage\",\"value\":2156},{\"code\":\"cur_current\",\"value\":178}]}]"), Encoding.UTF8, "application/json")
                };
            if (url.Contains("/v1.1/m/thing/bf11b390317ee528d7omht/commands"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(EncryptResult("true"), Encoding.UTF8, "application/json")
                };
            if (url.Contains("/v1.0/m/life/ha/devices/detail"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(EncryptResult("[{\"id\":\"bf11b390317ee528d7omht\",\"category\":\"cz\",\"online\":true,\"status\":[{\"code\":\"switch_1\",\"value\":true},{\"code\":\"cur_power\",\"value\":147},{\"code\":\"cur_voltage\",\"value\":2156},{\"code\":\"cur_current\",\"value\":178}]}]"), Encoding.UTF8, "application/json")
                };

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var tuya = new TuyaCloudClient(new HttpClient(http));
        var start = await tuya.StartQrLoginAsync("ab12cd34");
        Assert.True(start.Ok);
        Assert.Equal("EU_QR_999", start.QrToken);
        Assert.Equal("tuyaSmart--qrLogin?token=EU_QR_999", start.QrPayload);

        var pollPending = await tuya.PollQrLoginAsync(start.QrToken!, "ab12cd34");
        Assert.True(pollPending.Ok);
        Assert.False(pollPending.Confirmed);
        Assert.True(pollPending.Pending);

        var pollDone = await tuya.PollQrLoginAsync(start.QrToken!, "ab12cd34");
        Assert.True(pollDone.Ok);
        Assert.True(pollDone.Confirmed);
        Assert.NotNull(pollDone.Session);

        tuya.ConfigureSharing(pollDone.Session);
        Assert.True(tuya.IsReady);

        var (ok, _, devs) = await tuya.DiscoverDevicesAsync();
        Assert.True(ok);
        var pni = Assert.Single(devs);
        Assert.Equal("PNI-WP800", pni.Name);
        Assert.Equal(14.7m, pni.PowerWatts);

        var cmdOn = await tuya.SendCommandAsync(pni.DeviceId, "switch_1", "turn_on");
        Assert.True(cmdOn.Success);
        Assert.Equal(14.7m, cmdOn.MeasuredPowerWatts);
        Assert.Equal(215.6m, cmdOn.MeasuredVoltageV);
        Assert.Equal(178m, cmdOn.MeasuredCurrentMa);

        var cmdOff = await tuya.SendCommandAsync(pni.DeviceId, "switch_1", "turn_off");
        Assert.True(cmdOff.Success);
        Assert.Equal(0m, cmdOff.MeasuredPowerWatts);
        Assert.Equal(false, cmdOff.ActualIsOn);
    }

    [Fact]
    public async Task TuyaSharing_Code2008_AutoDiscoversSpecFunction_And_Retries()
    {
        var sentCodes = new List<string>();
        var handler = new TestHttpTransportHandler();
        handler.Responder = req =>
        {
            var path = req.RequestUri!.AbsolutePath;
            var rid = req.Headers.GetValues("X-requestId").First();
            var hashKey = TuyaCloudClient.ComputeSharingHashKey(rid, "refresh-kettle");
            var secret = TuyaCloudClient.ComputeSharingSecret(rid, "", hashKey);

            HttpResponseMessage JsonResp(string json) => new(HttpStatusCode.OK)
            {
                Content = new StringContent(json, Encoding.UTF8, "application/json")
            };

            if (path.EndsWith("/v1.1/m/life/kettle01/specifications"))
            {
                var specJson = """{"functions":[{"code":"start","type":"Boolean","values":"{}"},{"code":"temp_set","type":"Integer","values":"{}"}],"status":[]}""";
                var enc = TuyaCloudClient.AesGcmEncryptSharing(specJson, secret);
                return JsonResp(JsonSerializer.Serialize(new { success = true, result = enc }));
            }

            if (path.EndsWith("/v1.1/m/thing/kettle01/commands"))
            {
                var rawBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
                using var bDoc = JsonDocument.Parse(rawBody);
                var dec = TuyaCloudClient.AesGcmDecryptSharing(bDoc.RootElement.GetProperty("encdata").GetString()!, secret);
                using var cDoc = JsonDocument.Parse(dec);
                var code = cDoc.RootElement.GetProperty("commands")[0].GetProperty("code").GetString()!;
                sentCodes.Add(code);

                if (code == "switch_1")
                    return JsonResp("""{"success":false,"code":"2008","msg":"command or value not support"}""");

                var encOk = TuyaCloudClient.AesGcmEncryptSharing("true", secret);
                return JsonResp(JsonSerializer.Serialize(new { success = true, result = encOk }));
            }

            if (path.EndsWith("/v1.0/m/life/ha/devices/detail"))
            {
                var detailJson = """[{"id":"kettle01","name":"Чайник","category":"bh","online":true,"status":[{"code":"start","value":true}]}]""";
                var enc = TuyaCloudClient.AesGcmEncryptSharing(detailJson, secret);
                return JsonResp(JsonSerializer.Serialize(new { success = true, result = enc }));
            }

            return JsonResp("""{"success":true,"result":{}}""");
        };

        var tuya = new TuyaCloudClient(new HttpClient(handler));
        tuya.ConfigureSharing(new TuyaSharingSession("U1", "https://apigw.tuyaeu.com", "acc-1", "refresh-kettle", "uid-1", DateTimeOffset.UtcNow.AddHours(2)));

        var res = await tuya.SendCommandAsync("kettle01", "switch_1", "turn_on");
        Assert.True(res.Success);
        Assert.Equal("start", res.ResolvedSwitchCode);
        Assert.Equal(["switch_1", "start"], sentCodes);
    }

    [Fact]
    public async Task EnergyAnalytics_SupportsDayWeekMonthYearAndAllTimePeriods()
    {
        await using var db = await TestDbFactory.CreateCleanSeededAsync();
        var room = new SmartHome.Domain.Entities.Room { Name = "Кухня", Floor = 1 };
        db.Rooms.Add(room);
        await db.SaveChangesAsync();

        var dev = new SmartHome.Domain.Entities.Device
        {
            Name = "PNI-WP800",
            RoomId = room.Id,
            Category = SmartHome.Domain.Enums.DeviceCategory.Outlet,
            Protocol = "TuyaCloud",
            EndpointAddress = "dev1",
            IsOnline = true,
            Status = SmartHome.Domain.Enums.DeviceStatus.On,
            CurrentPowerWatts = 150m,
            SettingsJson = """{"tuyaTodayKwh":0.42,"tuyaTotalKwh":12.5}"""
        };
        db.Devices.Add(dev);
        await db.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow;
        db.EnergyMetrics.AddRange(
            new SmartHome.Domain.Entities.EnergyMetric { DeviceId = dev.Id, PowerWatts = 150m, ConsumedKwh = 0.15m, RecordedAt = now.AddHours(-2) },
            new SmartHome.Domain.Entities.EnergyMetric { DeviceId = dev.Id, PowerWatts = 120m, ConsumedKwh = 0.60m, RecordedAt = now.AddDays(-3) },
            new SmartHome.Domain.Entities.EnergyMetric { DeviceId = dev.Id, PowerWatts = 100m, ConsumedKwh = 1.25m, RecordedAt = now.AddDays(-20) },
            new SmartHome.Domain.Entities.EnergyMetric { DeviceId = dev.Id, PowerWatts = 90m, ConsumedKwh = 2.00m, RecordedAt = now.AddMonths(-3) }
        );
        await db.SaveChangesAsync();

        var events = new EventAndNotificationService(db, new NullRealtimeNotifier());
        var analytics = new AnalyticsReportService(db, events);

        var day = await analytics.GetEnergyAnalyticsAsync("day");
        Assert.Equal("day", day.Period);
        Assert.Equal(24, day.HourlyDynamics.Count);
        Assert.True(day.TotalKwh24h >= 0.42m);

        var week = await analytics.GetEnergyAnalyticsAsync("week");
        Assert.Equal("week", week.Period);
        Assert.Equal(7, week.HourlyDynamics.Count);
        Assert.Equal(0.75m, week.TotalKwh24h);

        var month = await analytics.GetEnergyAnalyticsAsync("month");
        Assert.Equal("month", month.Period);
        Assert.Equal(30, month.HourlyDynamics.Count);
        Assert.Equal(2.00m, month.TotalKwh24h);

        var year = await analytics.GetEnergyAnalyticsAsync("year");
        Assert.Equal("year", year.Period);
        Assert.Equal(12, year.HourlyDynamics.Count);
        Assert.Equal(4.00m, year.TotalKwh24h);

        var all = await analytics.GetEnergyAnalyticsAsync("all");
        Assert.Equal("all", all.Period);
        Assert.True(all.HourlyDynamics.Count >= 3);
        Assert.Equal(12.5m, all.TotalKwh24h); // uses real Tuya lifetime total when higher than partial DB rows
    }
}
