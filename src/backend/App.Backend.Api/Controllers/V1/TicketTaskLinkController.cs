using App.Backend.Api.Dtos;
using App.Backend.Api.Services.TaskTracking;
using App.Contracts.Errors;
using App.Contracts.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace App.Backend.Api.Controllers.V1;

/// <summary>
/// Tasks linked to a maintenance ticket (native board tasks, Jira issues, generic tracker issues). While a link
/// that blocks closure is not done, every close path answers 409 (<c>TicketClosureGate</c>). The ticket must be
/// visible to the caller (tenant scope), else 404.
/// </summary>
[ApiController]
[Route("api/v1/tickets/{ticketId:guid}/task-links")]
[Authorize]
public sealed class TicketTaskLinkController : ControllerBase
{
    private readonly TicketTaskLinkService _links;

    public TicketTaskLinkController(TicketTaskLinkService links)
    {
        _links = links;
    }

    /// <summary>The ticket's links and whether it can be closed (with the reason when not).</summary>
    [HttpGet]
    public async Task<ActionResult<TicketTaskLinksDto>> List(Guid ticketId, CancellationToken cancellationToken)
    {
        var result = await _links.GetLinksAsync(ticketId, cancellationToken);
        return result == null ? TicketNotFound() : Ok(result);
    }

    /// <summary>Links an existing task by key, id or URL (400 when the tracker does not know it, 409 when already linked).</summary>
    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public Task<ActionResult<TicketTaskLinkDto>> Add(Guid ticketId, [FromBody] AddTicketTaskLinkRequest request, CancellationToken cancellationToken)
        => Run(async () => (ActionResult<TicketTaskLinkDto>)StatusCode(StatusCodes.Status201Created,
            await _links.AddLinkAsync(ticketId, request, CallerName(), cancellationToken)));

    /// <summary>Creates a native task or a Jira issue from the ticket and links it (502 when the tracker refuses).</summary>
    [HttpPost("create")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public Task<ActionResult<TicketTaskLinkDto>> Create(Guid ticketId, [FromBody] CreateLinkedTaskRequest request, CancellationToken cancellationToken)
        => Run(async () => (ActionResult<TicketTaskLinkDto>)StatusCode(StatusCodes.Status201Created,
            await _links.CreateLinkedTaskAsync(ticketId, request, CallerName(), cancellationToken)));

    /// <summary>Changes whether the link blocks closure.</summary>
    [HttpPatch("{linkId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public Task<ActionResult<TicketTaskLinkDto>> Update(Guid ticketId, Guid linkId, [FromBody] UpdateTicketTaskLinkRequest request, CancellationToken cancellationToken)
        => Run(async () =>
        {
            var updated = await _links.UpdateLinkAsync(ticketId, linkId, request, CallerName(), cancellationToken);
            return updated == null ? (ActionResult<TicketTaskLinkDto>)LinkNotFound() : Ok(updated);
        });

    /// <summary>Removes the link; the task itself is not deleted.</summary>
    [HttpDelete("{linkId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> Remove(Guid ticketId, Guid linkId, CancellationToken cancellationToken)
        => await _links.RemoveLinkAsync(ticketId, linkId, CallerName(), cancellationToken) ? NoContent() : LinkNotFound();

    /// <summary>Re-reads all linked tasks from their trackers (may auto-close a Resolved ticket).</summary>
    [HttpPost("refresh")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TicketTaskLinksDto>> RefreshAll(Guid ticketId, CancellationToken cancellationToken)
    {
        var result = await _links.RefreshAsync(ticketId, null, CallerName(), cancellationToken);
        return result == null ? TicketNotFound() : Ok(result);
    }

    /// <summary>Re-reads one linked task.</summary>
    [HttpPost("{linkId:guid}/refresh")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TicketTaskLinksDto>> Refresh(Guid ticketId, Guid linkId, CancellationToken cancellationToken)
    {
        var result = await _links.RefreshAsync(ticketId, linkId, CallerName(), cancellationToken);
        return result == null ? LinkNotFound() : Ok(result);
    }

    private async Task<ActionResult<T>> Run<T>(Func<Task<ActionResult<T>>> action)
    {
        try
        {
            return await action();
        }
        catch (TaskLinkException ex)
        {
            return StatusCode(ex.StatusCode, new ApiError(ex.Code, ex.Message, null));
        }
    }

    private NotFoundObjectResult TicketNotFound() => NotFound(new ApiError(ErrorCode.TicketNotFound));
    private NotFoundObjectResult LinkNotFound() => NotFound(new ApiError(ErrorCode.EntityNotFound, "The ticket or the task link was not found.", null));

    private string? CallerName()
        => User?.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value
           ?? User?.FindFirst("name")?.Value
           ?? User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
}
