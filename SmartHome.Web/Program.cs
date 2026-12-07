using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.EntityFrameworkCore;
using SmartHome.Application.Services;
using SmartHome.DAL;
using SmartHome.DeviceGateway;
using SmartHome.Domain.Interfaces;
using SmartHome.Web.Hubs;
using SmartHome.Web.Middleware;
using SmartHome.Web.Services;

var builder = WebApplication.CreateBuilder(args);

// Support dynamic PORT env variable injected by cloud PaaS hosts (Render, Amvera, Railway, Fly.io)
var cloudPort = Environment.GetEnvironmentVariable("PORT");
if (!string.IsNullOrWhiteSpace(cloudPort) &&
    string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ASPNETCORE_URLS")))
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{cloudPort}");
}

var connectionString = CloudConfigHelper.ResolveConnectionString(builder.Configuration);

// Database (PostgreSQL via Npgsql)
builder.Services.AddDbContext<SmartHomeDbContext>(options =>
    options.UseNpgsql(connectionString));

// Persist DataProtection keys so login cookies survive container restarts when a volume is mounted
var relBackupDir = builder.Configuration["SmartHome:BackupDirectory"] ?? "Backups";
var fullBackupDir = Path.IsPathRooted(relBackupDir)
    ? relBackupDir
    : Path.Combine(builder.Environment.ContentRootPath, relBackupDir);
var keysDir = Environment.GetEnvironmentVariable("DATA_PROTECTION_DIR")
    ?? Path.Combine(fullBackupDir, "dataprotection-keys");
Directory.CreateDirectory(keysDir);
builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(keysDir))
    .SetApplicationName("SmartHomeIoTHub");

// Trust reverse-proxy headers (Render / Amvera / Nginx / Caddy HTTPS termination)
builder.Services.Configure<ForwardedHeadersOptions>(options =>
{
    options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    options.KnownIPNetworks.Clear();
    options.KnownProxies.Clear();
});

// Real IoT Gateways (Tuya Cloud OpenAPI + Shelly/Tasmota/ESPHome/Yeelight/WoL/TCP + real MQTTnet client) & SignalR
builder.Services.AddSingleton<ITuyaCloudClient, TuyaCloudClient>();
builder.Services.AddSingleton<IMqttHubManager, RealMqttClientManager>();
builder.Services.AddSingleton<IDeviceGateway>(sp =>
    new RealDeviceGateway(
        sp.GetRequiredService<IMqttHubManager>(),
        null,
        sp.GetRequiredService<ITuyaCloudClient>()));
builder.Services.AddSingleton<IRealtimeNotifier, SignalRRealtimeNotifier>();

// Application Services
builder.Services.AddScoped<EventAndNotificationService>();
builder.Services.AddScoped<AuthService>();
builder.Services.AddScoped<DeviceService>();
builder.Services.AddScoped<VisualFlowEngineService>();
builder.Services.AddScoped<SensorService>();
builder.Services.AddScoped<AnalyticsReportService>();
builder.Services.AddScoped<StorageAndHubService>();
builder.Services.AddScoped<BackupService>(sp =>
{
    var db = sp.GetRequiredService<SmartHomeDbContext>();
    var events = sp.GetRequiredService<EventAndNotificationService>();
    return new BackupService(db, events, fullBackupDir, connectionString);
});

// Real IoT Hub background worker (MQTT subscriber bridge, HttpPoll sensors, HH:mm schedules, Recorder Purge)
builder.Services.AddHostedService<RealIoTHubBackgroundService>();

// Cookie Authentication (works smoothly on both local HTTP and cloud HTTPS)
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.LoginPath = "/Account/Login";
        options.AccessDeniedPath = "/Account/AccessDenied";
        options.Cookie.Name = "SmartHome.Auth";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.ExpireTimeSpan = TimeSpan.FromDays(7);
        options.SlidingExpiration = true;
        options.Events = new CookieAuthenticationEvents
        {
            OnRedirectToLogin = ctx =>
            {
                if (ctx.Request.Path.StartsWithSegments("/api"))
                {
                    ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return Task.CompletedTask;
                }
                ctx.Response.Redirect(ctx.RedirectUri);
                return Task.CompletedTask;
            },
            OnRedirectToAccessDenied = ctx =>
            {
                if (ctx.Request.Path.StartsWithSegments("/api"))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return Task.CompletedTask;
                }
                ctx.Response.Redirect(ctx.RedirectUri);
                return Task.CompletedTask;
            }
        };
    });

builder.Services.AddAuthorization();

builder.Services.AddControllersWithViews()
    .AddJsonOptions(opts =>
    {
        opts.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        opts.JsonSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
    });

builder.Services.AddSignalR()
    .AddJsonProtocol(opts =>
    {
        opts.PayloadSerializerOptions.Converters.Add(new JsonStringEnumConverter());
        opts.PayloadSerializerOptions.ReferenceHandler = ReferenceHandler.IgnoreCycles;
    });

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<SmartHomeDbContext>();
    if (db.Database.IsRelational())
        await db.Database.MigrateAsync();
    else
        await db.Database.EnsureCreatedAsync();

    await DbInitializer.SeedAsync(db);

    var storageSvc = scope.ServiceProvider.GetRequiredService<StorageAndHubService>();
    await storageSvc.ConfigureTuyaFromDbAsync();
}

app.UseForwardedHeaders();
app.UseMiddleware<GlobalExceptionMiddleware>();

app.UseSwagger();
app.UseSwaggerUI(c =>
{
    c.SwaggerEndpoint("/swagger/v1/swagger.json", "SmartHome IoT Hub API v2");
    c.RoutePrefix = "swagger";
});

app.UseStaticFiles();
app.UseRouting();

app.UseAuthentication();
app.UseAuthorization();

app.MapGet("/health", async (SmartHomeDbContext db, IMqttHubManager mqtt) =>
{
    var dbOk = await db.Database.CanConnectAsync();
    return Results.Ok(new
    {
        status = dbOk ? "Healthy" : "Degraded",
        database = dbOk ? "Connected" : "Disconnected",
        provider = db.Database.ProviderName,
        mqtt = mqtt.GetStatus(),
        timestamp = DateTimeOffset.UtcNow
    });
});

app.MapHub<SmartHomeHub>("/hubs/smarthome");

app.MapControllerRoute(
    name: "default",
    pattern: "{controller=Home}/{action=Index}/{id?}");

app.Run();

public partial class Program { }
