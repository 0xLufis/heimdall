using App.Backend.Api.Services.LuaAccess;
using App.Contracts.Errors;
using App.Contracts.Security;
using App.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace App.Backend.Api.Controllers.V1;

/// <summary>
/// Access requests for Lua scripts (<see cref="LuaAccessRequestService"/>): a script runs as its last editor; when
/// it needs a right that user lacks, its owner files a request, a manager of the script's organisation or a platform
/// administrator decides, and the approved request is a grant for the script as it is (its source).
/// </summary>
[ApiController]
[Route("api/v1/lua")]
[Authorize]
public class LuaAccessRequestController : ControllerBase
{
    private readonly LuaAccessRequestService _requests;

    public LuaAccessRequestController(LuaAccessRequestService requests) => _requests = requests;

    private async Task<IActionResult> RunAsync<T>(Func<Task<T>> action, bool created = false)
    {
        try
        {
            var value = await action();
            return created ? StatusCode(StatusCodes.Status201Created, value) : Ok(value);
        }
        catch (LuaAccessRequestException ex)
        {
            var code = ex.StatusCode switch
            {
                StatusCodes.Status403Forbidden => ErrorCode.AccessDenied,
                StatusCodes.Status409Conflict => ErrorCode.DuplicateEntity,
                StatusCodes.Status404NotFound => ErrorCode.None,
                _ => ErrorCode.InvalidInput
            };
            return StatusCode(ex.StatusCode, new ApiError(code, ex.Message));
        }
    }

    /// <summary>The rights a script can be granted, with the policy the REST API asks for the same write.</summary>
    [HttpGet("access-rights")]
    public IActionResult Rights() => Ok(LuaAccessRights.All.Select(right => new
    {
        right,
        requiredPolicy = App.Infrastructure.Services.LuaAccess.LuaAccessRules.RequiredPolicy(right)
    }));

    /// <summary>Files a request for a right the script's run-as user lacks: <c>{ right, reason }</c>.</summary>
    [HttpPost("scripts/{id:guid}/access-requests")]
    [Authorize(Policy = AuthorizationPolicies.EngineeringAdministration)]
    public Task<IActionResult> File(Guid id, [FromBody] FileLuaAccessRequest body, CancellationToken cancellationToken) =>
        RunAsync(() => _requests.FileAsync(id, body, User, cancellationToken), created: true);

    /// <summary>The requests and grants of one script.</summary>
    [HttpGet("scripts/{id:guid}/access-requests")]
    [Authorize(Policy = AuthorizationPolicies.RemoteExecution)]
    public Task<IActionResult> ForScript(Guid id, [FromQuery] string? status, CancellationToken cancellationToken) =>
        RunAsync(() => _requests.ListAsync("script", id, status, User, cancellationToken));

    /// <summary>
    /// <c>view=mine</c> (default: filed by the caller), <c>approvals</c> (pending ones the caller may decide) or
    /// <c>all</c> (the caller's organisation scope); optional <c>status</c>.
    /// </summary>
    [HttpGet("access-requests")]
    public Task<IActionResult> List([FromQuery] string? view, [FromQuery] string? status, CancellationToken cancellationToken) =>
        RunAsync(() => _requests.ListAsync(string.Equals(view, "script", StringComparison.OrdinalIgnoreCase) ? "mine" : view, null, status, User, cancellationToken));

    /// <summary>Approves a pending request: <c>{ note?, expiresAt? }</c>. A manager of the script's organisation or a platform administrator, never the requester.</summary>
    [HttpPost("access-requests/{id:guid}/approve")]
    public Task<IActionResult> Approve(Guid id, [FromBody] DecideLuaAccessRequest? body, CancellationToken cancellationToken) =>
        RunAsync(() => _requests.ApproveAsync(id, body, User, cancellationToken));

    [HttpPost("access-requests/{id:guid}/reject")]
    public Task<IActionResult> Reject(Guid id, [FromBody] DecideLuaAccessRequest? body, CancellationToken cancellationToken) =>
        RunAsync(() => _requests.RejectAsync(id, body, User, cancellationToken));

    /// <summary>Revokes an approved grant.</summary>
    [HttpPost("access-requests/{id:guid}/revoke")]
    public Task<IActionResult> Revoke(Guid id, [FromBody] DecideLuaAccessRequest? body, CancellationToken cancellationToken) =>
        RunAsync(() => _requests.RevokeAsync(id, body, User, cancellationToken));

    /// <summary>Withdraws the caller's own pending request.</summary>
    [HttpPost("access-requests/{id:guid}/cancel")]
    public Task<IActionResult> Cancel(Guid id, CancellationToken cancellationToken) =>
        RunAsync(() => _requests.CancelAsync(id, User, cancellationToken));
}
