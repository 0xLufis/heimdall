using Heimdall.Backend.Api.Services.LuaAccess;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// Access requests for Lua scripts (<see cref="LuaAccessRequestService"/>): a script runs as its last editor; when
/// it needs a right that user lacks, its owner files a request, a manager of the script's organisation or a platform
/// administrator decides, and the approved request is a grant for the script as it is (its source).
/// </summary>
[ApiController]
[Route("api/v1/lua")]
[Authorize]
[PlatformModule(PlatformModuleId.Core)]
public class LuaAccessRequestController : ControllerBase
{
    private readonly LuaAccessRequestService _requests;

    private readonly IAuthorizationService _authorization;

    public LuaAccessRequestController(LuaAccessRequestService requests, IAuthorizationService authorization)
    {
        _requests = requests;
        _authorization = authorization;
    }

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
            return StatusCode(ex.StatusCode, Refusal(code, ex.Message));
        }
    }

    /// <summary>
    /// The error body of a refusal: <c>message</c> is the service's reason (what clients show), not the generic text
    /// of the error code; <c>details</c> repeats it for clients that read the reason there (where it was before).
    /// </summary>
    private static ApiError Refusal(ErrorCode code, string reason) => new(code, reason, reason);

    /// <summary>The rights a script can be granted, with the policy the REST API asks for the same write.</summary>
    /// <remarks>
    /// With <c>scriptId</c>, each right carries <c>alreadyHeld</c>: true when that script's run-as user holds the right
    /// in the script's scope or a grant is in force, i.e. when filing a request for it answers 409 for that reason.
    /// The script must be readable by the caller (RemoteExecution, else 403; outside the caller's organisations, 404),
    /// as <c>GET scripts/{id}</c>. Without <c>scriptId</c> the flag is false.
    /// </remarks>
    [HttpGet("access-rights")]
    public async Task<IActionResult> Rights([FromQuery] Guid? scriptId, CancellationToken cancellationToken)
    {
        if (scriptId != null && !(await _authorization.AuthorizeAsync(User, AuthorizationPolicies.RemoteExecution)).Succeeded)
        {
            return StatusCode(StatusCodes.Status403Forbidden, Refusal(ErrorCode.AccessDenied, "Reading a script needs the RemoteExecution right."));
        }
        return await RunAsync(() => _requests.RightsAsync(scriptId, cancellationToken));
    }

    /// <summary>Files a request for a right the script's run-as user lacks: <c>{ right, reason }</c>.</summary>
    /// <remarks>
    /// 409 (<c>DuplicateEntity</c>) with the reason as <c>message</c>: the run-as user already holds the right, a
    /// grant is in force, the script has no run-as user yet, or a request for this right on this script is already
    /// waiting for a decision (with who filed it and when).
    /// </remarks>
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
