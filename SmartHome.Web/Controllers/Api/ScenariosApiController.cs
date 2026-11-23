using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SmartHome.Application.DTOs;
using SmartHome.Application.Services;
using SmartHome.Web.Extensions;

namespace SmartHome.Web.Controllers.Api;

[ApiController]
[Authorize]
[Route("api/scenarios")]
public class ScenariosApiController : ControllerBase
{
    private readonly VisualFlowEngineService _engine;

    public ScenariosApiController(VisualFlowEngineService engine)
    {
        _engine = engine;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll(CancellationToken ct)
    {
        var list = await _engine.GetScenariosAsync(ct);
        return Ok(list.Select(s => new
        {
            s.Id,
            s.Name,
            s.Description,
            TriggerType = s.TriggerType.ToString(),
            s.ScheduleTime,
            s.IsEnabled,
            s.IsRunning,
            s.FlowGraphJson,
            s.LastExecutedAt,
            s.LastStatus,
            s.ExecutionCount,
            s.CreatedAt,
            s.UpdatedAt
        }));
    }

    [HttpGet("{id:long}")]
    public async Task<IActionResult> GetById(long id, CancellationToken ct)
    {
        var s = await _engine.GetByIdAsync(id, ct);
        if (s == null) return NotFound(new { error = "Сценарий не найден." });
        return Ok(new
        {
            s.Id,
            s.Name,
            s.Description,
            TriggerType = s.TriggerType.ToString(),
            s.ScheduleTime,
            s.IsEnabled,
            s.IsRunning,
            s.FlowGraphJson,
            s.LastExecutedAt,
            s.LastStatus,
            s.ExecutionCount
        });
    }

    [HttpPost]
    [Authorize]
    public async Task<IActionResult> Save([FromBody] ScenarioSaveDto dto, CancellationToken ct)
    {
        var saved = await _engine.SaveScenarioAsync(dto, User.GetUserId(), ct);
        return Ok(saved);
    }

    [HttpPut("{id:long}")]
    [Authorize]
    public async Task<IActionResult> Update(long id, [FromBody] ScenarioSaveDto dto, CancellationToken ct)
    {
        var withId = dto with { Id = id };
        var saved = await _engine.SaveScenarioAsync(withId, User.GetUserId(), ct);
        return Ok(saved);
    }

    [HttpPost("{id:long}/toggle")]
    [Authorize]
    public async Task<IActionResult> Toggle(long id, [FromBody] ToggleScenarioDto dto, CancellationToken ct)
    {
        var ok = await _engine.ToggleEnabledAsync(id, dto.IsEnabled, User.GetUserId(), ct);
        if (!ok) return NotFound(new { error = "Сценарий не найден." });
        return Ok(new { ok = true, isEnabled = dto.IsEnabled });
    }

    [HttpDelete("{id:long}")]
    [Authorize(Roles = "Admin")]
    public async Task<IActionResult> Delete(long id, CancellationToken ct)
    {
        var ok = await _engine.DeleteScenarioAsync(id, User.GetUserId(), ct);
        if (!ok) return NotFound(new { error = "Сценарий не найден." });
        return Ok(new { ok = true });
    }

    [HttpPost("{id:long}/run")]
    [Authorize]
    public async Task<IActionResult> Run(long id, CancellationToken ct)
    {
        var result = await _engine.ExecuteScenarioAsync(
            id,
            actorUserId: User.GetUserId(),
            triggerReason: $"Ручной запуск ({User.GetFullName()})",
            ct: ct);
        return Ok(result);
    }

    public record ToggleScenarioDto(bool IsEnabled);
}
