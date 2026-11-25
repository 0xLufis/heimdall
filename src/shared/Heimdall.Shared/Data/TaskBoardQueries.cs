using System.Linq.Expressions;
using Heimdall.Shared.Entities;

namespace Heimdall.Shared.Data;

/// <summary>
/// Filter and order of a task board listing (REST <c>GET /api/v1/tasks</c>, Lua <c>tasks.list</c>). Status, priority and
/// severity are canonical values (<see cref="TaskBoardStatuses"/>, <see cref="TaskBoardPriorities"/>,
/// <see cref="TaskBoardSeverities"/>); callers normalize and reject unknown ones before.
/// </summary>
public sealed class TaskBoardFilter
{
    public string? Status { get; set; }
    /// <summary>Exact assignee (case-insensitive).</summary>
    public string? Assignee { get; set; }
    public string? Priority { get; set; }
    public string? Severity { get; set; }
    /// <summary>Text in the title, key or description (case-insensitive).</summary>
    public string? Text { get; set; }
    /// <summary>true: only tasks linked to a ticket; false: only tasks without a ticket.</summary>
    public bool? Linked { get; set; }
    /// <summary>Only tasks linked to this ticket.</summary>
    public Guid? TicketId { get; set; }
    /// <summary>Exact assignee user id (<see cref="TaskBoardTask.AssigneeUserId"/>).</summary>
    public string? AssigneeUserId { get; set; }
    /// <summary>true: only tasks with a blocker that is not Done; false: only tasks without one.</summary>
    public bool? Blocked { get; set; }
    /// <summary>With <see cref="MentionTargetId"/>: only tasks whose description or comments mention this target (canonical kind).</summary>
    public string? MentionKind { get; set; }
    public string? MentionTargetId { get; set; }
    /// <summary>A <see cref="TaskBoardSort"/> key; null = <see cref="TaskBoardSort.Manual"/>.</summary>
    public string? Sort { get; set; }
    /// <summary>Reverses the sort key's natural direction when set (null = the natural direction).</summary>
    public bool? Descending { get; set; }
    public int? Limit { get; set; }
}

/// <summary>
/// Sort keys of the task board, shared by the REST listing, the Lua API and (mirrored in <c>taskBoardView.ts</c>) the
/// board page. Every key has a natural direction (priority and severity: highest first; status: To do, In progress,
/// Done; due: soonest first; created: newest first; key / title: ascending) that <see cref="TaskBoardFilter.Descending"/>
/// overrides. Ties fall back to a fixed chain ending in creation time and id, so the order is stable; tasks without a
/// due date sort after the dated ones in both directions.
/// </summary>
public static class TaskBoardSort
{
    /// <summary>Column, then the drag-and-drop order within it (the board's default).</summary>
    public const string Manual = "manual";
    public const string Priority = "priority";
    public const string Severity = "severity";
    /// <summary>Workflow state: To do, In progress, Done.</summary>
    public const string Status = "status";
    public const string Due = "due";
    public const string Created = "created";
    public const string Key = "key";
    public const string Title = "title";

    public static readonly IReadOnlyList<string> All = new[] { Manual, Priority, Severity, Status, Due, Created, Key, Title };

    /// <summary>The canonical key for a client value (case-insensitive; "state" means status, "due_at" due), or null.</summary>
    public static string? Normalize(string? value)
    {
        var v = (value ?? string.Empty).Trim().ToLowerInvariant().Replace("_", string.Empty);
        return v switch
        {
            "state" => Status,
            "dueat" or "duedate" => Due,
            "createdat" => Created,
            "taskkey" => Key,
            "" => null,
            "order" or "sortorder" => Manual,
            _ => All.FirstOrDefault(k => k == v)
        };
    }

    /// <summary>Whether the key's natural direction is descending (priority, severity, created).</summary>
    public static bool NaturallyDescending(string key) => key is Priority or Severity or Created;

