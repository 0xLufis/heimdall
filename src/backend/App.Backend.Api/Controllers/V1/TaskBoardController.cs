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
using Microsoft.Extensions.DependencyInjection;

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
    private readonly TaskBoardService _board;

    public TaskBoardController(AppDbContext db, TicketTaskLinkService links)
        : this(db, new TaskBoardService(db, links))
    {
    }

    [ActivatorUtilitiesConstructor]
    public TaskBoardController(AppDbContext db, TaskBoardService board)
    {
        _db = db;
        _board = board;
    }

    /// <summary>
    /// Tasks of the board with the tickets each is linked to. Filters: status, assignee, priority, severity, q (title,
    /// key, description), linked (true / false), ticketId. Order: sort = manual (default: column, then drag order),
    /// priority, severity, status, due, created, key or title; dir = asc / desc overrides the key's natural direction
    /// (priority / severity / created: descending). Ties are broken by a fixed chain ending in creation time and id.
    /// </summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<TaskBoardTaskDto>>> List(
        [FromQuery] string? status, [FromQuery] string? assignee, [FromQuery] string? q,
        [FromQuery] string? priority, [FromQuery] string? severity, [FromQuery] bool? linked, [FromQuery] Guid? ticketId,
        [FromQuery] string? sort, [FromQuery] string? dir, [FromQuery] int? limit, CancellationToken cancellationToken)
    {
        var filter = new TaskBoardFilter { Assignee = assignee, Text = q, Linked = linked, TicketId = ticketId, Limit = limit };
        if (!string.IsNullOrWhiteSpace(status) && (filter.Status = TaskBoardStatuses.Normalize(status)) == null) return Invalid(TaskBoardRules.UnknownStatus(status));
        if (!string.IsNullOrWhiteSpace(priority) && (filter.Priority = TaskBoardPriorities.Normalize(priority)) == null) return Invalid(TaskBoardRules.UnknownPriority(priority));
        if (!string.IsNullOrWhiteSpace(severity) && (filter.Severity = TaskBoardSeverities.Normalize(severity)) == null) return Invalid(TaskBoardRules.UnknownSeverity(severity));
        if (!string.IsNullOrWhiteSpace(sort) && (filter.Sort = TaskBoardSort.Normalize(sort)) == null)
        {
            return Invalid($"Unknown sort '{sort}' ({string.Join(", ", TaskBoardSort.All)}).");
        }
        if (!string.IsNullOrWhiteSpace(dir))
        {
            filter.Descending = dir.Trim().ToLowerInvariant() switch { "desc" => true, "asc" => false, _ => null };
            if (filter.Descending == null) return Invalid($"Unknown dir '{dir}' (asc, desc).");
        }
        var tasks = await _board.ListAsync(filter, cancellationToken);
        var tickets = await _board.LinkedTicketsAsync(tasks.Select(t => t.Id).ToList(), cancellationToken);
        return Ok(tasks.Select(t => TaskBoardTaskDto.From(t, tickets.GetValueOrDefault(t.Id))).ToList());
    }

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<TaskBoardTaskDto>> Get(Guid id, CancellationToken cancellationToken)
    {
        var task = await _db.TaskBoardTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (task == null) return TaskNotFound();
        return Ok(await DtoAsync(task, cancellationToken));
    }

    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TaskBoardTaskDto>> Create([FromBody] UpsertTaskBoardTaskRequest request, CancellationToken cancellationToken)
    {
        var scope = TenantScopeMiddleware.RequestScope(HttpContext);
        // A tenant caller's task belongs to its organization. A platform administrator's task belongs to the
        // organization the BFF names from the session (X-Organization-Id), so tickets of that organization can link
        // it; without one it is a shared task.
        var organization = scope == TenantScopeMiddleware.NoOrganizationSentinel ? null
            : scope ?? (Request.Headers["X-Organization-Id"].FirstOrDefault() is { } header && !string.IsNullOrWhiteSpace(header) ? header.Trim() : null);
        var draft = new TaskBoardDraft
        {
            Title = request.Title ?? string.Empty,
            Description = request.Description,
            Status = request.Status,
            Priority = request.Priority,
            Severity = request.Severity,
            Assignee = request.Assignee,
            DueAt = request.DueAt
        };
        try
        {
            var task = await _board.CreateAsync(draft, organization, CallerName(), request.SortOrder, cancellationToken: cancellationToken);
            return CreatedAtAction(nameof(Get), new { id = task.Id }, TaskBoardTaskDto.From(task));
        }
        catch (TaskLinkException ex)
        {
            return StatusCode(ex.StatusCode, new ApiError(ex.Code, ex.Message, null));
        }
    }

    /// <summary>Edits a task (null fields unchanged); a status change propagates to linked tickets.</summary>
    [HttpPut("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TaskBoardTaskDto>> Update(Guid id, [FromBody] UpsertTaskBoardTaskRequest request, CancellationToken cancellationToken)
    {
        var task = await _db.TaskBoardTasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (task == null) return TaskNotFound();
        var changes = new TaskBoardChanges
        {
            Title = request.Title,
            Description = request.Description,
            Status = request.Status,
            Priority = request.Priority,
            Severity = request.Severity,
            Assignee = request.Assignee,
            DueAt = request.DueAt,
            ClearDueAt = request.ClearDueAt
        };
        return await ChangeAsync(task, changes, request.SortOrder, cancellationToken);
    }

    /// <summary>Moves a task to a column (drag and drop on the board).</summary>
    [HttpPost("{id:guid}/move")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TaskBoardTaskDto>> Move(Guid id, [FromBody] MoveTaskBoardTaskRequest request, CancellationToken cancellationToken)
    {
        if (TaskBoardStatuses.Normalize(request.Status) == null) return Invalid(TaskBoardRules.UnknownStatus(request.Status));
        var task = await _db.TaskBoardTasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (task == null) return TaskNotFound();
        return await ChangeAsync(task, new TaskBoardChanges { Status = request.Status }, request.SortOrder, cancellationToken);
    }

    private async Task<ActionResult<TaskBoardTaskDto>> ChangeAsync(TaskBoardTask task, TaskBoardChanges changes, double? sortOrder, CancellationToken cancellationToken)
    {
        try
        {
            // Linked tickets see title / status changes at once (and may close when the last blocking task is done).
            await _board.ChangeAsync(task, changes, CallerName(), sortOrder, cancellationToken);
        }
        catch (TaskLinkException ex)
        {
            return StatusCode(ex.StatusCode, new ApiError(ex.Code, ex.Message, null));
        }
        return Ok(await DtoAsync(task, cancellationToken));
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

    private async Task<TaskBoardTaskDto> DtoAsync(TaskBoardTask task, CancellationToken cancellationToken)
    {
        var tickets = await _board.LinkedTicketsAsync(new List<Guid> { task.Id }, cancellationToken);
        return TaskBoardTaskDto.From(task, tickets.GetValueOrDefault(task.Id));
    }

    private BadRequestObjectResult Invalid(string message) => BadRequest(new ApiError(ErrorCode.InvalidInput, message, null));

    private NotFoundObjectResult TaskNotFound() => NotFound(new ApiError(ErrorCode.EntityNotFound, "Task was not found.", null));

    private string? CallerName()
        => User?.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value
           ?? User?.FindFirst("name")?.Value
           ?? User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
}
