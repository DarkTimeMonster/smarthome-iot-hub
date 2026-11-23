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
}