    private static readonly Expression<Func<TaskBoardTask, int>> PriorityRank = t =>
        t.Priority == TaskBoardPriorities.Critical ? 4 : t.Priority == TaskBoardPriorities.High ? 3
        : t.Priority == TaskBoardPriorities.Medium ? 2 : t.Priority == TaskBoardPriorities.Low ? 1 : 0;

    private static readonly Expression<Func<TaskBoardTask, int>> SeverityRank = t =>
        t.Severity == TaskBoardSeverities.Critical ? 4 : t.Severity == TaskBoardSeverities.Major ? 3
        : t.Severity == TaskBoardSeverities.Moderate ? 2 : t.Severity == TaskBoardSeverities.Minor ? 1 : 0;

    private static readonly Expression<Func<TaskBoardTask, int>> StatusRank = t =>
        t.Status == TaskBoardStatuses.ToDo ? 1 : t.Status == TaskBoardStatuses.InProgress ? 2 : t.Status == TaskBoardStatuses.Done ? 3 : 4;

    private static readonly Expression<Func<TaskBoardTask, bool>> NoDueDate = t => t.DueAt == null;

    /// <summary>Orders <paramref name="query"/> by <paramref name="key"/> (canonical, null = manual) with the stable tie-break chain.</summary>
    public static IOrderedQueryable<TaskBoardTask> Apply(IQueryable<TaskBoardTask> query, string? key, bool? descending = null)
    {
        key = Normalize(key) ?? Manual;
        bool desc = descending ?? NaturallyDescending(key);
        IOrderedQueryable<TaskBoardTask> ordered = key switch
        {
            Priority => Then(By(query, PriorityRank, desc).ThenByDescending(SeverityRank).ThenBy(NoDueDate), t => t.DueAt, false),
            Severity => Then(By(query, SeverityRank, desc).ThenByDescending(PriorityRank).ThenBy(NoDueDate), t => t.DueAt, false),
            Status => Then(By(query, StatusRank, desc).ThenByDescending(PriorityRank).ThenBy(NoDueDate), t => t.DueAt, false),
            Due => Then(query.OrderBy(NoDueDate), t => t.DueAt, desc).ThenByDescending(PriorityRank),
            Created => By(query, t => t.CreatedAt, desc),
            Key => By(query, t => t.TaskKey, desc),
            Title => By(query, t => t.Title, desc),
            _ => Then(By(query, StatusRank, desc), t => t.SortOrder, false)
        };
        return ordered.ThenBy(t => t.CreatedAt).ThenBy(t => t.Id);
    }

    private static IOrderedQueryable<TaskBoardTask> By<TKey>(IQueryable<TaskBoardTask> query, Expression<Func<TaskBoardTask, TKey>> key, bool desc)
        => desc ? query.OrderByDescending(key) : query.OrderBy(key);

    private static IOrderedQueryable<TaskBoardTask> Then<TKey>(IOrderedQueryable<TaskBoardTask> query, Expression<Func<TaskBoardTask, TKey>> key, bool desc)
        => desc ? query.ThenByDescending(key) : query.ThenBy(key);
}

/// <summary>Applies a <see cref="TaskBoardFilter"/> to task rows (EF or in memory).</summary>
public static class TaskBoardQueries
{
    /// <summary>Most tasks one listing returns.</summary>
    public const int MaxResults = 1000;

