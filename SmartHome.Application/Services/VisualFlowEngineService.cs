using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SmartHome.Application.DTOs;
using SmartHome.DAL;
using SmartHome.Domain.Entities;
using SmartHome.Domain.Enums;
using SmartHome.Domain.Interfaces;

namespace SmartHome.Application.Services;

/// <summary>
/// Node-RED / Home Assistant style visual flow execution engine.
/// Parses FlowGraphJson (nodes + directed edges with ports), validates against cycles,
/// evaluates triggers and boolean conditions (true/false branches, AND/OR/NOT/Delay),
/// executes real device/climate/security/notification actions, and streams a live trace.
/// </summary>
public class VisualFlowEngineService
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private readonly SmartHomeDbContext _db;
    private readonly DeviceService _devices;
    private readonly EventAndNotificationService _events;
    private readonly IRealtimeNotifier _realtime;

    public VisualFlowEngineService(
        SmartHomeDbContext db,
        DeviceService devices,
        EventAndNotificationService events,
        IRealtimeNotifier realtime)
    {
        _db = db;
        _devices = devices;
        _events = events;
        _realtime = realtime;
    }

    public async Task<List<AutomationScenario>> GetScenariosAsync(CancellationToken ct = default) =>
        await _db.AutomationScenarios.AsNoTracking().OrderBy(s => s.Id).ToListAsync(ct);

    public async Task<AutomationScenario?> GetByIdAsync(long id, CancellationToken ct = default) =>
        await _db.AutomationScenarios.FirstOrDefaultAsync(s => s.Id == id, ct);

    public async Task<AutomationScenario> SaveScenarioAsync(ScenarioSaveDto dto, long? actorUserId, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(dto.Name))
            throw new ArgumentException("Укажите название сценария.");

        // Validate FlowGraphJson structure
        var graph = DeserializeGraph(dto.FlowGraphJson);
        if (graph == null)
            throw new ArgumentException("Некорректный JSON-граф визуального сценария.");

        // Automatically keep trigger_schedule node time & scenario ScheduleTime / TriggerType in sync!
        var triggerType = dto.TriggerType;
        var scheduleTime = NormalizeTimeHhMm(dto.ScheduleTime);
        var schedNode = graph.Nodes.FirstOrDefault(n =>
            n.Type.Equals("trigger_schedule", StringComparison.OrdinalIgnoreCase));

        if (schedNode != null)
        {
            var nodeTime = NormalizeTimeHhMm(GetString(schedNode.Config, "time"));
            var effectiveTime = nodeTime ?? scheduleTime;
            if (!string.IsNullOrWhiteSpace(effectiveTime))
            {
                scheduleTime = effectiveTime;
                schedNode.Config["time"] = effectiveTime;
                triggerType = ScenarioTriggerType.Schedule;
            }
        }
        else if (!string.IsNullOrWhiteSpace(scheduleTime) && triggerType == ScenarioTriggerType.Manual)
        {
            triggerType = ScenarioTriggerType.Schedule;
        }

        var normalizedGraphJson = JsonSerializer.Serialize(graph, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        AutomationScenario scenario;
        if (dto.Id.HasValue && dto.Id.Value > 0)
        {
            scenario = await _db.AutomationScenarios.FirstOrDefaultAsync(s => s.Id == dto.Id.Value, ct)
                ?? throw new KeyNotFoundException("Сценарий не найден.");
            scenario.Name = dto.Name.Trim();
            scenario.Description = dto.Description?.Trim() ?? string.Empty;
            scenario.TriggerType = triggerType;
            scenario.ScheduleTime = scheduleTime;
            scenario.IsEnabled = dto.IsEnabled;
            scenario.FlowGraphJson = normalizedGraphJson;
            scenario.UpdatedAt = DateTimeOffset.UtcNow;
        }
        else
        {
            scenario = new AutomationScenario
            {
                Name = dto.Name.Trim(),
                Description = dto.Description?.Trim() ?? string.Empty,
                TriggerType = triggerType,
                ScheduleTime = scheduleTime,
                IsEnabled = dto.IsEnabled,
                FlowGraphJson = normalizedGraphJson,
                LastStatus = "Создан",
                CreatedByUserId = actorUserId,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            _db.AutomationScenarios.Add(scenario);
        }

        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
            $"Сохранен сценарий «{scenario.Name}»",
            $"Узлов в графе: {graph.Nodes.Count}, связей: {graph.Edges.Count}. Активен: {scenario.IsEnabled}.",
            userId: actorUserId, scenarioId: scenario.Id, ct: ct);

        return scenario;
    }

    public async Task<bool> ToggleEnabledAsync(long id, bool enabled, long? actorUserId, CancellationToken ct = default)
    {
        var sc = await _db.AutomationScenarios.FindAsync([id], ct);
        if (sc == null) return false;
        sc.IsEnabled = enabled;
        sc.LastStatus = enabled ? "Активен" : "Остановлен вручную";
        sc.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Info,
            enabled ? $"Сценарий «{sc.Name}» включен" : $"Сценарий «{sc.Name}» остановлен",
            $"Статус сценария изменен.",
            userId: actorUserId, scenarioId: sc.Id, ct: ct);
        return true;
    }

    public async Task<bool> DeleteScenarioAsync(long id, long? actorUserId, CancellationToken ct = default)
    {
        var sc = await _db.AutomationScenarios.FindAsync([id], ct);
        if (sc == null) return false;
        var name = sc.Name;
        _db.AutomationScenarios.Remove(sc);
        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(EventType.UserAction, EventSeverity.Warning,
            $"Удален сценарий «{name}»",
            $"Сценарий #{id} удален из конструктора.",
            userId: actorUserId, ct: ct);
        return true;
    }

    /// <summary>
    /// Executes a scenario's Node-RED flow graph starting from either trigger nodes matching
    /// a sensor event or all trigger nodes on manual/scheduled execution.
    /// </summary>
    public async Task<FlowExecutionResultDto> ExecuteScenarioAsync(
        long scenarioId,
        long? actorUserId = null,
        long? triggerSensorId = null,
        decimal? triggerSensorValue = null,
        string triggerReason = "Ручной запуск",
        CancellationToken ct = default)
    {
        var scenario = await _db.AutomationScenarios.FirstOrDefaultAsync(s => s.Id == scenarioId, ct)
            ?? throw new KeyNotFoundException("Сценарий не найден.");

        var graph = DeserializeGraph(scenario.FlowGraphJson) ?? new FlowGraphDto();
        var steps = new List<FlowStepTraceDto>();
        var executedAt = DateTimeOffset.UtcNow;

        if (graph.Nodes.Count == 0)
        {
            return new FlowExecutionResultDto(scenario.Id, scenario.Name, false,
                "Граф сценария пуст — добавьте хотя бы один триггер и действие.", executedAt, steps);
        }

        scenario.IsRunning = true;
        await _db.SaveChangesAsync(ct);

        var nodeMap = graph.Nodes.ToDictionary(n => n.Id, n => n);
        var outgoing = graph.Edges.GroupBy(e => e.Source).ToDictionary(g => g.Key, g => g.ToList());
        var incoming = graph.Edges.GroupBy(e => e.Target).ToDictionary(g => g.Key, g => g.ToList());

        // Pick starting trigger nodes
        var startNodes = graph.Nodes.Where(n => n.Type.StartsWith("trigger_", StringComparison.OrdinalIgnoreCase)).ToList();
        if (triggerSensorId.HasValue)
        {
            var matched = startNodes.Where(n =>
                n.Type.Equals("trigger_sensor", StringComparison.OrdinalIgnoreCase) &&
                GetLong(n.Config, "sensorId") == triggerSensorId.Value).ToList();
            startNodes = matched;
        }
        if (startNodes.Count == 0 && !triggerSensorId.HasValue)
        {
            // Fallback: nodes with no incoming edges
            startNodes = graph.Nodes.Where(n => !incoming.ContainsKey(n.Id)).ToList();
        }

        var queue = new Queue<FlowNodeDto>(startNodes);
        var visitedCount = new Dictionary<string, int>();
        var logicAndInputs = new Dictionary<string, HashSet<string>>();
        bool anyError = false;
        const int maxSteps = 80; // loop / cycle protection

        while (queue.Count > 0 && steps.Count < maxSteps)
        {
            var node = queue.Dequeue();
            visitedCount.TryGetValue(node.Id, out var visits);
            if (visits >= 2)
            {
                steps.Add(new FlowStepTraceDto(node.Id, node.Type, node.Label, "skipped",
                    "Предотвращен цикл в графе потока.", 0, new()));
                continue;
            }
            visitedCount[node.Id] = visits + 1;

            var sw = Stopwatch.StartNew();
            var (status, msg, activePort) = await EvaluateNodeAsync(
                node, scenario, actorUserId, triggerSensorId, triggerSensorValue, triggerReason, ct);
            sw.Stop();

            if (status == "error") anyError = true;

            var activatedEdges = new List<string>();
            if (activePort != null && outgoing.TryGetValue(node.Id, out var edges))
            {
                foreach (var edge in edges)
                {
                    var port = string.IsNullOrWhiteSpace(edge.SourcePort) ? "out" : edge.SourcePort;
                    if (activePort == "*" || port.Equals(activePort, StringComparison.OrdinalIgnoreCase))
                    {
                        activatedEdges.Add(edge.Id);
                        if (nodeMap.TryGetValue(edge.Target, out var nextNode))
                        {
                            // For logic_and, require all incoming edges to fire
                            if (nextNode.Type.Equals("logic_and", StringComparison.OrdinalIgnoreCase))
                            {
                                if (!logicAndInputs.ContainsKey(nextNode.Id))
                                    logicAndInputs[nextNode.Id] = new HashSet<string>();
                                logicAndInputs[nextNode.Id].Add(edge.Id);
                                var required = incoming.TryGetValue(nextNode.Id, out var inc) ? inc.Count : 1;
                                if (logicAndInputs[nextNode.Id].Count >= required)
                                    queue.Enqueue(nextNode);
                            }
                            else
                            {
                                queue.Enqueue(nextNode);
                            }
                        }
                    }
                }
            }

            steps.Add(new FlowStepTraceDto(node.Id, node.Type, node.Label, status, msg, sw.ElapsedMilliseconds, activatedEdges));
        }

        scenario.IsRunning = false;
        scenario.LastExecutedAt = executedAt;
        scenario.ExecutionCount++;
        scenario.LastStatus = anyError
            ? $"Выполнен с ошибками ({steps.Count} узл.)"
            : $"Успешно выполнен ({steps.Count} узл., {triggerReason})";
        await _db.SaveChangesAsync(ct);

        await _events.LogEventAsync(
            EventType.ScenarioExecuted,
            anyError ? EventSeverity.Warning : EventSeverity.Info,
            $"Сценарий «{scenario.Name}»: {(anyError ? "выполнен с замечаниями" : "успешно выполнен")}",
            $"Причина: {triggerReason}. Пройдено узлов графа: {steps.Count}.",
            userId: actorUserId, scenarioId: scenario.Id, ct: ct);

        var result = new FlowExecutionResultDto(
            scenario.Id, scenario.Name, !anyError, scenario.LastStatus, executedAt, steps);

        await _realtime.NotifyScenarioTraceAsync(result, ct);
        return result;
    }

    /// <summary>
    /// Finds all enabled scenarios listening to a specific sensor and triggers them.
    /// </summary>
    public async Task<List<FlowExecutionResultDto>> TriggerBySensorAsync(long sensorId, decimal sensorValue, CancellationToken ct = default)
    {
        var results = new List<FlowExecutionResultDto>();
        var scenarios = await _db.AutomationScenarios
            .Where(s => s.IsEnabled)
            .ToListAsync(ct);

        foreach (var sc in scenarios)
        {
            var graph = DeserializeGraph(sc.FlowGraphJson);
            if (graph == null) continue;

            var hasSensorTrigger = graph.Nodes.Any(n =>
                n.Type.Equals("trigger_sensor", StringComparison.OrdinalIgnoreCase) &&
                GetLong(n.Config, "sensorId") == sensorId);

            if (!hasSensorTrigger) continue;

            var res = await ExecuteScenarioAsync(
                sc.Id, actorUserId: null, triggerSensorId: sensorId,
                triggerSensorValue: sensorValue, triggerReason: $"Событие датчика #{sensorId} ({sensorValue})", ct: ct);
            results.Add(res);
        }

        return results;
    }

    private async Task<(string Status, string Message, string? ActivePort)> EvaluateNodeAsync(
        FlowNodeDto node,
        AutomationScenario scenario,
        long? actorUserId,
        long? triggerSensorId,
        decimal? triggerSensorValue,
        string triggerReason,
        CancellationToken ct)
    {
        switch (node.Type.ToLowerInvariant())
        {
            case "trigger_manual":
                return ("passed", $"Триггер активирован ({triggerReason}).", "out");

            case "trigger_schedule":
                var time = GetString(node.Config, "time") ?? scenario.ScheduleTime ?? "по расписанию";
                return ("passed", $"Расписание сработало ({time}).", "out");

            case "trigger_sensor":
            {
                var sid = GetLong(node.Config, "sensorId");
                var op = GetString(node.Config, "operator") ?? ">=";
                var threshold = GetDecimal(node.Config, "threshold") ?? 1m;
                decimal actualVal;
                string sensorName = $"Датчик #{sid}";
                if (triggerSensorId.HasValue && triggerSensorId == sid && triggerSensorValue.HasValue)
                {
                    actualVal = triggerSensorValue.Value;
                    var s = await _db.Sensors.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sid, ct);
                    if (s != null) sensorName = s.Name;
                }
                else if (sid.HasValue)
                {
                    var s = await _db.Sensors.AsNoTracking().FirstOrDefaultAsync(x => x.Id == sid.Value, ct);
                    if (s == null) return ("error", $"Датчик #{sid} не найден.", null);
                    actualVal = s.CurrentValue;
                    sensorName = s.Name;
                }
                else
                {
                    return ("passed", "Триггер датчика активирован вручную.", "out");
                }

                // On manual run in editor, let user test downstream if condition passes OR if manual override
                var ok = Compare(actualVal, op, threshold);
                if (!ok && !triggerSensorId.HasValue)
                {
                    return ("passed", $"Ручной тест триггера: {sensorName} = {actualVal} (правило {op} {threshold}).", "out");
                }
                return ok
                    ? ("passed", $"{sensorName}: {actualVal} {op} {threshold} — условие триггера выполнено.", "out")
                    : ("skipped", $"{sensorName}: {actualVal} не удовлетворяет {op} {threshold}.", null);
            }

            case "trigger_security":
            {
                var st = await _devices.GetSecurityStateAsync(ct);
                return ("passed", $"Триггер безопасности (режим: {st.Mode}).", "out");
            }

            case "cond_threshold":
            {
                var sid = GetLong(node.Config, "sensorId");
                var op = GetString(node.Config, "operator") ?? "<";
                var threshold = GetDecimal(node.Config, "threshold") ?? 0m;
                if (!sid.HasValue)
                    return ("error", "В узле условия не выбран датчик.", null);

                var sensor = await _db.Sensors.AsNoTracking().FirstOrDefaultAsync(s => s.Id == sid.Value, ct);
                if (sensor == null)
                    return ("error", $"Датчик #{sid} не найден.", null);

                var result = Compare(sensor.CurrentValue, op, threshold);
                var msg = $"{sensor.Name}: {sensor.CurrentValue}{sensor.Unit} {op} {threshold}{sensor.Unit} → {(result ? "ДА" : "НЕТ")}";
                return (result ? "true" : "false", msg, result ? "true" : "false");
            }

            case "cond_time_range":
            {
                var fromStr = NormalizeTimeHhMm(GetString(node.Config, "from")) ?? "00:00";
                var toStr = NormalizeTimeHhMm(GetString(node.Config, "to")) ?? "23:59";
                var tzSettings = await _db.HubSettings.AsNoTracking().FirstOrDefaultAsync(ct);
                var tzOffset = TimeSpan.FromMinutes(tzSettings?.TimeZoneOffsetMinutes ?? 120);
                var nowTime = DateTimeOffset.UtcNow.ToOffset(tzOffset).TimeOfDay;
                if (TimeSpan.TryParse(fromStr, out var fromTs) && TimeSpan.TryParse(toStr, out var toTs))
                {
                    bool inRange = fromTs <= toTs
                        ? (nowTime >= fromTs && nowTime <= toTs)
                        : (nowTime >= fromTs || nowTime <= toTs);
                    return (inRange ? "true" : "false",
                        $"Текущее время {nowTime:hh\\:mm} в интервале {fromStr}–{toStr} → {(inRange ? "ДА" : "НЕТ")}",
                        inRange ? "true" : "false");
                }
                return ("error", "Некорректный формат времени (ожидается HH:mm).", null);
            }

            case "logic_and":
                return ("passed", "Логическое И: все входные ветки активны.", "out");

            case "logic_or":
                return ("passed", "Логическое ИЛИ: активна входная ветка.", "out");

            case "logic_delay":
            {
                var ms = (int)Math.Clamp(GetDecimal(node.Config, "delayMs") ?? 250m, 0m, 2000m);
                await Task.Delay(ms, ct);
                return ("passed", $"Выполнена задержка {ms} мс.", "out");
            }

            case "action_light":
            {
                var devId = GetLong(node.Config, "deviceId");
                if (!devId.HasValue) return ("error", "Не выбрано осветительное устройство.", null);
                var command = GetString(node.Config, "command") ?? "turn_on";
                var brightness = (int?)GetDecimal(node.Config, "brightness");
                var colorTemp = (int?)GetDecimal(node.Config, "colorTemp");
                var colorHex = GetString(node.Config, "colorHex");
                var (ok, msg, _) = await _devices.ExecuteCommandAsync(devId.Value,
                    new DeviceCommandDto(command, Brightness: brightness, ColorTemperature: colorTemp, ColorHex: colorHex),
                    actorUserId: actorUserId, scenarioId: scenario.Id, ct: ct);
                return (ok ? "passed" : "error", msg, ok ? "out" : null);
            }

            case "action_climate":
            {
                var devId = GetLong(node.Config, "deviceId");
                if (!devId.HasValue) return ("error", "Не выбрано климатическое устройство.", null);
                var targetTemp = GetDecimal(node.Config, "targetTemp");
                var modeStr = GetString(node.Config, "mode");
                ClimateMode? mode = Enum.TryParse<ClimateMode>(modeStr, true, out var parsedMode) ? parsedMode : ClimateMode.Auto;
                var (ok, msg, _) = await _devices.ExecuteCommandAsync(devId.Value,
                    new DeviceCommandDto("set_climate", TargetTemperature: targetTemp, ClimateMode: mode),
                    actorUserId: actorUserId, scenarioId: scenario.Id, ct: ct);
                return (ok ? "passed" : "error", msg, ok ? "out" : null);
            }

            case "action_device":
            {
                var devId = GetLong(node.Config, "deviceId");
                if (!devId.HasValue) return ("error", "Не выбрано целевое устройство.", null);
                var command = GetString(node.Config, "command") ?? "turn_on";
                var (ok, msg, _) = await _devices.ExecuteCommandAsync(devId.Value,
                    new DeviceCommandDto(command),
                    actorUserId: actorUserId, scenarioId: scenario.Id, ct: ct);
                return (ok ? "passed" : "error", msg, ok ? "out" : null);
            }

            case "action_lock":
            {
                var devId = GetLong(node.Config, "deviceId");
                if (!devId.HasValue) return ("error", "Не выбран электронный замок.", null);
                var locked = GetBool(node.Config, "locked") ?? true;
                var (ok, msg, _) = await _devices.ExecuteCommandAsync(devId.Value,
                    new DeviceCommandDto(locked ? "lock" : "unlock", IsLocked: locked),
                    actorUserId: actorUserId, scenarioId: scenario.Id, ct: ct);
                return (ok ? "passed" : "error", msg, ok ? "out" : null);
            }

            case "action_security":
            {
                var armed = GetBool(node.Config, "armed") ?? true;
                var mode = GetString(node.Config, "mode") ?? (armed ? "Полная охрана" : "Снято с охраны");
                await _devices.SetSecurityStateAsync(armed, mode, $"Сценарий «{scenario.Name}»", actorUserId, scenario.Id, ct);
                return ("passed", $"Режим безопасности: {mode}.", "out");
            }

            case "action_notify":
            {
                var title = GetString(node.Config, "title") ?? $"Сценарий «{scenario.Name}»";
                var message = GetString(node.Config, "message") ?? "Автоматическое действие выполнено.";
                var sevStr = GetString(node.Config, "severity") ?? "Info";
                var sev = Enum.TryParse<EventSeverity>(sevStr, true, out var parsed) ? parsed : EventSeverity.Info;
                await _events.LogEventAsync(EventType.ScenarioExecuted, sev, title, message,
                    userId: actorUserId, scenarioId: scenario.Id, createNotifications: true, ct: ct);
                return ("passed", $"Отправлено уведомление: «{title}».", "out");
            }

            case "action_log":
            {
                var title = GetString(node.Config, "title") ?? $"Запись сценария «{scenario.Name}»";
                var message = GetString(node.Config, "message") ?? "Узел логирования выполнен.";
                await _events.LogEventAsync(EventType.ScenarioExecuted, EventSeverity.Info, title, message,
                    userId: actorUserId, scenarioId: scenario.Id, createNotifications: false, ct: ct);
                return ("passed", $"Записано в журнал: «{title}».", "out");
            }

            default:
                return ("passed", $"Узел {node.Type} пройден.", "out");
        }
    }

    public static string? NormalizeTimeHhMm(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Trim().Replace('.', ':');
        var parts = s.Split(':', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length < 2) return null;
        if (int.TryParse(parts[0], out var h) && int.TryParse(parts[1], out var m) && h >= 0 && h <= 23 && m >= 0 && m <= 59)
            return $"{h:D2}:{m:D2}";
        return null;
    }

    /// <summary>
    /// Extracts all normalized HH:mm trigger times from both scenario.ScheduleTime and any trigger_schedule nodes.
    /// </summary>
    public static List<string> ExtractScheduleTimes(AutomationScenario sc)
    {
        var times = new HashSet<string>(StringComparer.Ordinal);
        var top = NormalizeTimeHhMm(sc.ScheduleTime);
        if (top != null) times.Add(top);

        var graph = DeserializeGraph(sc.FlowGraphJson);
        if (graph != null)
        {
            foreach (var n in graph.Nodes.Where(x => x.Type.Equals("trigger_schedule", StringComparison.OrdinalIgnoreCase)))
            {
                var t = NormalizeTimeHhMm(GetString(n.Config, "time"));
                if (t != null) times.Add(t);
            }
        }
        return times.ToList();
    }

    public static FlowGraphDto? DeserializeGraph(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new FlowGraphDto();
        try
        {
            return JsonSerializer.Deserialize<FlowGraphDto>(json, JsonOpts);
        }
        catch
        {
            return null;
        }
    }

    public static bool Compare(decimal left, string op, decimal right) => op switch
    {
        ">" => left > right,
        ">=" => left >= right,
        "<" => left < right,
        "<=" => left <= right,
        "==" or "=" => left == right,
        "!=" => left != right,
        _ => left >= right
    };

    private static string? GetString(Dictionary<string, object?> cfg, string key)
    {
        if (!cfg.TryGetValue(key, out var val) || val == null) return null;
        return val is JsonElement je ? (je.ValueKind == JsonValueKind.String ? je.GetString() : je.ToString()) : val.ToString();
    }

    private static long? GetLong(Dictionary<string, object?> cfg, string key)
    {
        var s = GetString(cfg, key);
        return long.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var r) ? r : null;
    }

    private static decimal? GetDecimal(Dictionary<string, object?> cfg, string key)
    {
        var s = GetString(cfg, key)?.Replace(',', '.');
        return decimal.TryParse(s, NumberStyles.Any, CultureInfo.InvariantCulture, out var r) ? r : null;
    }

    private static bool? GetBool(Dictionary<string, object?> cfg, string key)
    {
        var s = GetString(cfg, key);
        return bool.TryParse(s, out var r) ? r : null;
    }
}
