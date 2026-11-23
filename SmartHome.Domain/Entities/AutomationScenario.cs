using SmartHome.Domain.Enums;

namespace SmartHome.Domain.Entities;

public class AutomationScenario
{
    public long Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;
    public ScenarioTriggerType TriggerType { get; set; } = ScenarioTriggerType.Manual;
    public string? ScheduleTime { get; set; } // HH:mm
    public bool IsEnabled { get; set; } = true;
    public bool IsRunning { get; set; } = false;

    /// <summary>
    /// Full Node-RED visual flow graph JSON (nodes, edges, coordinates, ports, configs).
    /// </summary>
    public string FlowGraphJson { get; set; } = "{\"nodes\":[],\"edges\":[]}";

    public DateTimeOffset? LastExecutedAt { get; set; }
    public string? LastStatus { get; set; }
    public int ExecutionCount { get; set; } = 0;

    public long? CreatedByUserId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