    /// <summary>
    /// Filters and orders <paramref name="tasks"/>. <paramref name="links"/> are the ticket links the linked / ticket
    /// filters look at (native links only are considered); <paramref name="dependencies"/> the dependency rows of the
    /// blocked filter (a blocker's status is read from <paramref name="tasks"/>); <paramref name="mentions"/> the mention
    /// rows of the mention filter. Without them those filters match nothing (blocked = false matches everything).
    /// </summary>
    public static IQueryable<TaskBoardTask> Apply(IQueryable<TaskBoardTask> tasks, TaskBoardFilter filter, IQueryable<TicketTaskLink>? links = null,
        IQueryable<TaskBoardTaskDependency>? dependencies = null, IQueryable<TaskBoardMention>? mentions = null)
    {
        var query = tasks;
        if (!string.IsNullOrWhiteSpace(filter.Status)) query = query.Where(t => t.Status == filter.Status);
        if (!string.IsNullOrWhiteSpace(filter.Priority)) query = query.Where(t => t.Priority == filter.Priority);
        if (!string.IsNullOrWhiteSpace(filter.Severity)) query = query.Where(t => t.Severity == filter.Severity);
        if (!string.IsNullOrWhiteSpace(filter.Assignee))
        {
            var assignee = filter.Assignee.Trim().ToLower();
            query = query.Where(t => t.Assignee != null && t.Assignee.ToLower() == assignee);
        }
        if (!string.IsNullOrWhiteSpace(filter.AssigneeUserId))
        {
            var userId = filter.AssigneeUserId.Trim();
            query = query.Where(t => t.AssigneeUserId == userId);
        }
        if (filter.Blocked is { } blocked)
        {
            var rows = dependencies ?? Enumerable.Empty<TaskBoardTaskDependency>().AsQueryable();
            var openBlockerStatus = TaskBoardStatuses.Done;
            var blockedIds = rows.Where(d => tasks.Any(b => b.Id == d.BlockingTaskId && b.Status != openBlockerStatus)).Select(d => d.BlockedTaskId);
            query = blocked ? query.Where(t => blockedIds.Contains(t.Id)) : query.Where(t => !blockedIds.Contains(t.Id));
        }
        if (!string.IsNullOrWhiteSpace(filter.MentionKind) && !string.IsNullOrWhiteSpace(filter.MentionTargetId))
        {
            var kind = filter.MentionKind;
            var target = filter.MentionTargetId.Trim();
            var mentioning = (mentions ?? Enumerable.Empty<TaskBoardMention>().AsQueryable())
                .Where(m => m.Kind == kind && m.TargetId == target).Select(m => m.TaskId);
            query = query.Where(t => mentioning.Contains(t.Id));
        }
        if (!string.IsNullOrWhiteSpace(filter.Text))
        {
            var text = filter.Text.Trim().ToLower();
            query = query.Where(t => t.Title.ToLower().Contains(text) || (t.TaskKey != null && t.TaskKey.ToLower().Contains(text))
                                     || (t.Description != null && t.Description.ToLower().Contains(text)));
        }
        if (filter.Linked != null || filter.TicketId != null)
        {
            var native = (links ?? Enumerable.Empty<TicketTaskLink>().AsQueryable())
                .Where(l => l.Provider == TaskTrackerProviders.Heimdall && l.ExternalId != null);
            if (filter.TicketId is { } ticketId)
            {
                var ids = native.Where(l => l.MaintenanceTicketId == ticketId).Select(l => l.ExternalId);
                query = query.Where(t => ids.Contains(t.Id.ToString()));
            }
            if (filter.Linked is { } linked)
            {
                var ids = native.Select(l => l.ExternalId);
                query = linked ? query.Where(t => ids.Contains(t.Id.ToString())) : query.Where(t => !ids.Contains(t.Id.ToString()));
            }
        }
        var limit = Math.Clamp(filter.Limit ?? MaxResults, 1, MaxResults);
        return TaskBoardSort.Apply(query, filter.Sort, filter.Descending).Take(limit);
    }
}

