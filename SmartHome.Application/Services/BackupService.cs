using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartHome.Application.DTOs;
using SmartHome.DAL;
using SmartHome.Domain.Entities;
using SmartHome.Domain.Enums;

namespace SmartHome.Application.Services;

public class BackupService
{
    private readonly SmartHomeDbContext _db;
    private readonly EventAndNotificationService _events;
    private readonly string _backupDir;
    private readonly string? _pgDumpPath;
    private readonly string _connectionString;

    public BackupService(SmartHomeDbContext db, EventAndNotificationService events, string backupDir, string connectionString)
    {
        _db = db;
        _events = events;
        _backupDir = backupDir;
        _connectionString = connectionString;
        Directory.CreateDirectory(_backupDir);

        var candidates = new[]
        {
            @"C:\Program Files\PostgreSQL\18\bin\pg_dump.exe",
            @"C:\Program Files\PostgreSQL\17\bin\pg_dump.exe",
            @"C:\Program Files\PostgreSQL\16\bin\pg_dump.exe",
            "/usr/bin/pg_dump",
            "/usr/local/bin/pg_dump"
        };
        _pgDumpPath = candidates.FirstOrDefault(File.Exists);
    }

    public List<BackupInfoDto> ListBackups()
    {
        if (!Directory.Exists(_backupDir)) return new();
        return Directory.GetFiles(_backupDir)
            .Select(f => new FileInfo(f))
            .OrderByDescending(fi => fi.CreationTimeUtc)
            .Select(fi => new BackupInfoDto(
                fi.Name,
                fi.Extension.TrimStart('.').ToUpperInvariant(),
                fi.Length,
                new DateTimeOffset(fi.CreationTimeUtc, TimeSpan.Zero)))
            .ToList();
    }

    public async Task<BackupInfoDto> CreateBackupAsync(long? actorUserId, CancellationToken ct = default)
    {
        var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
        // Always produce a portable JSON snapshot AND attempt pg_dump SQL if PostgreSQL bin is available
        var jsonPath = Path.Combine(_backupDir, $"smarthome_backup_{stamp}.json");
        var snapshot = new
        {
            CreatedAt = DateTimeOffset.UtcNow,
            Rooms = await _db.Rooms.AsNoTracking().ToListAsync(ct),
            Devices = await _db.Devices.AsNoTracking().ToListAsync(ct),
            LightGroups = await _db.LightGroups.AsNoTracking().ToListAsync(ct),
            Sensors = await _db.Sensors.AsNoTracking().ToListAsync(ct),
            Scenarios = await _db.AutomationScenarios.AsNoTracking().ToListAsync(ct),
            SecurityStates = await _db.SecurityStates.AsNoTracking().ToListAsync(ct)
        };
        var json = JsonSerializer.Serialize(snapshot, new JsonSerializerOptions
        {
            WriteIndented = true,
            ReferenceHandler = System.Text.Json.Serialization.ReferenceHandler.IgnoreCycles
        });
        await File.WriteAllTextAsync(jsonPath, json, ct);

        string primaryFile = jsonPath;

        if (_pgDumpPath != null && _connectionString.Contains("Host=", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var kv = ParseConnString(_connectionString);
                var sqlPath = Path.Combine(_backupDir, $"smarthome_pgdump_{stamp}.sql");
                var psi = new ProcessStartInfo
                {
                    FileName = _pgDumpPath,
                    Arguments = $"-h {kv.GetValueOrDefault("host", "localhost")} -p {kv.GetValueOrDefault("port", "5432")} -U {kv.GetValueOrDefault("username", "postgres")} -d {kv.GetValueOrDefault("database", "smarthome_db")} -f \"{sqlPath}\"",
                    RedirectStandardError = true,
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                if (kv.TryGetValue("password", out var pwd)) psi.Environment["PGPASSWORD"] = pwd;
                using var proc = Process.Start(psi);
                if (proc != null)
                {
                    await proc.WaitForExitAsync(ct);
                    if (proc.ExitCode == 0 && File.Exists(sqlPath))
                        primaryFile = sqlPath;
                }
            }
            catch
            {
                // Keep JSON snapshot if pg_dump fails
            }
        }

        var fi = new FileInfo(primaryFile);
        await _events.LogEventAsync(EventType.SystemBackup, EventSeverity.Info,
            "Создана резервная копия БД",
            $"Файл: {fi.Name} ({fi.Length / 1024.0:0.1} КБ).",
            userId: actorUserId, ct: ct);

        return new BackupInfoDto(fi.Name, fi.Extension.TrimStart('.').ToUpperInvariant(), fi.Length,
            new DateTimeOffset(fi.CreationTimeUtc, TimeSpan.Zero));
    }

    public string? ResolveBackupPath(string fileName)
    {
        var safe = Path.GetFileName(fileName);
        var full = Path.Combine(_backupDir, safe);
        return File.Exists(full) ? full : null;
    }

    public async Task<(bool Ok, string Message)> RestoreFromJsonBackupAsync(string fileName, long? actorUserId, CancellationToken ct = default)
    {
        var path = ResolveBackupPath(fileName);
        if (path == null || !path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            return (false, "Для автоматического восстановления выберите резервную копию формата .json.");

        var text = await File.ReadAllTextAsync(path, ct);
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;

        // Restore scenarios and device states safely without dropping user accounts
        if (root.TryGetProperty("Scenarios", out var scEl))
        {
            var scenarios = JsonSerializer.Deserialize<List<AutomationScenario>>(scEl.GetRawText()) ?? new();
            foreach (var s in scenarios)
            {
                var existing = await _db.AutomationScenarios.FirstOrDefaultAsync(x => x.Name == s.Name, ct);
                if (existing != null)
                {
                    existing.FlowGraphJson = s.FlowGraphJson;
                    existing.IsEnabled = s.IsEnabled;
                    existing.Description = s.Description;
                    existing.ScheduleTime = s.ScheduleTime;
                }
            }
        }

        if (root.TryGetProperty("Devices", out var devEl))
        {
            var devices = JsonSerializer.Deserialize<List<Device>>(devEl.GetRawText()) ?? new();
            foreach (var d in devices)
            {
                var existing = await _db.Devices.FirstOrDefaultAsync(x => x.Name == d.Name, ct);
                if (existing != null)
                {
                    existing.Status = d.Status;
                    existing.Brightness = d.Brightness;
                    existing.ColorTemperature = d.ColorTemperature;
                    existing.TargetTemperature = d.TargetTemperature;
                    existing.ClimateMode = d.ClimateMode;
                    existing.IsLocked = d.IsLocked;
                }
            }
        }

        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(EventType.SystemBackup, EventSeverity.Warning,
            "Выполнено восстановление из резервной копии",
            $"Конфигурация устройств и сценариев восстановлена из файла {Path.GetFileName(path)}.",
            userId: actorUserId, createNotifications: true, ct: ct);

        return (true, $"Восстановление из {Path.GetFileName(path)} успешно завершено.");
    }

    private static Dictionary<string, string> ParseConnString(string cs)
    {
        var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in cs.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = part.IndexOf('=');
            if (idx > 0) dict[part[..idx].Trim().ToLowerInvariant()] = part[(idx + 1)..].Trim();
        }
        return dict;
    }
}
