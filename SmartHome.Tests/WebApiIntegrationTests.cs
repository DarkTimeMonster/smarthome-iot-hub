using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;

namespace SmartHome.Tests;

public class WebApiIntegrationTests : IClassFixture<SmartHomeWebFactory>
{
    private readonly SmartHomeWebFactory _factory;

    public WebApiIntegrationTests(SmartHomeWebFactory factory)
    {
        _factory = factory;
    }

    private HttpClient CreateCookieClient() => _factory.CreateClient(new WebApplicationFactoryClientOptions
    {
        AllowAutoRedirect = false,
        HandleCookies = true
    });

    [Fact]
    public async Task Health_Swagger_Unauth401_And_CookiePreferences_Work()
    {
        var client = CreateCookieClient();

        var healthResp = await client.GetAsync("/health");
        Assert.Equal(HttpStatusCode.OK, healthResp.StatusCode);

        var swaggerResp = await client.GetAsync("/swagger/v1/swagger.json");
        Assert.Equal(HttpStatusCode.OK, swaggerResp.StatusCode);

        var unauthResp = await client.GetAsync("/api/devices");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        // Login as admin and verify Cookie-based UI preferences (sh_prefs)
        var loginResp = await client.PostAsJsonAsync("/api/auth/login", new { login = "admin", password = "Admin123!" });
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);

        var prefSave = await client.PutAsJsonAsync("/api/preferences", new
        {
            theme = "light",
            sidebarCollapsed = true,
            compactCards = false,
            energyPeriodHours = 72,
            notificationsEnabled = true,
            securityAlertsOnly = true
        });
        Assert.Equal(HttpStatusCode.OK, prefSave.StatusCode);
        Assert.Contains(prefSave.Headers.GetValues("Set-Cookie"), c => c.Contains("sh_prefs="));