/// <summary>A board task to create (REST, Lua <c>tasks.create</c>).</summary>
public sealed class TaskBoardDraft
{
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    /// <summary>Null: the linked ticket's priority, else <see cref="TaskBoardPriorities.Default"/>.</summary>
    public string? Priority { get; set; }
    /// <summary>Null: <see cref="TaskBoardSeverities.Default"/> (Critical when the linked ticket is a line stop).</summary>
    public string? Severity { get; set; }
    public string? Assignee { get; set; }
    /// <summary>The user <see cref="Assignee"/> was resolved to (set by the host, which checks the user is visible).</summary>
    public string? AssigneeUserId { get; set; }
    public DateTimeOffset? DueAt { get; set; }
    /// <summary>Null: To do.</summary>
    public string? Status { get; set; }
    /// <summary>Ticket id (GUID) or number (TKT-000042) to link the new task to (Lua).</summary>
    public string? TicketId { get; set; }
    public bool BlocksClosure { get; set; } = true;
}

/// <summary>Changes to a board task; null leaves a field unchanged.</summary>
public sealed class TaskBoardChanges
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Priority { get; set; }
    public string? Severity { get; set; }
    /// <summary>Empty / whitespace removes the assignee.</summary>
    public string? Assignee { get; set; }
    /// <summary>
    /// The user <see cref="Assignee"/> was resolved to (set by the host after checking the user is visible); applied
    /// together with <see cref="Assignee"/>, so a free-text assignee clears a previous user.
    /// </summary>
    public string? AssigneeUserId { get; set; }
    public DateTimeOffset? DueAt { get; set; }
    public bool ClearDueAt { get; set; }
    public string? Status { get; set; }
}

/// <summary>Validation and field rules of board tasks, shared by the REST API and every Lua data provider.</summary>
public static class TaskBoardRules
{
    public const int MaxTitleLength = 255;
    /// <summary>Longest task comment body.</summary>
    public const int MaxCommentLength = 10_000;

    public static string UnknownStatus(string? value) => $"Unknown status '{value}' (ToDo, InProgress, Done).";
    public static string UnknownPriority(string? value) => $"Unknown priority '{value}' ({string.Join(", ", TaskBoardPriorities.All)}).";
    public static string UnknownSeverity(string? value) => $"Unknown severity '{value}' ({string.Join(", ", TaskBoardSeverities.All)}).";

    /// <summary>
    /// A new task from a draft (no organization, key or sort order yet), or an error message. A task for a ticket
    /// inherits the ticket's priority (<paramref name="ticketPriority"/>, when it is on the scale) and is Critical
    /// severity when the ticket is a line stop, unless the draft names them.
    /// </summary>
    public static TaskBoardTask? NewTask(TaskBoardDraft draft, DateTimeOffset now, string? createdBy, out string? error,
        string? ticketPriority = null, bool ticketIsLineStop = false)
    {
        error = null;
        var title = draft.Title?.Trim() ?? string.Empty;
        if (title.Length == 0 || title.Length > MaxTitleLength)
        {
            error = $"title is required (at most {MaxTitleLength} characters).";
            return null;
        }
        var status = draft.Status == null ? TaskBoardStatuses.ToDo : TaskBoardStatuses.Normalize(draft.Status);
        if (status == null) { error = UnknownStatus(draft.Status); return null; }
        var priority = draft.Priority == null
            ? TaskBoardPriorities.NormalizeOrDefault(ticketPriority)
            : TaskBoardPriorities.Normalize(draft.Priority);
        if (priority == null) { error = UnknownPriority(draft.Priority); return null; }
        var severity = draft.Severity == null
            ? (ticketIsLineStop ? TaskBoardSeverities.Critical : TaskBoardSeverities.Default)
            : TaskBoardSeverities.Normalize(draft.Severity);
        if (severity == null) { error = UnknownSeverity(draft.Severity); return null; }
        return new TaskBoardTask
        {
            Title = title,
            Description = draft.Description,
            Status = status,
            Priority = priority,
            Severity = severity,
            Assignee = Assignee(draft.Assignee),
            AssigneeUserId = Assignee(draft.Assignee) == null ? null : UserId(draft.AssigneeUserId),
            DueAt = draft.DueAt,
            CreatedBy = createdBy,
            CreatedAt = now,
            UpdatedAt = now,
            CompletedAt = status == TaskBoardStatuses.Done ? now : null
        };
    }

