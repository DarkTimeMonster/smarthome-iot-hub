using System.Net;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using SmartHome.DAL;
using SmartHome.DeviceGateway;
using SmartHome.Domain.Entities;
using SmartHome.Domain.Interfaces;

namespace SmartHome.Tests;

public class NullRealtimeNotifier : IRealtimeNotifier
{
    public List<(string EventName, object Payload)> Sent { get; } = new();
    public Task NotifyDeviceUpdatedAsync(object payload, CancellationToken ct = default) { Sent.Add(("DeviceUpdated", payload)); return Task.CompletedTask; }
    public Task NotifySensorUpdatedAsync(object payload, CancellationToken ct = default) { Sent.Add(("SensorUpdated", payload)); return Task.CompletedTask; }
    public Task NotifySecurityUpdatedAsync(object payload, CancellationToken ct = default) { Sent.Add(("SecurityUpdated", payload)); return Task.CompletedTask; }
    public Task NotifyScenarioTraceAsync(object payload, CancellationToken ct = default) { Sent.Add(("ScenarioTrace", payload)); return Task.CompletedTask; }
    public Task NotifyEventCreatedAsync(object payload, CancellationToken ct = default) { Sent.Add(("EventCreated", payload)); return Task.CompletedTask; }
}

/// <summary>
/// Deterministic HTTP transport stub ONLY inside SmartHome.Tests so unit/integration tests
/// can verify real Shelly/Tasmota/ESPHome/HTTP protocol formatting without hitting external hosts.
/// </summary>
public class TestHttpTransportHandler : HttpMessageHandler
{
    public List<(HttpMethod Method, string Url, string? Body)> CapturedRequests { get; } = new();
    public Func<HttpRequestMessage, HttpResponseMessage>? Responder { get; set; }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content != null ? await request.Content.ReadAsStringAsync(cancellationToken) : null;
        CapturedRequests.Add((request.Method, request.RequestUri?.AbsoluteUri ?? "", body));
        if (Responder != null) return Responder(request);
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"ison\":true,\"apower\":42.5}", Encoding.UTF8, "application/json")
        };
    }
}

public static class TestDbFactory
{
    public static async Task<SmartHomeDbContext> CreateCleanSeededAsync(string? dbName = null)
    {
        var opts = new DbContextOptionsBuilder<SmartHomeDbContext>()
            .UseInMemoryDatabase(dbName ?? $"SmartHomeTest_{Guid.NewGuid()}")
            .Options;
        var db = new SmartHomeDbContext(opts);
        await db.Database.EnsureCreatedAsync();
        await DbInitializer.SeedAsync(db);
        return db;
    }
}

public class SmartHomeWebFactory : WebApplicationFactory<Program>
{
    private readonly string _dbName = $"SmartHomeIntegration_{Guid.NewGuid()}";
    public TestHttpTransportHandler HttpHandler { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, cfg) =>
        {
            cfg.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["SmartHome:DisableBackgroundWorkers"] = "true",
                ["SmartHome:BackupDirectory"] = Path.Combine(Path.GetTempPath(), "SmartHomeTestBackups_" + _dbName)
            });
        });

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<DbContextOptions<SmartHomeDbContext>>();
            services.RemoveAll<SmartHomeDbContext>();
            var efConfigDescriptors = services.Where(d =>
                d.ServiceType == typeof(Microsoft.EntityFrameworkCore.Infrastructure.IDbContextOptionsConfiguration<SmartHomeDbContext>) ||
                d.ServiceType.FullName?.Contains("Npgsql") == true).ToList();
            foreach (var d in efConfigDescriptors) services.Remove(d);

            services.AddDbContext<SmartHomeDbContext>(opts =>
                opts.UseInMemoryDatabase(_dbName));

            services.RemoveAll<ITuyaCloudClient>();
            services.AddSingleton<ITuyaCloudClient>(_ => new TuyaCloudClient(new HttpClient(HttpHandler)));

            services.RemoveAll<IDeviceGateway>();
            services.AddSingleton<IDeviceGateway>(sp =>
                new RealDeviceGateway(
                    sp.GetRequiredService<IMqttHubManager>(),
                    new HttpClient(HttpHandler),
                    sp.GetRequiredService<ITuyaCloudClient>()));
        });
    }
}