        var prefGet = await client.GetFromJsonAsync<JsonElement>("/api/preferences");
        Assert.Equal("light", prefGet.GetProperty("theme").GetString());
        Assert.Equal(72, prefGet.GetProperty("energyPeriodHours").GetInt32());
        Assert.True(prefGet.GetProperty("securityAlertsOnly").GetBoolean());
    }

    [Fact]
    public async Task UserCreatesOwnRoom_RealDevice_WebhookIngestion_And_FamilyMemberRBAC403_Work()
    {
        var adminClient = CreateCookieClient();
        Assert.Equal(HttpStatusCode.OK, (await adminClient.PostAsJsonAsync("/api/auth/login", new { login = "admin", password = "Admin123!" })).StatusCode);

        // Starts with 0 pre-created rooms
        var initialRooms = await adminClient.GetFromJsonAsync<JsonElement>("/api/rooms");
        Assert.Equal(0, initialRooms.GetArrayLength());

        // User creates their own room first
        var createRoom = await adminClient.PostAsJsonAsync("/api/rooms", new { name = "Моя комната", floor = 1 });
        Assert.Equal(HttpStatusCode.OK, createRoom.StatusCode);
        var roomId = (await createRoom.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();

        var createDev = await adminClient.PostAsJsonAsync("/api/devices", new
        {
            name = "Shelly Реле Тест",
            roomId,
            category = "Outlet",
            ratedPowerWatts = 100,
            protocol = "Shelly",
            endpointAddress = "http://192.168.1.99",
            settingsJson = "{\"generation\":\"gen2\",\"channel\":\"0\"}"
        });
        Assert.Equal(HttpStatusCode.OK, createDev.StatusCode);
        var devId = (await createDev.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();

        // Create real Webhook sensor and push reading via X-Sensor-Key WITHOUT login cookie!
        var createSen = await adminClient.PostAsJsonAsync("/api/sensors", new
        {
            name = "ESP32 Термометр",
            roomId,
            type = "Temperature",
            unit = "°C",
            minThreshold = 15,
            maxThreshold = 26,
            isSecuritySensor = false,
            sourceProtocol = "Webhook",
            sourceAddress = ""
        });
        Assert.Equal(HttpStatusCode.OK, createSen.StatusCode);
        var apiKey = (await createSen.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("apiKey").GetString();
        Assert.False(string.IsNullOrWhiteSpace(apiKey));

        var anonHardwareClient = CreateCookieClient();
        var req = new HttpRequestMessage(HttpMethod.Post, "/api/ingest/telemetry")
        {
            Content = JsonContent.Create(new { value = 24.3m })
        };
        req.Headers.Add("X-Sensor-Key", apiKey);
        var ingestResp = await anonHardwareClient.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, ingestResp.StatusCode);

        // Storage stats, QR-code network-info & 1-tap client-device endpoints
        Assert.Equal(HttpStatusCode.OK, (await adminClient.GetAsync("/api/hub/storage")).StatusCode);
        var netInfo = await adminClient.GetFromJsonAsync<JsonElement>("/api/hub/network-info");
        Assert.False(string.IsNullOrWhiteSpace(netInfo.GetProperty("primaryLanUrl").GetString()));
        Assert.Contains("<svg", netInfo.GetProperty("qrSvg").GetString());
        var clientDev = await adminClient.GetFromJsonAsync<JsonElement>("/api/hub/client-device");
        Assert.False(string.IsNullOrWhiteSpace(clientDev.GetProperty("suggestedName").GetString()));

        // Cloud DATABASE_URL URI normalizer (Render / Neon / Amvera format)
        var parsedCs = SmartHome.Web.Services.CloudConfigHelper.NormalizePostgresConnectionString(
            "postgres://myuser:p%40ssword@dpg-abc.frankfurt-postgres.render.com:5432/smarthome_db?sslmode=require");
        Assert.Contains("Host=dpg-abc.frankfurt-postgres.render.com", parsedCs);
        Assert.Contains("Database=smarthome_db", parsedCs);
        Assert.Contains("Username=myuser", parsedCs);
        Assert.Contains("Password=p@ssword", parsedCs);
        Assert.Contains("SSL Mode=Require", parsedCs);

        // FamilyMember without explicit CanControl permission gets 403 Forbidden on device control & admin hub settings
        var familyClient = CreateCookieClient();
        Assert.Equal(HttpStatusCode.OK, (await familyClient.PostAsJsonAsync("/api/auth/login", new { login = "family", password = "Family123!" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await familyClient.PostAsJsonAsync($"/api/devices/{devId}/command", new { command = "turn_on" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await familyClient.GetAsync("/api/hub/settings")).StatusCode);
    }

    [Fact]
    public async Task TuyaCloud_Discover_Import_And_ToggleCommand_EndToEnd()
    {
        using var isolatedFactory = new SmartHomeWebFactory();
        isolatedFactory.HttpHandler.Responder = req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/v1.0/token"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"result\":{\"access_token\":\"tok_e2e\",\"uid\":\"eu999\",\"expire_time\":7200}}", System.Text.Encoding.UTF8, "application/json")
                };
            if (url.Contains("/v1.0/users/eu999/devices"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"result\":[{\"id\":\"bf_ty_01\",\"name\":\"Розетка TY\",\"product_name\":\"TY Smart Plug\",\"category\":\"cz\",\"online\":true,\"status\":[{\"code\":\"switch_1\",\"value\":false},{\"code\":\"cur_power\",\"value\":185}]}]}", System.Text.Encoding.UTF8, "application/json")
                };
            if (url.Contains("/v1.0/iot-03/devices/bf_ty_01/commands"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"result\":true}", System.Text.Encoding.UTF8, "application/json")
                };
            if (url.Contains("/v1.0/devices/bf_ty_01/status"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"result\":[{\"code\":\"switch_1\",\"value\":true},{\"code\":\"cur_power\",\"value\":185}]}", System.Text.Encoding.UTF8, "application/json")
                };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        var admin = isolatedFactory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/auth/login", new { login = "admin", password = "Admin123!" })).StatusCode);

        var roomResp = await admin.PostAsJsonAsync("/api/rooms", new { name = "Спальня", floor = 1 });
        var roomId = (await roomResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetInt64();

        var discResp = await admin.PostAsJsonAsync("/api/tuya/discover", new
        {
            region = "eu",
            clientId = "cid_e2e",
            clientSecret = "sec_e2e",
            userUid = "eu999"
        });
        Assert.Equal(HttpStatusCode.OK, discResp.StatusCode);
        var discJson = await discResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(discJson.GetProperty("ok").GetBoolean());
        var devicesArr = discJson.GetProperty("devices");
        Assert.Equal(1, devicesArr.GetArrayLength());

        var settingsJson = await admin.GetFromJsonAsync<JsonElement>("/api/tuya/settings");
        Assert.True(settingsJson.GetProperty("enabled").GetBoolean());
        Assert.True(settingsJson.GetProperty("isConfigured").GetBoolean());
        Assert.True(settingsJson.GetProperty("hasClientSecret").GetBoolean());

        // Subsequent 1-click discovery works with empty body {} — ZERO keys needed!
        var oneClickResp = await admin.PostAsJsonAsync("/api/tuya/discover", new { });
        Assert.Equal(HttpStatusCode.OK, oneClickResp.StatusCode);
        var oneClickJson = await oneClickResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(oneClickJson.GetProperty("ok").GetBoolean());
        Assert.Equal(1, oneClickJson.GetProperty("devices").GetArrayLength());

        var importResp = await admin.PostAsJsonAsync("/api/tuya/import", new
        {
            roomId,
            devices = devicesArr
        });
        Assert.Equal(HttpStatusCode.OK, importResp.StatusCode);
        var importedId = (await importResp.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("devices")[0].GetProperty("id").GetInt64();

        var cmdResp = await admin.PostAsJsonAsync($"/api/devices/{importedId}/command", new { command = "turn_on" });
        Assert.Equal(HttpStatusCode.OK, cmdResp.StatusCode);
        var cmdJson = await cmdResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(cmdJson.GetProperty("ok").GetBoolean());
        Assert.Equal(18.5m, cmdJson.GetProperty("device").GetProperty("currentPowerWatts").GetDecimal());

        // Simulate user turning off the plug PHYSICALLY -> POST /api/devices/sync reads live shadow and detects Off & 0 W!
        isolatedFactory.HttpHandler.Responder = req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/v1.0/token"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"result\":{\"access_token\":\"tok_e2e\",\"uid\":\"eu999\",\"expire_time\":7200}}", System.Text.Encoding.UTF8, "application/json")
                };
            if (url.Contains("/v2.0/cloud/thing/bf_ty_01/shadow/properties"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"result\":{\"properties\":[{\"code\":\"switch_1\",\"value\":false},{\"code\":\"cur_power\",\"value\":0},{\"code\":\"cur_voltage\",\"value\":2156},{\"code\":\"cur_current\",\"value\":0}]}}", System.Text.Encoding.UTF8, "application/json")
                };
            if (url.Contains("/v1.0/devices/bf_ty_01"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"result\":{\"id\":\"bf_ty_01\",\"online\":true,\"category\":\"cz\",\"status\":[{\"code\":\"switch_1\",\"value\":false},{\"code\":\"cur_power\",\"value\":0}]}}", System.Text.Encoding.UTF8, "application/json")
                };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        var syncResp = await admin.PostAsync("/api/devices/sync", null);
        Assert.Equal(HttpStatusCode.OK, syncResp.StatusCode);
        var devAfterSync = await admin.GetFromJsonAsync<JsonElement>($"/api/devices/{importedId}");
        Assert.Equal("Off", devAfterSync.GetProperty("status").GetString());
        Assert.Equal(0m, devAfterSync.GetProperty("currentPowerWatts").GetDecimal());

        // Now simulate user turning the plug BACK ON manually/via Smart Life -> sync detects On, 14.7 W, 215.6 V, 178 mA!
        isolatedFactory.HttpHandler.Responder = req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/v1.0/token"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"result\":{\"access_token\":\"tok_e2e\",\"uid\":\"eu999\",\"expire_time\":7200}}", System.Text.Encoding.UTF8, "application/json")
                };
            if (url.Contains("/v2.0/cloud/thing/bf_ty_01/shadow/properties"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"result\":{\"properties\":[{\"code\":\"switch_1\",\"value\":true},{\"code\":\"cur_power\",\"value\":147},{\"code\":\"cur_voltage\",\"value\":2156},{\"code\":\"cur_current\",\"value\":178}]}}", System.Text.Encoding.UTF8, "application/json")
                };
            if (url.Contains("/v1.0/devices/bf_ty_01/statistics/days"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"result\":{\"days\":{\"20261207\":\"0.25\"}}}", System.Text.Encoding.UTF8, "application/json")
                };
            if (url.Contains("/v1.0/devices/bf_ty_01/statistics/total"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"result\":{\"total\":\"11.92\"}}", System.Text.Encoding.UTF8, "application/json")
                };
            if (url.Contains("/v1.0/devices/bf_ty_01"))
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"success\":true,\"result\":{\"id\":\"bf_ty_01\",\"online\":true,\"category\":\"cz\",\"status\":[{\"code\":\"switch_1\",\"value\":true},{\"code\":\"cur_power\",\"value\":147}]}}", System.Text.Encoding.UTF8, "application/json")
                };
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsync("/api/devices/sync", null)).StatusCode);
        var devBackOn = await admin.GetFromJsonAsync<JsonElement>($"/api/devices/{importedId}");
        Assert.Equal("On", devBackOn.GetProperty("status").GetString());
        Assert.Equal(14.7m, devBackOn.GetProperty("currentPowerWatts").GetDecimal());

        // PMR Tariff setting & real Today kWh (0.25 kWh * 1.40 руб. ПМР = 0.35 руб. ПМР)
        Assert.Equal(HttpStatusCode.OK, (await admin.PostAsJsonAsync("/api/hub/tariff", new { tariff = 1.40m, currencyLabel = "руб. ПМР" })).StatusCode);
        var enJson = await admin.GetFromJsonAsync<JsonElement>("/api/energy?hours=24");
        Assert.Equal(0.25m, enJson.GetProperty("totalKwh24h").GetDecimal());
        Assert.Equal(0.35m, enJson.GetProperty("estimatedDailyCostRub").GetDecimal());
        Assert.Equal("руб. ПМР", enJson.GetProperty("currencyLabel").GetString());

        // Timezone sync + schedule scenario auto-normalization (9:5 -> 09:05 & TriggerType -> Schedule)
        var tzResp = await admin.PostAsJsonAsync("/api/hub/timezone", new { offsetMinutes = 120 });
        Assert.Equal(HttpStatusCode.OK, tzResp.StatusCode);
        Assert.Equal(120, (await tzResp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("offsetMinutes").GetInt32());

        var schedGraph = JsonSerializer.Serialize(new
        {
            nodes = new object[]
            {
                new { id = "n1", type = "trigger_schedule", label = "Таймер", x = 60, y = 100, config = new Dictionary<string, object?> { ["time"] = "9:5" } },
                new { id = "n2", type = "action_device", label = "Розетка", x = 320, y = 100, config = new Dictionary<string, object?> { ["deviceId"] = importedId, ["command"] = "turn_off" } }
            },
            edges = new object[] { new { id = "e1", source = "n1", sourcePort = "out", target = "n2" } }
        });
        var scResp = await admin.PostAsJsonAsync("/api/scenarios", new
        {
            name = "Выключить утром",
            description = "",
            triggerType = "Manual",
            scheduleTime = (string?)null,
            isEnabled = true,
            flowGraphJson = schedGraph
        });
        Assert.Equal(HttpStatusCode.OK, scResp.StatusCode);
        var scJson = await scResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Schedule", scJson.GetProperty("triggerType").GetString());
        Assert.Equal("09:05", scJson.GetProperty("scheduleTime").GetString());

        // Non-admin cannot access Tuya Cloud credentials
        var family = isolatedFactory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        Assert.Equal(HttpStatusCode.OK, (await family.PostAsJsonAsync("/api/auth/login", new { login = "family", password = "Family123!" })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await family.GetAsync("/api/tuya/settings")).StatusCode);
    }
}
