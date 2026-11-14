using App.Backend.Api.Dtos;
using App.Backend.Api.Security;
using App.Backend.Api.Services.TaskTracking;
using App.Contracts.Errors;
using App.Contracts.Security;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace App.Backend.Api.Controllers.V1;

/// <summary>
/// The built-in Heimdall task board: native tasks (To do / In progress / Done) of the caller's organization.
/// A status change reaches the tickets linked to the task at once and may auto-close a Resolved ticket.
/// </summary>
[ApiController]
[Route("api/v1/tasks")]
[Authorize]
public sealed class TaskBoardController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly TicketTaskLinkService _links;

    public TaskBoardController(AppDbContext db, TicketTaskLinkService links)
    {
        _db = db;
        _links = links;
    }

    /// <summary>Tasks of the board (optionally by status, assignee or text), with the tickets each is linked to.</summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<TaskBoardTaskDto>>> List(
        [FromQuery] string? status, [FromQuery] string? assignee, [FromQuery] string? q, CancellationToken cancellationToken)
    {
        var query = _db.TaskBoardTasks.AsNoTracking().AsQueryable();
        if (!string.IsNullOrWhiteSpace(status))
        {
            var normalized = TaskBoardStatuses.Normalize(status);
            if (normalized == null) return BadRequest(new ApiError(ErrorCode.InvalidInput, $"Unknown status '{status}' (ToDo, InProgress, Done).", null));
            query = query.Where(t => t.Status == normalized);
        }
        if (!string.IsNullOrWhiteSpace(assignee)) query = query.Where(t => t.Assignee == assignee.Trim());
        if (!string.IsNullOrWhiteSpace(q))
        {
            var text = q.Trim().ToLower();
            query = query.Where(t => t.Title.ToLower().Contains(text) || (t.TaskKey != null && t.TaskKey.ToLower().Contains(text))
                                     || (t.Description != null && t.Description.ToLower().Contains(text)));
        }
        var tasks = await query.OrderBy(t => t.Status).ThenBy(t => t.SortOrder).ThenBy(t => t.CreatedAt).Take(1000).ToListAsync(cancellationToken);
        var tickets = await LinkedTicketsAsync(tasks.Select(t => t.Id).ToList(), cancellationToken);
        return Ok(tasks.Select(t => TaskBoardTaskDto.From(t, tickets.GetValueOrDefault(t.Id))).ToList());
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<TaskBoardTaskDto>> Get(Guid id, CancellationToken cancellationToken)
    {
        var task = await _db.TaskBoardTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (task == null) return TaskNotFound();
        var tickets = await LinkedTicketsAsync(new List<Guid> { id }, cancellationToken);
        return Ok(TaskBoardTaskDto.From(task, tickets.GetValueOrDefault(id)));
    }

    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TaskBoardTaskDto>> Create([FromBody] UpsertTaskBoardTaskRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Trim().Length > 255)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "title is required (at most 255 characters).", null));
        }
        var status = request.Status == null ? TaskBoardStatuses.ToDo : TaskBoardStatuses.Normalize(request.Status);
        if (status == null) return BadRequest(new ApiError(ErrorCode.InvalidInput, $"Unknown status '{request.Status}' (ToDo, InProgress, Done).", null));

        var scope = TenantScopeMiddleware.RequestScope(HttpContext);
        var now = DateTimeOffset.UtcNow;
        var maxOrder = await _db.TaskBoardTasks.Where(t => t.Status == status).Select(t => (double?)t.SortOrder).MaxAsync(cancellationToken) ?? 0;
        var task = new TaskBoardTask
        {
            // A tenant caller's task belongs to its organization. A platform administrator's task belongs to the
            // organization the BFF names from the session (X-Organization-Id), so tickets of that organization can link
            // it; without one it is a shared task.
            OrganizationId = scope == TenantScopeMiddleware.NoOrganizationSentinel ? null
                : scope ?? (Request.Headers["X-Organization-Id"].FirstOrDefault() is { } header && !string.IsNullOrWhiteSpace(header) ? header.Trim() : null),
            Title = request.Title.Trim(),
            Description = request.Description,
            Status = status,
            Assignee = string.IsNullOrWhiteSpace(request.Assignee) ? null : request.Assignee.Trim(),
            DueAt = request.DueAt,
            SortOrder = request.SortOrder ?? maxOrder + 1,
            CreatedBy = CallerName(),
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = status == TaskBoardStatuses.Done ? now : null
        };
        _db.TaskBoardTasks.Add(task);
        await _db.SaveChangesAsync(cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = task.Id }, TaskBoardTaskDto.From(task));
    }

    /// <summary>Edits a task (null fields unchanged); a status change propagates to linked tickets.</summary>
    [HttpPut("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TaskBoardTaskDto>> Update(Guid id, [FromBody] UpsertTaskBoardTaskRequest request, CancellationToken cancellationToken)
    {
        var task = await _db.TaskBoardTasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (task == null) return TaskNotFound();
        if (request.Title != null)
        {
            if (string.IsNullOrWhiteSpace(request.Title) || request.Title.Trim().Length > 255)
            {
                return BadRequest(new ApiError(ErrorCode.InvalidInput, "title must not be empty (at most 255 characters).", null));
            }
            task.Title = request.Title.Trim();
        }
        if (request.Description != null) task.Description = request.Description;
        if (request.Assignee != null) task.Assignee = string.IsNullOrWhiteSpace(request.Assignee) ? null : request.Assignee.Trim();
        if (request.ClearDueAt) task.DueAt = null;
        else if (request.DueAt != null) task.DueAt = request.DueAt;
        if (request.SortOrder != null) task.SortOrder = request.SortOrder.Value;
        string? newStatus = null;
        if (request.Status != null)
        {
            newStatus = TaskBoardStatuses.Normalize(request.Status);
            if (newStatus == null) return BadRequest(new ApiError(ErrorCode.InvalidInput, $"Unknown status '{request.Status}' (ToDo, InProgress, Done).", null));
        }
        return await SaveAsync(task, newStatus, cancellationToken);
    }

    /// <summary>Moves a task to a column (drag and drop on the board).</summary>
    [HttpPost("{id:guid}/move")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TaskBoardTaskDto>> Move(Guid id, [FromBody] MoveTaskBoardTaskRequest request, CancellationToken cancellationToken)
    {
        var status = TaskBoardStatuses.Normalize(request.Status);
        if (status == null) return BadRequest(new ApiError(ErrorCode.InvalidInput, $"Unknown status '{request.Status}' (ToDo, InProgress, Done).", null));
        var task = await _db.TaskBoardTasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (task == null) return TaskNotFound();
        if (request.SortOrder != null) task.SortOrder = request.SortOrder.Value;
        else if (task.Status != status)
        {
            task.SortOrder = (await _db.TaskBoardTasks.Where(t => t.Status == status).Select(t => (double?)t.SortOrder).MaxAsync(cancellationToken) ?? 0) + 1;
        }
        return await SaveAsync(task, status, cancellationToken);
    }

    private async Task<ActionResult<TaskBoardTaskDto>> SaveAsync(TaskBoardTask task, string? newStatus, CancellationToken cancellationToken)
    {
        bool statusChanged = newStatus != null && newStatus != task.Status;
        var now = DateTimeOffset.UtcNow;
        if (statusChanged)
        {
            task.Status = newStatus!;
            task.CompletedAt = newStatus == TaskBoardStatuses.Done ? now : null;
        }
        task.UpdatedAt = now;
        await _db.SaveChangesAsync(cancellationToken);
        // Linked tickets see title / status changes at once (and may close when the last blocking task is done).
        await _links.OnNativeTaskChangedAsync(task, CallerName(), cancellationToken);
        var tickets = await LinkedTicketsAsync(new List<Guid> { task.Id }, cancellationToken);
        return Ok(TaskBoardTaskDto.From(task, tickets.GetValueOrDefault(task.Id)));
    }

    /// <summary>Deletes a task; 409 while it is linked to a ticket (unlink it first, so no ticket loses a blocking task silently).</summary>
    [HttpDelete("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var task = await _db.TaskBoardTasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (task == null) return TaskNotFound();
        var idText = id.ToString();
        var linked = await _db.TicketTaskLinks.IgnoreQueryFilters().AsNoTracking()
            .Where(l => l.Provider == TaskTrackerProviders.Heimdall && l.ExternalId == idText)
            .Select(l => l.MaintenanceTicket!.TicketNumber ?? l.MaintenanceTicketId.ToString())
            .ToListAsync(cancellationToken);
        if (linked.Count > 0)
        {
            return Conflict(new ApiError(ErrorCode.InvalidInput,
                $"Task {task.TaskKey} is linked to {string.Join(", ", linked)}; unlink it first.", null));
        }
        _db.TaskBoardTasks.Remove(task);
        await _db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>The visible tickets each task is linked to.</summary>
    private async Task<Dictionary<Guid, IReadOnlyList<LinkedTicketRefDto>>> LinkedTicketsAsync(List<Guid> taskIds, CancellationToken cancellationToken)
    {
        if (taskIds.Count == 0) return new Dictionary<Guid, IReadOnlyList<LinkedTicketRefDto>>();
        var ids = taskIds.Select(i => i.ToString()).ToList();
        var rows = await (from l in _db.TicketTaskLinks.AsNoTracking()
                          join t in _db.MaintenanceTickets.AsNoTracking() on l.MaintenanceTicketId equals t.Id
                          where l.Provider == TaskTrackerProviders.Heimdall && l.ExternalId != null && ids.Contains(l.ExternalId)
                          select new { l.ExternalId, t.Id, t.TicketNumber, t.Title, t.Status, l.BlocksClosure })
                         .ToListAsync(cancellationToken);
        return rows.GroupBy(r => Guid.Parse(r.ExternalId!))
            .ToDictionary(g => g.Key, g => (IReadOnlyList<LinkedTicketRefDto>)g
                .Select(r => new LinkedTicketRefDto(r.Id, r.TicketNumber, r.Title, r.Status, r.BlocksClosure)).ToList());
    }

    private NotFoundObjectResult TaskNotFound() => NotFound(new ApiError(ErrorCode.EntityNotFound, "Task was not found.", null));

    private string? CallerName()
        => User?.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value
           ?? User?.FindFirst("name")?.Value
           ?? User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
}
