namespace Heimdall.Backend.Api.Controllers.V1;

using System;
using Heimdall.Backend.Api.Dtos;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Entities;
using Heimdall.Contracts.Errors;
using Heimdall.Shared.Lua.Models;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

[ApiController]
[Route("api/v1/lua")]
[Authorize]
[PlatformModule(PlatformModuleId.Core)]
public class LuaScriptController : ControllerBase
{
    private static readonly int MaxStoredScriptLength = new Heimdall.Lua.Sandbox.LuaSandboxOptions().MaxScriptLength;
    private readonly ILuaAutomationService _luaService;

    public LuaScriptController(ILuaAutomationService luaService)
    {
        _luaService = luaService;
    }

    /// <summary>
    /// Lists all plant-specific automation scripts (including source), restricted to roles that may run them.
    /// </summary>
    [HttpGet("scripts")]
    [Authorize(Policy = AuthorizationPolicies.RemoteExecution)]
    public async Task<IActionResult> ListScripts(CancellationToken cancellationToken)
    {
        var scripts = await _luaService.ListScriptsAsync(cancellationToken);
        return Ok(scripts);
    }

    /// <summary>
    /// Gets a single script definition by ID.
    /// </summary>
    [HttpGet("scripts/{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.RemoteExecution)]
    public async Task<IActionResult> GetScript(Guid id, CancellationToken cancellationToken)
    {
        var script = await _luaService.GetScriptAsync(id, cancellationToken);
        if (script == null)
        {
            return NotFound(new ApiError(ErrorCode.None, $"Script with ID '{id}' was not found."));
        }
        return Ok(script);
    }

    /// <summary>
    /// Creates a new plant automation script.
    /// </summary>
    [HttpPost("scripts")]
    [Authorize(Policy = AuthorizationPolicies.EngineeringAdministration)]
    public async Task<IActionResult> CreateScript([FromBody] LuaScriptRecord script, CancellationToken cancellationToken)
    {
        if (script == null || string.IsNullOrWhiteSpace(script.Name) || string.IsNullOrWhiteSpace(script.Code))
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "Script name and code are required."));
        }
        if (script.Code.Length > MaxStoredScriptLength)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, $"Script code exceeds {MaxStoredScriptLength} characters."));
        }

        LuaScriptRecord created;
        try
        {
            created = await _luaService.CreateScriptAsync(script, User?.Identity?.Name, cancellationToken);
        }
        catch (LuaScriptAccessDeniedException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied, ex.Message));
        }
        return CreatedAtAction(nameof(GetScript), new { id = created.Id }, created);
    }

    /// <summary>
    /// Updates an existing plant automation script.
    /// </summary>
    [HttpPut("scripts/{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.EngineeringAdministration)]
    public async Task<IActionResult> UpdateScript(Guid id, [FromBody] LuaScriptRecord script, CancellationToken cancellationToken)
    {
        if (script == null || string.IsNullOrWhiteSpace(script.Code))
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "Script payload is required."));
        }
        if (script.Code.Length > MaxStoredScriptLength)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, $"Script code exceeds {MaxStoredScriptLength} characters."));
        }

        LuaScriptRecord? updated;
        try
        {
            updated = await _luaService.UpdateScriptAsync(id, script, cancellationToken);
        }
        catch (LuaScriptAccessDeniedException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied, ex.Message));
        }
        if (updated == null)
        {
            return NotFound(new ApiError(ErrorCode.None, $"Script with ID '{id}' was not found."));
        }
        return Ok(updated);
    }

    /// <summary>
    /// Deletes a script by ID.
    /// </summary>
    [HttpDelete("scripts/{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.EngineeringAdministration)]
    public async Task<IActionResult> DeleteScript(Guid id, CancellationToken cancellationToken)
    {
        bool deleted;
        try
        {
            deleted = await _luaService.DeleteScriptAsync(id, cancellationToken);
        }
        catch (LuaScriptAccessDeniedException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied, ex.Message));
        }
        if (!deleted)
        {
            return NotFound(new ApiError(ErrorCode.None, $"Script with ID '{id}' was not found."));
        }
        return NoContent();
    }

    /// <summary>
    /// Executes a registered script by ID. <c>?dryRun=true</c> records its writes instead of applying them.
    /// </summary>
    [HttpPost("scripts/{id:guid}/run")]
    [Authorize(Policy = AuthorizationPolicies.RemoteExecution)]
    public async Task<IActionResult> RunScript(
        Guid id,
        [FromBody] Dictionary<string, object?>? context,
        CancellationToken cancellationToken,
        [FromQuery] bool dryRun = false)
    {
        var result = await _luaService.RunScriptAsync(id, context, dryRun, cancellationToken);
        if (result == null)
        {
            return NotFound(new ApiError(ErrorCode.None, $"Script with ID '{id}' was not found."));
        }
        return Ok(result);
    }

    /// <summary>
    /// Test run: evaluates an arbitrary Lua snippet in the sandbox with optional context. By default
    /// (<c>dryRun</c> omitted or true) reads see live data and writes are only returned in <c>recordedWrites</c>,
    /// not applied. <c>dryRun: false</c> APPLIES the writes (tickets, tasks, machines) like a stored script run.
    /// Ad-hoc code has the same power as a stored script (it can mutate machines and tickets), so it
    /// requires the script-authoring policy rather than the broader RemoteExecution policy.
    /// </summary>
    [HttpPost("execute")]
    [Authorize(Policy = AuthorizationPolicies.EngineeringAdministration)]
    public async Task<IActionResult> TestExecute(
        [FromBody] ExecuteLuaRequestDto request,
        CancellationToken cancellationToken)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.Code))
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "Lua code is required."));
        }

        var result = await _luaService.TestExecuteAsync(request.Code, request.Context, request.DryRun, cancellationToken);
        return Ok(result);
    }

    /// <summary>
    /// Returns dynamic UI extensions registered by plant Lua scripts.
    /// </summary>
    [HttpGet("ui-extensions")]
    public async Task<IActionResult> GetUiExtensions([FromQuery] LuaUiTargetZone? zone, CancellationToken cancellationToken)
    {
        var extensions = await _luaService.GetUiExtensionsAsync(zone, cancellationToken);
        return Ok(extensions);
    }

    /// <summary>
    /// Invokes the Lua handler for a registered dynamic UI action.
    /// </summary>
    [HttpPost("ui-extensions/{extensionId}/invoke")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> InvokeUiAction(
        string extensionId,
        [FromBody] InvokeUiActionRequestDto? request,
        CancellationToken cancellationToken)
    {
        var result = await _luaService.InvokeUiActionAsync(extensionId, request?.Context, cancellationToken);
        if (result == null)
        {
            return NotFound(new ApiError(ErrorCode.None, $"UI action '{extensionId}' is not registered."));
        }
        return Ok(result);
    }

    /// <summary>
    /// Evaluates active telemetry Lua rules against an incoming data point.
    /// </summary>
    [HttpPost("telemetry/evaluate")]
    [Authorize(Policy = AuthorizationPolicies.RemoteExecution)]
    public async Task<IActionResult> EvaluateTelemetry(
        [FromBody] EvaluateTelemetryLuaRequestDto request,
        CancellationToken cancellationToken)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.MachineId) || string.IsNullOrWhiteSpace(request.Metric))
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "MachineId and Metric are required."));
        }

        var results = await _luaService.EvaluateTelemetryChangeAsync(request.MachineId, request.Metric, request.Value, cancellationToken);
        return Ok(results);
    }

    /// <summary>
    /// Evaluates SLA preventive maintenance rules across plant stations.
    /// </summary>
    [HttpPost("sla/evaluate")]
    [Authorize(Policy = AuthorizationPolicies.RemoteExecution)]
    public async Task<IActionResult> EvaluateSlaRules(CancellationToken cancellationToken)
    {
        var results = await _luaService.EvaluateSlaPreventiveRulesAsync(cancellationToken);
        return Ok(results);
    }
}