    /// <summary>
    /// Validates <paramref name="changes"/> and applies them to <paramref name="task"/> (nothing is changed when a value
    /// is invalid). A status change stamps or clears <see cref="TaskBoardTask.CompletedAt"/>. Returns an error message or null.
    /// </summary>
    public static string? Apply(TaskBoardTask task, TaskBoardChanges changes, DateTimeOffset now)
    {
        string? title = null;
        if (changes.Title != null)
        {
            title = changes.Title.Trim();
            if (title.Length == 0 || title.Length > MaxTitleLength) return $"title must not be empty (at most {MaxTitleLength} characters).";
        }
        string? status = null, priority = null, severity = null;
        if (changes.Status != null && (status = TaskBoardStatuses.Normalize(changes.Status)) == null) return UnknownStatus(changes.Status);
        if (changes.Priority != null && (priority = TaskBoardPriorities.Normalize(changes.Priority)) == null) return UnknownPriority(changes.Priority);
        if (changes.Severity != null && (severity = TaskBoardSeverities.Normalize(changes.Severity)) == null) return UnknownSeverity(changes.Severity);

        if (title != null) task.Title = title;
        if (changes.Description != null) task.Description = changes.Description;
        if (priority != null) task.Priority = priority;
        if (severity != null) task.Severity = severity;
        if (changes.Assignee != null)
        {
            task.Assignee = Assignee(changes.Assignee);
            task.AssigneeUserId = task.Assignee == null ? null : UserId(changes.AssigneeUserId);
        }
        if (changes.ClearDueAt) task.DueAt = null;
        else if (changes.DueAt != null) task.DueAt = changes.DueAt;
        if (status != null && status != task.Status)
        {
            task.Status = status;
            task.CompletedAt = status == TaskBoardStatuses.Done ? now : null;
        }
        task.UpdatedAt = now;
        return null;
    }

    /// <summary>A copy of a task (dry runs hand out changed copies without touching the stored row).</summary>
    public static TaskBoardTask Copy(TaskBoardTask t) => new()
    {
        Id = t.Id,
        OrganizationId = t.OrganizationId,
        TaskKey = t.TaskKey,
        Title = t.Title,
        Description = t.Description,
        Status = t.Status,
        Priority = t.Priority,
        Severity = t.Severity,
        Assignee = t.Assignee,
        AssigneeUserId = t.AssigneeUserId,
        DueAt = t.DueAt,
        SortOrder = t.SortOrder,
        CreatedBy = t.CreatedBy,
        CreatedAt = t.CreatedAt,
        UpdatedAt = t.UpdatedAt,
        CompletedAt = t.CompletedAt
    };

    private static string? Assignee(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length > 255 ? trimmed[..255] : trimmed;
    }

    private static string? UserId(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        return trimmed.Length > MaxUserIdLength ? null : trimmed;
    }

    /// <summary>Longest user id stored (<see cref="TaskBoardTask.AssigneeUserId"/>).</summary>
    public const int MaxUserIdLength = 128;
}

/// <summary>
/// What a board view shows around a task: its blockers and the tasks it blocks, the resolved mentions of its
/// description and the number of comments. Loaded for a whole listing at once (no query per task).
/// </summary>
public sealed record TaskBoardRelations(
    IReadOnlyList<TaskBoardTaskRef> BlockedBy,
    IReadOnlyList<TaskBoardTaskRef> Blocks,
    IReadOnlyList<TaskMentionRef> Mentions,
    int CommentCount)
{
    public static TaskBoardRelations Empty { get; } = new(Array.Empty<TaskBoardTaskRef>(), Array.Empty<TaskBoardTaskRef>(), Array.Empty<TaskMentionRef>(), 0);

    /// <summary>A blocker is not Done (<see cref="TaskBoardDependencyRules.IsBlocked"/>).</summary>
    public bool IsBlocked => TaskBoardDependencyRules.IsBlocked(BlockedBy);
}
