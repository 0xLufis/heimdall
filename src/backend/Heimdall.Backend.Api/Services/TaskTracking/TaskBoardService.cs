using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Backend.Api.Services.TaskTracking.Mentions;
using Heimdall.Contracts.Errors;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services.TaskTracking;

/// <summary>
/// The built-in task board's operations, shared by <c>TaskBoardController</c> and the Lua <c>tasks</c> API
/// (<see cref="LuaTaskBoardBridge"/>): filtered / sorted listing, create, edit and move, dependencies (blockers),
/// comments and the relations a view shows. Every change of a task goes through <see cref="ChangeAsync"/>, which
/// refuses a move to Done while a blocker is open, resolves the assignee to a user, rewrites the description's
/// mentions, saves and then hands the task to <see cref="TicketTaskLinkService.OnNativeTaskChangedAsync"/> (linked
/// tickets take the new status; a Resolved ticket whose last blocking task became Done closes). Reads and writes use
/// the request's tenant-scoped context. Refusals are <see cref="TaskLinkException"/>s and <see cref="TaskBlockedException"/>.
/// Every saved change is announced on the maintenance hub (<c>TaskBoardChanged</c>, ids only) to the task's organization,
/// so other open boards refetch.
/// </summary>
public sealed class TaskBoardService
{
    private readonly AppDbContext _db;
    private readonly TicketTaskLinkService _links;
    private readonly TimeProvider _clock;
    private readonly TaskMentionService _mentions;
    private readonly TaskBoardPeople _people;
    private readonly IHubContext<MaintenanceHub, IMaintenanceClient>? _hub;
    private readonly ILogger<TaskBoardService>? _logger;

    public TaskBoardService(AppDbContext db, TicketTaskLinkService links, TimeProvider? clock = null, TaskMentionService? mentions = null,
        IHubContext<MaintenanceHub, IMaintenanceClient>? hub = null, ILogger<TaskBoardService>? logger = null)
    {
        _db = db;
        _links = links;
        _clock = clock ?? TimeProvider.System;
        _mentions = mentions ?? new TaskMentionService(db);
        _people = new TaskBoardPeople(db);
        _hub = hub;
        _logger = logger;
    }

    /// <summary>The mention registry of this request.</summary>
    public TaskMentionService Mentions => _mentions;

    /// <summary>The people lookup of this request.</summary>
    public TaskBoardPeople People => _people;

    /// <summary>Visible tasks matching <paramref name="filter"/>, in its order.</summary>
    public async Task<List<TaskBoardTask>> ListAsync(TaskBoardFilter filter, CancellationToken cancellationToken = default)
        => await TaskBoardQueries.Apply(_db.TaskBoardTasks.AsNoTracking(), filter, _db.TicketTaskLinks.AsNoTracking(),
            _db.TaskBoardTaskDependencies.AsNoTracking(), _db.TaskBoardMentions.AsNoTracking()).ToListAsync(cancellationToken);

