namespace Heimdall.Backend.Api.Controllers.V1;

using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services.LuaScheduling;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

/// <summary>
/// Schedules and run history of Lua scripts (trigger <c>Scheduled</c>). Reading follows the script list
/// (RemoteExecution), changing a schedule follows script authoring (EngineeringAdministration); tenants see their
/// own and global scripts, and a global script's schedule is read-only for them (403), like the script.
/// </summary>
[ApiController]
[Route("api/v1/lua")]
[Authorize]
[PlatformModule(PlatformModuleId.Core)]
public class LuaScheduleController : ControllerBase
{
    private readonly LuaScheduleService _schedules;

    public LuaScheduleController(LuaScheduleService schedules)
    {
        _schedules = schedules;
    }

    private static NotFoundObjectResult ScriptNotFound(Guid id) =>
        new(new ApiError(ErrorCode.None, $"Script with ID '{id}' was not found."));

    private static BadRequestObjectResult Invalid(string message) => new(new ApiError(ErrorCode.InvalidInput, message, null));

    private static ObjectResult Forbidden(string message) =>
        new(new ApiError(ErrorCode.AccessDenied, message, null)) { StatusCode = StatusCodes.Status403Forbidden };

    private static ConflictObjectResult Conflict(string message) => new(new ApiError(ErrorCode.InvalidInput, message, null));

    /// <summary>All scheduled scripts with their next run, soonest first.</summary>
    [HttpGet("schedules")]
    [Authorize(Policy = AuthorizationPolicies.RemoteExecution)]
    public async Task<IActionResult> ListSchedules(CancellationToken cancellationToken) =>
        Ok(await _schedules.ListAsync(cancellationToken));

    /// <summary>The next runs of a schedule definition (cron or interval, time zone, window); 400 with the reason when invalid.</summary>
    [HttpPost("schedules/preview")]
    [Authorize(Policy = AuthorizationPolicies.RemoteExecution)]
    public async Task<IActionResult> Preview([FromBody] LuaSchedulePreviewRequestDto? request, CancellationToken cancellationToken = default)
    {
        if (request == null) return Invalid("A schedule definition is required.");
        try
        {
            // Without a zone: the zone of the named organisation (the script's), else of the caller's active one.
            return Ok(await _schedules.PreviewAsync(request, request.OrganizationId, cancellationToken));
        }
        catch (LuaScheduleValidationException ex)
        {
            return Invalid(ex.Message);
        }
    }

    /// <summary>The script's schedule; <c>configured: false</c> with defaults when it has none.</summary>
    [HttpGet("scripts/{id:guid}/schedule")]
    [Authorize(Policy = AuthorizationPolicies.RemoteExecution)]
    public async Task<IActionResult> GetSchedule(Guid id, CancellationToken cancellationToken)
    {
        var schedule = await _schedules.GetAsync(id, cancellationToken);
        return schedule == null ? ScriptNotFound(id) : Ok(schedule);
    }

    /// <summary>Creates or replaces the script's schedule.</summary>
    [HttpPut("scripts/{id:guid}/schedule")]
    [Authorize(Policy = AuthorizationPolicies.EngineeringAdministration)]
    public async Task<IActionResult> PutSchedule(Guid id, [FromBody] UpsertLuaScheduleRequestDto? request, CancellationToken cancellationToken)
    {
        if (request == null) return Invalid("A schedule is required.");
        try
        {
            var schedule = await _schedules.UpsertAsync(id, request, User?.Identity?.Name, cancellationToken,
                User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value);
            return schedule == null ? ScriptNotFound(id) : Ok(schedule);
        }
        catch (LuaScheduleValidationException ex)
        {
            return Invalid(ex.Message);
        }
        catch (TenantWriteDeniedException ex)
        {
            return Forbidden(ex.Message);
        }
        catch (LuaScheduleConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    /// <summary>Removes the script's schedule (its run history stays until retention removes it).</summary>
    [HttpDelete("scripts/{id:guid}/schedule")]
    [Authorize(Policy = AuthorizationPolicies.EngineeringAdministration)]
    public async Task<IActionResult> DeleteSchedule(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            var deleted = await _schedules.DeleteAsync(id, cancellationToken);
            return deleted switch
            {
                null => ScriptNotFound(id),
                false => NotFound(new ApiError(ErrorCode.None, "The script has no schedule.")),
                true => NoContent()
            };
        }
        catch (TenantWriteDeniedException ex)
        {
            return Forbidden(ex.Message);
        }
        catch (LuaScheduleConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    /// <summary>Pauses the schedule (no occurrence runs; run now still works).</summary>
    [HttpPost("scripts/{id:guid}/schedule/pause")]
    [Authorize(Policy = AuthorizationPolicies.EngineeringAdministration)]
    public Task<IActionResult> Pause(Guid id, CancellationToken cancellationToken) => SetEnabled(id, false, cancellationToken);

    /// <summary>Resumes the schedule from now (occurrences during the pause are not caught up).</summary>
    [HttpPost("scripts/{id:guid}/schedule/resume")]
    [Authorize(Policy = AuthorizationPolicies.EngineeringAdministration)]
    public Task<IActionResult> Resume(Guid id, CancellationToken cancellationToken) => SetEnabled(id, true, cancellationToken);

    private async Task<IActionResult> SetEnabled(Guid id, bool enabled, CancellationToken cancellationToken)
    {
        try
        {
            var schedule = await _schedules.SetEnabledAsync(id, enabled, User?.Identity?.Name, cancellationToken);
            return schedule == null ? NotFound(new ApiError(ErrorCode.None, $"Script '{id}' has no schedule.")) : Ok(schedule);
        }
        catch (LuaScheduleValidationException ex)
        {
            return Invalid(ex.Message);
        }
        catch (TenantWriteDeniedException ex)
        {
            return Forbidden(ex.Message);
        }
        catch (LuaScheduleConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    /// <summary>
    /// Runs the script now, for real, in its owner's scope (with its schedule's time budget and targets), records the
    /// run in its history and returns it. 409 while a run of the script is in progress.
    /// </summary>
    [HttpPost("scripts/{id:guid}/schedule/run-now")]
    [Authorize(Policy = AuthorizationPolicies.RemoteExecution)]
    public async Task<IActionResult> RunNow(Guid id, CancellationToken cancellationToken)
    {
        try
        {
            var run = await _schedules.RunNowAsync(id, User?.Identity?.Name, cancellationToken);
            return run == null ? ScriptNotFound(id) : Ok(run);
        }
        catch (LuaScheduleConflictException ex)
        {
            return Conflict(ex.Message);
        }
    }

    /// <summary>The script's run history, newest first (<c>page</c> from 1, <c>pageSize</c> up to 100).</summary>
    [HttpGet("scripts/{id:guid}/runs")]
    [Authorize(Policy = AuthorizationPolicies.RemoteExecution)]
    public async Task<IActionResult> ListRuns(Guid id, CancellationToken cancellationToken, [FromQuery] int page = 1, [FromQuery] int pageSize = 20)
    {
        var runs = await _schedules.ListRunsAsync(id, page, pageSize, cancellationToken);
        return runs == null ? ScriptNotFound(id) : Ok(runs);
    }
}
