using System.Security.Claims;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services.TaskTracking;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// The built-in Heimdall task board: native tasks (To do / In progress / Done) of the caller's organization, their
/// dependencies (blockers), comments, mentions and the organisational overview. A status change reaches the tickets
/// linked to the task at once and may auto-close a Resolved ticket; a move to Done is refused while a blocker is open.
/// </summary>
[ApiController]
[Route("api/v1/tasks")]
[Authorize]
[PlatformModule(PlatformModuleId.Ticketing)]
public sealed class TaskBoardController : ControllerBase
{
    /// <summary>Default and largest number of picker candidates per kind.</summary>
    private const int DefaultCandidatesPerKind = 5;
    private const int MaxCandidatesPerKind = 20;
    /// <summary>Shortest picker query (the global search needs two characters).</summary>
    private const int MinCandidateQueryLength = 2;

    private readonly AppDbContext _db;
    private readonly TaskBoardService _board;
    private readonly TaskBoardOverviewService _overview;

    public TaskBoardController(AppDbContext db, TicketTaskLinkService links)
        : this(db, new TaskBoardService(db, links))
    {
    }

    [ActivatorUtilitiesConstructor]
    public TaskBoardController(AppDbContext db, TaskBoardService board, TaskBoardOverviewService? overview = null)
    {
        _db = db;
        _board = board;
        _overview = overview ?? new TaskBoardOverviewService(db);
    }