    /// <summary>A visible task by id (GUID) or key (TASK-000012, case-insensitive).</summary>
    public async Task<TaskBoardTask?> FindAsync(string? idOrKey, bool tracked = true, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(idOrKey)) return null;
        var query = tracked ? _db.TaskBoardTasks : _db.TaskBoardTasks.AsNoTracking();
        if (Guid.TryParse(idOrKey, out var id)) return await query.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        var key = idOrKey.Trim().ToUpperInvariant();
        return await query.FirstOrDefaultAsync(t => t.TaskKey == key, cancellationToken);
    }

    /// <summary>The visible tickets each task is linked to.</summary>
    public async Task<Dictionary<Guid, IReadOnlyList<LuaTaskTicketRef>>> LinkedTicketsAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken cancellationToken = default)
    {
        if (taskIds.Count == 0) return new Dictionary<Guid, IReadOnlyList<LuaTaskTicketRef>>();
        var ids = taskIds.Select(i => i.ToString()).ToList();
        var rows = await (from l in _db.TicketTaskLinks.AsNoTracking()
                          join t in _db.MaintenanceTickets.AsNoTracking() on l.MaintenanceTicketId equals t.Id
                          where l.Provider == TaskTrackerProviders.Heimdall && l.ExternalId != null && ids.Contains(l.ExternalId)
                          orderby l.CreatedAt
                          select new { l.ExternalId, t.Id, t.TicketNumber, t.Title, t.Status, l.BlocksClosure })
                         .ToListAsync(cancellationToken);
        return rows.GroupBy(r => Guid.Parse(r.ExternalId!))
            .ToDictionary(g => g.Key, g => (IReadOnlyList<LuaTaskTicketRef>)g
                .Select(r => new LuaTaskTicketRef(r.Id, r.TicketNumber, r.Title, r.Status, r.BlocksClosure)).ToList());
    }

    /// <summary>
    /// Blockers, blocked tasks, description mentions and comment counts of <paramref name="taskIds"/>: four queries for
    /// any number of tasks. Only visible tasks appear as blockers / blocked tasks.
    /// </summary>
    public async Task<Dictionary<Guid, TaskBoardRelations>> RelationsAsync(IReadOnlyCollection<Guid> taskIds, CancellationToken cancellationToken = default)
    {
        var result = new Dictionary<Guid, TaskBoardRelations>();
        if (taskIds.Count == 0) return result;
        var ids = taskIds.Distinct().ToList();
        var dependencies = await _db.TaskBoardTaskDependencies.AsNoTracking()
            .Where(d => ids.Contains(d.BlockedTaskId) || ids.Contains(d.BlockingTaskId))
            .Select(d => new { d.BlockedTaskId, d.BlockingTaskId })
            .ToListAsync(cancellationToken);
        var otherIds = dependencies.SelectMany(d => new[] { d.BlockedTaskId, d.BlockingTaskId }).Distinct().ToList();
        var refs = otherIds.Count == 0 ? new Dictionary<Guid, TaskBoardTaskRef>()
            : (await _db.TaskBoardTasks.AsNoTracking().Where(t => otherIds.Contains(t.Id))
                .Select(t => new { t.Id, t.TaskKey, t.Title, t.Status, t.Assignee }).ToListAsync(cancellationToken))
              .ToDictionary(t => t.Id, t => new TaskBoardTaskRef(t.Id, t.TaskKey, t.Title, t.Status, t.Assignee));
        var mentions = await _mentions.StoredAsync(ids, comments: false, cancellationToken);
        var comments = await _db.TaskBoardComments.AsNoTracking().Where(c => ids.Contains(c.TaskId))
            .GroupBy(c => c.TaskId).Select(g => new { TaskId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.TaskId, g => g.Count, cancellationToken);

        foreach (var id in ids)
        {
            var blockedBy = dependencies.Where(d => d.BlockedTaskId == id && refs.ContainsKey(d.BlockingTaskId))
                .Select(d => refs[d.BlockingTaskId]).OrderBy(r => r.Key, StringComparer.Ordinal).ThenBy(r => r.Id).ToList();
            var blocks = dependencies.Where(d => d.BlockingTaskId == id && refs.ContainsKey(d.BlockedTaskId))
                .Select(d => refs[d.BlockedTaskId]).OrderBy(r => r.Key, StringComparer.Ordinal).ThenBy(r => r.Id).ToList();
            result[id] = new TaskBoardRelations(blockedBy, blocks,
                mentions.TryGetValue(id, out var stored) ? stored.Select(TaskMentionService.ToRef).ToList() : Array.Empty<TaskMentionRef>(),
                comments.GetValueOrDefault(id));
        }
        return result;
    }

    /// <summary>
    /// Creates a task for <paramref name="organizationId"/> at the end of its column (or at <paramref name="sortOrder"/>).
    /// <paramref name="ticket"/>: the ticket it is created for, whose priority (and line stop) are the defaults. The
    /// assignee is resolved to a member of the organization when it names one; description mentions are recorded.
    /// </summary>
    public async Task<TaskBoardTask> CreateAsync(TaskBoardDraft draft, string? organizationId, string? actor,
        double? sortOrder = null, MaintenanceTicket? ticket = null, CancellationToken cancellationToken = default)
    {
        var (assignee, assigneeUserId) = await ResolveAssigneeAsync(draft.Assignee, draft.AssigneeUserId, organizationId, cancellationToken);
        draft.Assignee = assignee;
        draft.AssigneeUserId = assigneeUserId;
        var task = TaskBoardRules.NewTask(draft, _clock.GetUtcNow(), Truncate(actor), out var error, ticket?.Priority, ticket?.IsLineStop ?? false)
                   ?? throw TaskLinkException.BadRequest(error!);
        task.OrganizationId = organizationId;
        task.SortOrder = sortOrder ?? await EndOfColumnAsync(task.Status, null, cancellationToken);
        _db.TaskBoardTasks.Add(task);
        await _mentions.RewriteAsync(task, null, task.Description, cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        await AnnounceAsync(task, TaskBoardChangeKinds.Created);
        return task;
    }

    /// <summary>
    /// Validates and applies <paramref name="changes"/> to a tracked task and saves it; a task that changes column goes
    /// to the end of the new column unless <paramref name="sortOrder"/> places it. A move to Done is refused while a
    /// blocker is open (<see cref="TaskBlockedException"/>). Linked tickets see the change at once (and a Resolved ticket
    /// closes when its last blocking task became Done).
    /// </summary>
    public async Task<TaskBoardTask> ChangeAsync(TaskBoardTask task, TaskBoardChanges changes, string? actor,
        double? sortOrder = null, CancellationToken cancellationToken = default)
    {
        if (TaskBoardDependencyRules.MovesToDone(task, changes))
        {
            var open = await OpenBlockersAsync(task.Id, cancellationToken);
            if (open.Count > 0) throw new TaskBlockedException(task.Id, task.TaskKey, open);
        }
        if (changes.Assignee != null || changes.AssigneeUserId != null)
        {
            var (assignee, userId) = await ResolveAssigneeAsync(changes.Assignee, changes.AssigneeUserId, task.OrganizationId, cancellationToken);
            changes.Assignee = assignee ?? string.Empty;
            changes.AssigneeUserId = userId;
        }
        var before = task.Status;
        var error = TaskBoardRules.Apply(task, changes, _clock.GetUtcNow());
        if (error != null) throw TaskLinkException.BadRequest(error);
        if (changes.Description != null) await _mentions.RewriteAsync(task, null, task.Description, cancellationToken);
        if (sortOrder != null) task.SortOrder = sortOrder.Value;
        else if (task.Status != before) task.SortOrder = await EndOfColumnAsync(task.Status, task.Id, cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        await _links.OnNativeTaskChangedAsync(task, actor, cancellationToken);
        // A status change can block or unblock the tasks waiting for this one: they are named too, so open boards
        // re-read them and their Blocked badge follows at once (they are of the task's organization).
        var related = task.Status != before ? await BlockedByThisAsync(task.Id, cancellationToken) : null;
        await AnnounceAsync(task, TaskBoardChangeKinds.Updated, related);
        return task;
    }

    /// <summary>
    /// Deletes a task with its dependencies (both directions), comments and mention rows. The caller checks ticket links
    /// first (a linked task is not deleted silently).
    /// </summary>
    public async Task DeleteAsync(TaskBoardTask task, CancellationToken cancellationToken = default)
    {
        // The database cascades these; removing them explicitly keeps providers without foreign keys (tests) consistent.
        var dependencies = await _db.TaskBoardTaskDependencies.IgnoreQueryFilters()
            .Where(d => d.BlockedTaskId == task.Id || d.BlockingTaskId == task.Id).ToListAsync(cancellationToken);
        _db.TaskBoardTaskDependencies.RemoveRange(dependencies);
        _db.TaskBoardMentions.RemoveRange(await _db.TaskBoardMentions.IgnoreQueryFilters().Where(m => m.TaskId == task.Id).ToListAsync(cancellationToken));
        _db.TaskBoardComments.RemoveRange(await _db.TaskBoardComments.IgnoreQueryFilters().Where(c => c.TaskId == task.Id).ToListAsync(cancellationToken));
        var related = dependencies.Select(d => d.BlockedTaskId == task.Id ? d.BlockingTaskId : d.BlockedTaskId).Distinct().ToList();
        _db.TaskBoardTasks.Remove(task);
        await _db.SaveChangesAsync(cancellationToken);
        await AnnounceAsync(task, TaskBoardChangeKinds.Deleted, related);
    }

    // ------------------------------------------------------------------ dependencies

    /// <summary>The blockers of a task that are not Done (visible ones; a blocker is always of the task's organization).</summary>
    public async Task<IReadOnlyList<TaskBoardTaskRef>> OpenBlockersAsync(Guid taskId, CancellationToken cancellationToken = default)
        => (await BlockersAsync(taskId, cancellationToken)).Where(b => b.IsOpen).ToList();

    /// <summary>The blockers of a task (Done ones included), by key.</summary>
    public async Task<IReadOnlyList<TaskBoardTaskRef>> BlockersAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        var rows = await (from d in _db.TaskBoardTaskDependencies.AsNoTracking()
                          join t in _db.TaskBoardTasks.AsNoTracking() on d.BlockingTaskId equals t.Id
                          where d.BlockedTaskId == taskId
                          select new { t.Id, t.TaskKey, t.Title, t.Status, t.Assignee })
                         .ToListAsync(cancellationToken);
        return rows.Select(r => new TaskBoardTaskRef(r.Id, r.TaskKey, r.Title, r.Status, r.Assignee))
            .OrderBy(r => r.Key, StringComparer.Ordinal).ThenBy(r => r.Id).ToList();
    }

    /// <summary>
    /// Records "<paramref name="blocked"/> is blocked by <paramref name="blockerIdOrKey"/>" after the shared rules
    /// (<see cref="TaskBoardDependencyRules"/>): 404 unknown / invisible blocker, 400 self or more than
    /// <see cref="TaskBoardDependencyRules.MaxBlockersPerTask"/>, 400 <c>CrossOrganizationReference</c> other organization,
    /// 409 <c>DuplicateEntity</c> existing pair, 409 <c>TaskDependencyCycle</c> cycle.
    /// </summary>
    public async Task<TaskBoardTask> AddBlockerAsync(TaskBoardTask blocked, string? blockerIdOrKey, string? actor, CancellationToken cancellationToken = default)
    {
        var blocking = await FindAsync(blockerIdOrKey, tracked: false, cancellationToken)
                       ?? throw TaskLinkException.NotFound($"Blocker task '{blockerIdOrKey}' was not found.");
        var existing = await _db.TaskBoardTaskDependencies.AsNoTracking().Where(d => d.BlockedTaskId == blocked.Id)
            .Select(d => d.BlockingTaskId).ToListAsync(cancellationToken);
        var refusal = await TaskBoardDependencyRules.CheckAsync(blocked, blocking, existing, BlockersOfAsync);
        if (refusal == TaskDependencyRefusal.None && existing.Count >= TaskBoardDependencyRules.MaxBlockersPerTask)
        {
            throw TaskLinkException.BadRequest($"{blocked.TaskKey} has {existing.Count} blockers already (at most {TaskBoardDependencyRules.MaxBlockersPerTask}).");
        }
        if (refusal != TaskDependencyRefusal.None) throw Refused(refusal, blocked, blocking);

        var row = new TaskBoardTaskDependency
        {
            OrganizationId = blocked.OrganizationId,
            BlockedTaskId = blocked.Id,
            BlockingTaskId = blocking.Id,
            CreatedBy = Truncate(actor),
            CreatedAt = _clock.GetUtcNow()
        };
        _db.TaskBoardTaskDependencies.Add(row);
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            _db.Entry(row).State = EntityState.Detached;
            // A concurrent request added the same pair (unique index): answered like any duplicate.
            if (await PairExistsAsync(blocked.Id, blocking.Id, cancellationToken)) throw Refused(TaskDependencyRefusal.Duplicate, blocked, blocking);
            throw;
        }
        await AnnounceAsync(blocked, TaskBoardChangeKinds.Blockers, new[] { blocking.Id });
        return blocked;
    }

    /// <summary>Removes "<paramref name="blocked"/> is blocked by <paramref name="blockerIdOrKey"/>"; 404 when the pair does not exist.</summary>
    public async Task RemoveBlockerAsync(TaskBoardTask blocked, string? blockerIdOrKey, CancellationToken cancellationToken = default)
    {
        Guid? blockerId = Guid.TryParse(blockerIdOrKey, out var parsed) ? parsed : (await FindAsync(blockerIdOrKey, tracked: false, cancellationToken))?.Id;
        var row = blockerId == null ? null
            : await _db.TaskBoardTaskDependencies.FirstOrDefaultAsync(d => d.BlockedTaskId == blocked.Id && d.BlockingTaskId == blockerId, cancellationToken);
        if (row == null) throw TaskLinkException.NotFound($"{blockerIdOrKey} does not block {blocked.TaskKey}.");
        _db.TaskBoardTaskDependencies.Remove(row);
        await _db.SaveChangesAsync(cancellationToken);
        await AnnounceAsync(blocked, TaskBoardChangeKinds.Blockers, new[] { row.BlockingTaskId });
    }

    /// <summary>The tasks waiting for <paramref name="taskId"/> (visible ones).</summary>
    private async Task<IReadOnlyList<Guid>> BlockedByThisAsync(Guid taskId, CancellationToken cancellationToken) =>
        await _db.TaskBoardTaskDependencies.AsNoTracking().Where(d => d.BlockingTaskId == taskId)
            .Select(d => d.BlockedTaskId).Distinct().ToListAsync(cancellationToken);

    /// <summary>One step of the cycle walk: the blockers of <paramref name="taskIds"/>.</summary>
    private async Task<IReadOnlyCollection<Guid>> BlockersOfAsync(IReadOnlyCollection<Guid> taskIds)
    {
        var ids = taskIds.ToList();
        return await _db.TaskBoardTaskDependencies.AsNoTracking().Where(d => ids.Contains(d.BlockedTaskId))
            .Select(d => d.BlockingTaskId).Distinct().ToListAsync();
    }

    private Task<bool> PairExistsAsync(Guid blocked, Guid blocking, CancellationToken cancellationToken) =>
        _db.TaskBoardTaskDependencies.AsNoTracking().IgnoreQueryFilters()
            .AnyAsync(d => d.BlockedTaskId == blocked && d.BlockingTaskId == blocking, cancellationToken);

    private static TaskLinkException Refused(TaskDependencyRefusal refusal, TaskBoardTask blocked, TaskBoardTask blocking)
    {
        var message = TaskBoardDependencyRules.Describe(refusal, blocked.TaskKey ?? blocked.Id.ToString(), blocking.TaskKey ?? blocking.Id.ToString());
        return refusal switch
        {
            TaskDependencyRefusal.Duplicate => new TaskLinkException(StatusCodes.Status409Conflict, ErrorCode.DuplicateEntity, message),
            TaskDependencyRefusal.Cycle => new TaskLinkException(StatusCodes.Status409Conflict, ErrorCode.TaskDependencyCycle, message),
            TaskDependencyRefusal.OtherOrganization => new TaskLinkException(StatusCodes.Status400BadRequest, ErrorCode.CrossOrganizationReference, message),
            _ => TaskLinkException.BadRequest(message)
        };
    }

    // ------------------------------------------------------------------ comments

    /// <summary>The comments of a task, oldest first, with their resolved mentions.</summary>
    public async Task<IReadOnlyList<LuaTaskComment>> CommentsAsync(Guid taskId, CancellationToken cancellationToken = default)
    {
        var comments = await _db.TaskBoardComments.AsNoTracking().Where(c => c.TaskId == taskId)
            .OrderBy(c => c.CreatedAt).ThenBy(c => c.Id).ToListAsync(cancellationToken);
        var mentions = (await _mentions.StoredAsync(new[] { taskId }, comments: true, cancellationToken)).GetValueOrDefault(taskId) ?? new List<TaskBoardMention>();
        return comments.Select(c => new LuaTaskComment(c, mentions.Where(m => m.CommentId == c.Id).Select(TaskMentionService.ToRef).ToList())).ToList();
    }

    /// <summary>A visible comment of a task, tracked, or null.</summary>
    public Task<TaskBoardComment?> FindCommentAsync(Guid taskId, Guid commentId, CancellationToken cancellationToken = default) =>
        _db.TaskBoardComments.FirstOrDefaultAsync(c => c.TaskId == taskId && c.Id == commentId, cancellationToken);

    /// <summary>Adds a comment by <paramref name="authorUserId"/> / <paramref name="authorName"/>; its mentions are recorded.</summary>
    public async Task<LuaTaskComment> AddCommentAsync(TaskBoardTask task, string? body, string? authorUserId, string? authorName,
        CancellationToken cancellationToken = default)
    {
        var text = ValidBody(body);
        var comment = new TaskBoardComment
        {
            OrganizationId = task.OrganizationId,
            TaskId = task.Id,
            AuthorUserId = string.IsNullOrWhiteSpace(authorUserId) || authorUserId.Length > TaskBoardRules.MaxUserIdLength ? null : authorUserId,
            AuthorName = Truncate(authorName),
            Body = text,
            CreatedAt = _clock.GetUtcNow()
        };
        _db.TaskBoardComments.Add(comment);
        var resolution = await _mentions.RewriteAsync(task, comment.Id, text, cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        await AnnounceAsync(task, TaskBoardChangeKinds.Comments);
        return new LuaTaskComment(comment, resolution.Resolved.Select(m => m with { CommentId = comment.Id }).ToList());
    }

    /// <summary>Replaces a comment's body (stamps <see cref="TaskBoardComment.EditedAt"/>) and its mentions.</summary>
    public async Task<LuaTaskComment> EditCommentAsync(TaskBoardTask task, TaskBoardComment comment, string? body, CancellationToken cancellationToken = default)
    {
        comment.Body = ValidBody(body);
        comment.EditedAt = _clock.GetUtcNow();
        var resolution = await _mentions.RewriteAsync(task, comment.Id, comment.Body, cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        await AnnounceAsync(task, TaskBoardChangeKinds.Comments);
        return new LuaTaskComment(comment, resolution.Resolved.Select(m => m with { CommentId = comment.Id }).ToList());
    }

    /// <summary>Deletes a comment and its mention rows.</summary>
    public async Task DeleteCommentAsync(TaskBoardComment comment, CancellationToken cancellationToken = default)
    {
        _db.TaskBoardMentions.RemoveRange(await _db.TaskBoardMentions.Where(m => m.CommentId == comment.Id).ToListAsync(cancellationToken));
        _db.TaskBoardComments.Remove(comment);
        await _db.SaveChangesAsync(cancellationToken);
        await AnnounceAsync(comment.TaskId, null, comment.OrganizationId, TaskBoardChangeKinds.Comments, null);
    }

    // ------------------------------------------------------------------ real-time

    private Task AnnounceAsync(TaskBoardTask task, string change, IReadOnlyList<Guid>? related = null) =>
        AnnounceAsync(task.Id, task.TaskKey, task.OrganizationId, change, related);

    /// <summary>
    /// Tells the task's organization (and platform administrators) that a task changed. Best effort: the change is
    /// saved already, a failed broadcast is logged and the boards catch up on their next fetch.
    /// </summary>
    private async Task AnnounceAsync(Guid taskId, string? taskKey, string? organizationId, string change, IReadOnlyList<Guid>? related)
    {
        if (_hub == null) return;
        try
        {
            await MaintenanceHubGroups.ForOrganization(_hub.Clients, organizationId)
                .TaskBoardChanged(new TaskBoardChangeDto(taskId, taskKey, change, related ?? Array.Empty<Guid>()));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger?.LogDebug(ex, "Task {TaskId} change notification failed", taskId);
        }
    }

    private static string ValidBody(string? body)
    {
        var text = body?.Trim() ?? string.Empty;
        if (text.Length == 0 || text.Length > TaskBoardRules.MaxCommentLength)
        {
            throw TaskLinkException.BadRequest($"body is required (at most {TaskBoardRules.MaxCommentLength} characters).");
        }
        return text;
    }

    // ------------------------------------------------------------------ assignee

    /// <summary>
    /// The assignee to store: with <paramref name="userId"/>, that user (a member of the task's organization, else 400;
    /// empty: unassign); else <paramref name="assignee"/> resolved as a user id or e-mail of such a member (name and id),
    /// or kept as free text.
    /// </summary>
    private async Task<(string? Assignee, string? UserId)> ResolveAssigneeAsync(string? assignee, string? userId, string? organizationId,
        CancellationToken cancellationToken)
    {
        var scope = _people.PeopleScope(organizationId);
        if (userId != null)
        {
            if (string.IsNullOrWhiteSpace(userId)) return (null, null);
            var person = await _people.FindAsync(userId, scope, cancellationToken);
            if (person == null || !string.Equals(person.UserId, userId.Trim(), StringComparison.Ordinal))
            {
                throw TaskLinkException.BadRequest($"assigneeUserId '{userId}' is not a member of the task's organization.");
            }
            return (DisplayName(person), person.UserId);
        }
        if (string.IsNullOrWhiteSpace(assignee)) return (assignee, null);
        var match = await _people.FindAsync(assignee, scope, cancellationToken);
        return match == null ? (assignee, null) : (DisplayName(match), match.UserId);
    }

    private static string DisplayName(TaskBoardPerson person) => string.IsNullOrWhiteSpace(person.Name) ? person.Email : person.Name.Trim();

    private async Task<double> EndOfColumnAsync(string status, Guid? except, CancellationToken cancellationToken)
        => (await _db.TaskBoardTasks.Where(t => t.Status == status && t.Id != except).Select(t => (double?)t.SortOrder).MaxAsync(cancellationToken) ?? 0) + 1;

    private static string? Truncate(string? value) => value == null ? null : Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(value, 255);
}