    /// <summary>
    /// Tasks of the board with the tickets each is linked to and their relations. Filters: status, assignee (text),
    /// assigneeUserId, priority, severity, q (title, key, description), linked (true / false), ticketId, blocked
    /// (true / false), mentions (kind:id). Order: sort = manual (default: column, then drag order), priority, severity,
    /// status, due, created, key or title; dir = asc / desc overrides the key's natural direction (priority / severity /
    /// created: descending). Ties are broken by a fixed chain ending in creation time and id.
    /// </summary>
    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<TaskBoardTaskDto>>> List(
        [FromQuery] string? status, [FromQuery] string? assignee, [FromQuery] string? q,
        [FromQuery] string? priority, [FromQuery] string? severity, [FromQuery] bool? linked, [FromQuery] Guid? ticketId,
        [FromQuery] string? sort, [FromQuery] string? dir, [FromQuery] int? limit, CancellationToken cancellationToken,
        [FromQuery] bool? blocked = null, [FromQuery] string? mentions = null, [FromQuery] string? assigneeUserId = null)
    {
        var filter = new TaskBoardFilter { Assignee = assignee, AssigneeUserId = assigneeUserId, Text = q, Linked = linked, TicketId = ticketId, Limit = limit, Blocked = blocked };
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
        if (!string.IsNullOrWhiteSpace(mentions))
        {
            if (TaskMentions.ParseFilter(mentions) is not { } target)
            {
                return Invalid($"mentions must be kind:id with a kind of {string.Join(", ", TaskMentionKinds.All)} (got '{mentions}').");
            }
            (filter.MentionKind, filter.MentionTargetId) = target;
        }
        var tasks = await _board.ListAsync(filter, cancellationToken);
        var ids = tasks.Select(t => t.Id).ToList();
        var tickets = await _board.LinkedTicketsAsync(ids, cancellationToken);
        var relations = await _board.RelationsAsync(ids, cancellationToken);
        return Ok(tasks.Select(t => TaskBoardTaskDto.From(t, tickets.GetValueOrDefault(t.Id), relations.GetValueOrDefault(t.Id))).ToList());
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
        // session's active organization, so tickets of that organization can link it; without one it is a shared
        // task. Never a client header: the browser calls this directly. A user without an organisation creates
        // nothing, as on every other create path: its task would be a shared one that no tenant may change.
        if (scope == TenantScopeMiddleware.NoOrganizationSentinel)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                "Your account has no organisation; tasks cannot be created for it.", null));
        }
        var organization = scope ?? TenantScopeMiddleware.SessionOrganization(User);
        var draft = new TaskBoardDraft
        {
            Title = request.Title ?? string.Empty,
            Description = request.Description,
            Status = request.Status,
            Priority = request.Priority,
            Severity = request.Severity,
            Assignee = request.Assignee,
            AssigneeUserId = request.AssigneeUserId,
            DueAt = request.DueAt
        };
        try
        {
            var task = await _board.CreateAsync(draft, organization, CallerName(), request.SortOrder, cancellationToken: cancellationToken);
            return CreatedAtAction(nameof(Get), new { id = task.Id }, await DtoAsync(task, cancellationToken));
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
        if (SharedTaskReadOnly(task) is { } readOnly) return readOnly;
        var changes = new TaskBoardChanges
        {
            Title = request.Title,
            Description = request.Description,
            Status = request.Status,
            Priority = request.Priority,
            Severity = request.Severity,
            Assignee = request.Assignee,
            AssigneeUserId = request.AssigneeUserId,
            DueAt = request.DueAt,
            ClearDueAt = request.ClearDueAt
        };
        return await ChangeAsync(task, changes, request.SortOrder, cancellationToken);
    }

    /// <summary>Moves a task to a column (drag and drop on the board); Done is refused (409 TaskBlocked) while a blocker is open.</summary>
    [HttpPost("{id:guid}/move")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TaskBoardTaskDto>> Move(Guid id, [FromBody] MoveTaskBoardTaskRequest request, CancellationToken cancellationToken)
    {
        if (TaskBoardStatuses.Normalize(request.Status) == null) return Invalid(TaskBoardRules.UnknownStatus(request.Status));
        var task = await _db.TaskBoardTasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (task == null) return TaskNotFound();
        if (SharedTaskReadOnly(task) is { } readOnly) return readOnly;
        return await ChangeAsync(task, new TaskBoardChanges { Status = request.Status }, request.SortOrder, cancellationToken);
    }

    private async Task<ActionResult<TaskBoardTaskDto>> ChangeAsync(TaskBoardTask task, TaskBoardChanges changes, double? sortOrder, CancellationToken cancellationToken)
    {
        try
        {
            // Linked tickets see title / status changes at once (and may close when the last blocking task is done).
            await _board.ChangeAsync(task, changes, CallerName(), sortOrder, cancellationToken);
        }
        catch (TaskBlockedException ex)
        {
            return Conflict(TaskBlockedError.From(ex));
        }
        catch (TaskLinkException ex)
        {
            return StatusCode(ex.StatusCode, new ApiError(ex.Code, ex.Message, null));
        }
        return Ok(await DtoAsync(task, cancellationToken));
    }

    /// <summary>
    /// Deletes a task with its dependencies, comments and mentions; 409 while it is linked to a ticket (unlink it first,
    /// so no ticket loses a blocking task silently).
    /// </summary>
    [HttpDelete("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var task = await _db.TaskBoardTasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (task == null) return TaskNotFound();
        if (SharedTaskReadOnly(task) is { } readOnly) return readOnly;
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
        await _board.DeleteAsync(task, cancellationToken);
        return NoContent();
    }

    // ------------------------------------------------------------------ dependencies

    /// <summary>
    /// Makes the task wait for another (<c>blocker</c>: id or key). Answers the task. 404 unknown task / blocker, 400 self,
    /// too many blockers or (CrossOrganizationReference) another organization's task, 409 DuplicateEntity / TaskDependencyCycle.
    /// </summary>
    [HttpPost("{id:guid}/blockers")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TaskBoardTaskDto>> AddBlocker(Guid id, [FromBody] AddTaskBlockerRequest request, CancellationToken cancellationToken)
    {
        var blocker = !string.IsNullOrWhiteSpace(request.Blocker) ? request.Blocker.Trim() : request.BlockerId?.ToString();
        if (blocker == null) return Invalid("blocker (task id or key) is required.");
        var task = await _db.TaskBoardTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (task == null) return TaskNotFound();
        if (SharedTaskReadOnly(task) is { } readOnly) return readOnly;
        try
        {
            await _board.AddBlockerAsync(task, blocker, CallerName(), cancellationToken);
        }
        catch (TaskLinkException ex)
        {
            return StatusCode(ex.StatusCode, new ApiError(ex.Code, ex.Message, null));
        }
        return Ok(await DtoAsync(task, cancellationToken));
    }

    /// <summary>Removes a dependency (<c>blockerId</c>: the blocking task's id or key). Answers the task; 404 when the pair does not exist.</summary>
    [HttpDelete("{id:guid}/blockers/{blockerId}")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TaskBoardTaskDto>> RemoveBlocker(Guid id, string blockerId, CancellationToken cancellationToken)
    {
        var task = await _db.TaskBoardTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (task == null) return TaskNotFound();
        if (SharedTaskReadOnly(task) is { } readOnly) return readOnly;
        try
        {
            await _board.RemoveBlockerAsync(task, blockerId, cancellationToken);
        }
        catch (TaskLinkException ex)
        {
            return StatusCode(ex.StatusCode, new ApiError(ex.Code, ex.Message, null));
        }
        return Ok(await DtoAsync(task, cancellationToken));
    }

    // ------------------------------------------------------------------ comments

    /// <summary>The comments of a task, oldest first.</summary>
    [HttpGet("{id:guid}/comments")]
    public async Task<ActionResult<IReadOnlyList<TaskCommentDto>>> Comments(Guid id, CancellationToken cancellationToken)
    {
        if (!await _db.TaskBoardTasks.AsNoTracking().AnyAsync(t => t.Id == id, cancellationToken)) return TaskNotFound();
        var comments = await _board.CommentsAsync(id, cancellationToken);
        var colleagues = await ColleaguesAmongAsync(comments.Select(c => c.Comment), cancellationToken);
        return Ok(comments.Select(c => TaskCommentDto.From(c, TaskCommentPermissions.CanEdit(User, c.Comment, _db.CurrentOrganizationId, colleagues.Contains))).ToList());
    }

    /// <summary>Adds a comment as the caller; mentions in the body are resolved and recorded.</summary>
    [HttpPost("{id:guid}/comments")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TaskCommentDto>> AddComment(Guid id, [FromBody] UpsertTaskCommentRequest request, CancellationToken cancellationToken)
    {
        var task = await _db.TaskBoardTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        if (task == null) return TaskNotFound();
        try
        {
            var comment = await _board.AddCommentAsync(task, request.Body, CallerId(), CallerName(), cancellationToken);
            // The caller wrote it: always theirs to change.
            return StatusCode(StatusCodes.Status201Created, TaskCommentDto.From(comment, true));
        }
        catch (TaskLinkException ex)
        {
            return StatusCode(ex.StatusCode, new ApiError(ex.Code, ex.Message, null));
        }
    }

    /// <summary>Edits a comment (its author or a comment moderator, else 403).</summary>
    [HttpPut("{id:guid}/comments/{commentId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TaskCommentDto>> EditComment(Guid id, Guid commentId, [FromBody] UpsertTaskCommentRequest request, CancellationToken cancellationToken)
    {
        var task = await _db.TaskBoardTasks.AsNoTracking().FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        var comment = task == null ? null : await _board.FindCommentAsync(id, commentId, cancellationToken);
        if (task == null || comment == null) return CommentNotFound();
        if (!await MayChangeCommentAsync(comment, cancellationToken)) return NotAuthor();
        try
        {
            var edited = await _board.EditCommentAsync(task, comment, request.Body, cancellationToken);
            return Ok(TaskCommentDto.From(edited, true));
        }
        catch (TaskLinkException ex)
        {
            return StatusCode(ex.StatusCode, new ApiError(ex.Code, ex.Message, null));
        }
    }

    /// <summary>Deletes a comment (its author or a comment moderator, else 403).</summary>
    [HttpDelete("{id:guid}/comments/{commentId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> DeleteComment(Guid id, Guid commentId, CancellationToken cancellationToken)
    {
        var comment = await _board.FindCommentAsync(id, commentId, cancellationToken);
        if (comment == null) return CommentNotFound();
        if (!await MayChangeCommentAsync(comment, cancellationToken)) return NotAuthor();
        await _board.DeleteCommentAsync(comment, cancellationToken);
        return NoContent();
    }

    // ------------------------------------------------------------------ mentions and overview

    /// <summary>
    /// Candidates for the mention picker: <c>q</c> (at least two characters; shorter answers an empty list), <c>kinds</c>
    /// (comma-separated, default all), <c>limit</c> per kind (1-20, default 5). Tenant-scoped; stations, controllers,
    /// tickets, inventory and users come from the global search.
    /// </summary>
    [HttpGet("mention-targets")]
    public async Task<ActionResult<IReadOnlyList<TaskMentionCandidateDto>>> MentionTargets(
        [FromQuery] string? q, [FromQuery] string? kinds, [FromQuery] int? limit, CancellationToken cancellationToken)
    {
        var requested = new List<string>();
        foreach (var raw in (kinds ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var kind = TaskMentionKinds.Normalize(raw);
            if (kind == null) return Invalid($"Unknown mention kind '{raw}' ({string.Join(", ", TaskMentionKinds.All)}).");
            if (!requested.Contains(kind)) requested.Add(kind);
        }
        var query = q?.Trim() ?? string.Empty;
        if (query.Length < MinCandidateQueryLength) return Ok(Array.Empty<TaskMentionCandidateDto>());
        var perKind = Math.Clamp(limit ?? DefaultCandidatesPerKind, 1, MaxCandidatesPerKind);
        var candidates = await _board.Mentions.SearchAsync(query, requested, perKind, cancellationToken);
        return Ok(candidates.Select(c => new TaskMentionCandidateDto(c.Kind, c.Id, c.Label, c.Detail, c.Url, c.Score,
            TaskMentions.Token(c.Kind, c.Id, c.Label) ?? string.Empty)).Where(c => c.Token.Length > 0).ToList());
    }

    /// <summary>
    /// The organisational overview: <c>scope</c> = mine | team | organization (default organization), <c>groupBy</c> =
    /// assignee | personnelGroup | status (default assignee), <c>dueSoonDays</c> (1-90, default 3), <c>openTasks</c> per
    /// group (0-100, default 10). Rules: <see cref="TaskBoardOverviewService"/>.
    /// </summary>
    [HttpGet("overview")]
    public async Task<ActionResult<TaskBoardOverview>> Overview([FromQuery] string? scope, [FromQuery] string? groupBy,
        [FromQuery] int? dueSoonDays, [FromQuery] int? openTasks, CancellationToken cancellationToken)
    {
        var request = new TaskBoardOverviewRequest { DueSoonDays = dueSoonDays, OpenTasksPerGroup = openTasks };
        if (!string.IsNullOrWhiteSpace(scope) && (request.Scope = TaskBoardOverviewScopes.Normalize(scope)) == null)
        {
            return Invalid($"Unknown scope '{scope}' ({string.Join(", ", TaskBoardOverviewScopes.All)}).");
        }
        if (!string.IsNullOrWhiteSpace(groupBy) && (request.GroupBy = TaskBoardOverviewGroupings.Normalize(groupBy)) == null)
        {
            return Invalid($"Unknown groupBy '{groupBy}' ({string.Join(", ", TaskBoardOverviewGroupings.All)}).");
        }
        var userId = CallerId();
        var caller = userId == null ? null
            : new TaskBoardOverviewCaller(userId, User.FindFirstValue(ClaimTypes.Name), User.FindFirstValue(ClaimTypes.Email));
        if (caller == null && (request.Scope ?? TaskBoardOverviewScopes.Organization) != TaskBoardOverviewScopes.Organization)
        {
            return Invalid("The mine and team overviews need a signed-in user.");
        }
        return Ok(await _overview.BuildAsync(request, caller, cancellationToken));
    }

    private async Task<TaskBoardTaskDto> DtoAsync(TaskBoardTask task, CancellationToken cancellationToken)
    {
        var ids = new List<Guid> { task.Id };
        var tickets = await _board.LinkedTicketsAsync(ids, cancellationToken);
        var relations = await _board.RelationsAsync(ids, cancellationToken);
        return TaskBoardTaskDto.From(task, tickets.GetValueOrDefault(task.Id), relations.GetValueOrDefault(task.Id));
    }

    /// <summary>
    /// 403 for a tenant caller changing a shared task (one without an organisation): shared tasks are created by
    /// platform administrators and changed only in the platform scope, like every other global row
    /// (<see cref="TenantWriteScope"/>); tenants read and comment on them. Null when the change may go ahead.
    /// </summary>
    private ObjectResult? SharedTaskReadOnly(TaskBoardTask task) =>
        _db.CurrentOrganizationId == null || !string.IsNullOrEmpty(task.OrganizationId)
            ? null
            : StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                "Shared tasks (without an organisation) are read-only for organisation users; only platform administrators change them.", null));

    /// <summary>Whether the caller may edit or delete <paramref name="comment"/> (<see cref="TaskCommentPermissions.CanEdit"/>).</summary>
    private async Task<bool> MayChangeCommentAsync(TaskBoardComment comment, CancellationToken cancellationToken)
    {
        var colleagues = await ColleaguesAmongAsync(new[] { comment }, cancellationToken);
        return TaskCommentPermissions.CanEdit(User, comment, _db.CurrentOrganizationId, colleagues.Contains);
    }

    /// <summary>
    /// The authors of <paramref name="comments"/> on shared tasks who are members of the caller's organisation: the
    /// only shared-task comments a tenant moderator moderates. Empty in the platform scope (not needed there).
    /// </summary>
    private async Task<HashSet<string>> ColleaguesAmongAsync(IEnumerable<TaskBoardComment> comments, CancellationToken cancellationToken)
    {
        var scope = _db.CurrentOrganizationId;
        var authors = comments.Where(c => string.IsNullOrEmpty(c.OrganizationId) && c.AuthorUserId != null)
            .Select(c => c.AuthorUserId!).Distinct().ToList();
        if (scope == null || authors.Count == 0) return new HashSet<string>(StringComparer.Ordinal);
        var members = await _db.AuthMembers.AsNoTracking()
            .Where(m => m.OrganizationId == scope && authors.Contains(m.UserId))
            .Select(m => m.UserId).ToListAsync(cancellationToken);
        return members.ToHashSet(StringComparer.Ordinal);
    }

    private BadRequestObjectResult Invalid(string message) => BadRequest(new ApiError(ErrorCode.InvalidInput, message, null));

    private NotFoundObjectResult TaskNotFound() => NotFound(new ApiError(ErrorCode.EntityNotFound, "Task was not found.", null));

    private NotFoundObjectResult CommentNotFound() => NotFound(new ApiError(ErrorCode.EntityNotFound, "Comment was not found.", null));

    private ObjectResult NotAuthor() => StatusCode(StatusCodes.Status403Forbidden,
        new ApiError(ErrorCode.AccessDenied, "Only the comment's author or a comment moderator may change it.", null));

    private string? CallerId() => User?.FindFirstValue(ClaimTypes.NameIdentifier);

    private string? CallerName() => User.DisplayNameOrId();
}
