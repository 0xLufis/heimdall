using Heimdall.Shared.Entities;

namespace Heimdall.Shared.Data;

/// <summary>Whose tasks an overview covers (REST <c>scope=</c>, Lua <c>scope</c>).</summary>
public static class TaskBoardOverviewScopes
{
    /// <summary>Tasks assigned to the caller.</summary>
    public const string Mine = "mine";
    /// <summary>Tasks assigned to the caller or to anyone sharing a personnel group with the caller.</summary>
    public const string Team = "team";
    /// <summary>Every task the caller can see (the tenant scope).</summary>
    public const string Organization = "organization";

    public static readonly IReadOnlyList<string> All = new[] { Mine, Team, Organization };

    /// <summary>The canonical scope (case-insensitive; "me" is mine, "org" / "all" organization), or null.</summary>
    public static string? Normalize(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "mine" or "me" or "my" => Mine,
        "team" => Team,
        "organization" or "organisation" or "org" or "all" => Organization,
        _ => null
    };
}

/// <summary>How an overview groups its tasks (REST <c>groupBy=</c>, Lua <c>group_by</c>).</summary>
public static class TaskBoardOverviewGroupings
{
    public const string Assignee = "assignee";
    /// <summary>Personnel groups of the assignee (a task counts in every group of its assignee).</summary>
    public const string PersonnelGroup = "personnelGroup";
    public const string Status = "status";

    public static readonly IReadOnlyList<string> All = new[] { Assignee, PersonnelGroup, Status };

    /// <summary>The canonical grouping (case-insensitive; "personnel_group", "group", "team" are personnelGroup), or null.</summary>
    public static string? Normalize(string? value) => (value ?? string.Empty).Trim().ToLowerInvariant().Replace("_", string.Empty).Replace("-", string.Empty) switch
    {
        "assignee" or "person" or "user" => Assignee,
        "personnelgroup" or "group" or "team" => PersonnelGroup,
        "status" or "state" => Status,
        _ => null
    };
}

/// <summary>What an overview is asked for.</summary>
public sealed class TaskBoardOverviewRequest
{
    /// <summary>A <see cref="TaskBoardOverviewScopes"/> value (null: organization).</summary>
    public string? Scope { get; set; }
    /// <summary>A <see cref="TaskBoardOverviewGroupings"/> value (null: assignee).</summary>
    public string? GroupBy { get; set; }
    /// <summary>Days ahead a due date counts as due soon (1-90, default <see cref="TaskBoardOverviewBuilder.DefaultDueSoonDays"/>).</summary>
    public int? DueSoonDays { get; set; }
    /// <summary>Open tasks listed per group (0-100, default <see cref="TaskBoardOverviewBuilder.DefaultOpenTasksPerGroup"/>).</summary>
    public int? OpenTasksPerGroup { get; set; }
}

/// <summary>Counters of one overview group (or of the whole overview).</summary>
public sealed class TaskBoardOverviewCounts
{
    public int Total { get; set; }
    public int ToDo { get; set; }
    public int InProgress { get; set; }
    public int Done { get; set; }
    /// <summary>Not Done.</summary>
    public int Open { get; set; }
    /// <summary>Open and past their due date.</summary>
    public int Overdue { get; set; }
    /// <summary>Open and due within the due-soon window (not overdue).</summary>
    public int DueSoon { get; set; }
    /// <summary>Open with a blocker that is not Done.</summary>
    public int Blocked { get; set; }
    /// <summary>Open without an assignee.</summary>
    public int Unassigned { get; set; }
}

/// <summary>An open task as an overview lists it.</summary>
public sealed record TaskBoardOverviewTask(
    Guid Id, string? Key, string Title, string Status, string Priority, string Severity, string? Assignee, string? AssigneeUserId,
    DateTimeOffset? DueAt, bool IsOverdue, bool IsDueSoon, bool IsBlocked);

/// <summary>One group of an overview: a person, a personnel group or a status column.</summary>
public sealed class TaskBoardOverviewGroup
{
    /// <summary>
    /// Stable key: a user id, <c>name:&lt;assignee text&gt;</c> for a free-text assignee, a personnel group id, a status;
    /// null for the "Unassigned" / "No personnel group" bucket.
    /// </summary>
    public string? Key { get; set; }
    public string Label { get; set; } = string.Empty;
    public TaskBoardOverviewCounts Counts { get; set; } = new();
    /// <summary>Open tasks of the group, most pressing first (overdue, then priority, then due date), bounded.</summary>
    public List<TaskBoardOverviewTask> OpenTasks { get; set; } = new();
    /// <summary>More open tasks exist than <see cref="OpenTasks"/> lists.</summary>
    public bool OpenTasksTruncated { get; set; }
}

/// <summary>A person whose tasks a mine / team overview covers.</summary>
public sealed record TaskBoardOverviewPerson(string UserId, string Name);

/// <summary>The organisational overview of the board (REST <c>GET /api/v1/tasks/overview</c>, Lua <c>tasks.overview</c>).</summary>
public sealed class TaskBoardOverview
{
    public string Scope { get; set; } = TaskBoardOverviewScopes.Organization;
    public string GroupBy { get; set; } = TaskBoardOverviewGroupings.Assignee;
    public DateTimeOffset GeneratedAt { get; set; }
    public int DueSoonDays { get; set; }
    /// <summary>The people of a mine / team scope (empty for organization).</summary>
    public List<TaskBoardOverviewPerson> People { get; set; } = new();
    /// <summary>Counters over every task of the scope (a task counted once, whatever the grouping).</summary>
    public TaskBoardOverviewCounts Totals { get; set; } = new();
    public List<TaskBoardOverviewGroup> Groups { get; set; } = new();
    /// <summary>The scope had more than <see cref="TaskBoardOverviewBuilder.MaxTasks"/> tasks; counts cover the first ones (newest first).</summary>
    public bool Truncated { get; set; }
}

/// <summary>A group a task belongs to in an overview (null key: the bucket without a person / group).</summary>
public readonly record struct TaskBoardOverviewKey(string? Key, string Label);

/// <summary>
/// Counts and groups the tasks of an overview. Pure (no data access): the host selects the scope's tasks, says which are
/// blocked and which groups a task belongs to, so REST, Lua and the tests share one implementation.
/// </summary>
public static class TaskBoardOverviewBuilder
{
    public const int DefaultDueSoonDays = 3;
    public const int MaxDueSoonDays = 90;
    public const int DefaultOpenTasksPerGroup = 10;
    public const int MaxOpenTasksPerGroup = 100;
    /// <summary>Most tasks one overview reads.</summary>
    public const int MaxTasks = 10000;

    public const string UnassignedLabel = "Unassigned";
    public const string NoGroupLabel = "No personnel group";

    /// <summary>Builds the overview of <paramref name="tasks"/> (scope already applied, at most <see cref="MaxTasks"/>).</summary>
    /// <param name="groupsOf">The groups of a task for the assignee / personnel-group groupings (empty: the bucket).</param>
    public static TaskBoardOverview Build(IReadOnlyList<TaskBoardTask> tasks, IReadOnlySet<Guid> blocked, string scope, string groupBy,
        Func<TaskBoardTask, IReadOnlyList<TaskBoardOverviewKey>> groupsOf, DateTimeOffset now, int dueSoonDays, int openTasksPerGroup)
    {
        var overview = new TaskBoardOverview
        {
            Scope = scope,
            GroupBy = groupBy,
            GeneratedAt = now,
            DueSoonDays = dueSoonDays
        };
        var dueSoonUntil = now.AddDays(dueSoonDays);
        var groups = new Dictionary<string, (TaskBoardOverviewGroup Group, List<TaskBoardTask> Open)>(StringComparer.Ordinal);
        const string bucket = "\u0000bucket";

        if (groupBy == TaskBoardOverviewGroupings.Status)
        {
            foreach (var status in TaskBoardStatuses.All)
            {
                groups[status] = (new TaskBoardOverviewGroup { Key = status, Label = StatusLabel(status) }, new List<TaskBoardTask>());
            }
        }

        foreach (var task in tasks)
        {
            Count(overview.Totals, task, blocked, now, dueSoonUntil);
            IReadOnlyList<TaskBoardOverviewKey> keys = groupBy == TaskBoardOverviewGroupings.Status
                ? new[] { new TaskBoardOverviewKey(task.Status, StatusLabel(task.Status)) }
                : groupsOf(task);
            if (keys.Count == 0)
            {
                keys = new[] { new TaskBoardOverviewKey(null, groupBy == TaskBoardOverviewGroupings.PersonnelGroup && task.Assignee != null ? NoGroupLabel : UnassignedLabel) };
            }
            foreach (var key in keys.DistinctBy(k => k.Key))
            {
                var dictionaryKey = key.Key ?? bucket + key.Label;
                if (!groups.TryGetValue(dictionaryKey, out var entry))
                {
                    entry = (new TaskBoardOverviewGroup { Key = key.Key, Label = key.Label }, new List<TaskBoardTask>());
                    groups[dictionaryKey] = entry;
                }
                Count(entry.Group.Counts, task, blocked, now, dueSoonUntil);
                if (task.Status != TaskBoardStatuses.Done) entry.Open.Add(task);
            }
        }

        foreach (var (group, open) in groups.Values)
        {
            var ordered = open
                .OrderByDescending(t => t.DueAt.HasValue && t.DueAt.Value < now)
                .ThenByDescending(t => TaskBoardPriorities.Rank(t.Priority))
                .ThenByDescending(t => TaskBoardSeverities.Rank(t.Severity))
                .ThenBy(t => t.DueAt.HasValue ? 0 : 1).ThenBy(t => t.DueAt)
                .ThenBy(t => t.CreatedAt).ThenBy(t => t.Id)
                .ToList();
            group.OpenTasks = ordered.Take(openTasksPerGroup).Select(t => Summary(t, blocked, now, dueSoonUntil)).ToList();
            group.OpenTasksTruncated = ordered.Count > openTasksPerGroup;
        }

        overview.Groups = groupBy == TaskBoardOverviewGroupings.Status
            ? TaskBoardStatuses.All.Select(s => groups[s].Group).ToList()
            : groups.Values.Select(v => v.Group)
                .OrderBy(g => g.Key == null ? 1 : 0)
                .ThenByDescending(g => g.Counts.Open)
                .ThenBy(g => g.Label, StringComparer.OrdinalIgnoreCase)
                .ThenBy(g => g.Key, StringComparer.Ordinal)
                .ToList();
        return overview;
    }

    /// <summary>The due-soon window and the per-group list length of a request, clamped.</summary>
    public static (int DueSoonDays, int OpenTasksPerGroup) Limits(TaskBoardOverviewRequest request) => (
        Math.Clamp(request.DueSoonDays ?? DefaultDueSoonDays, 1, MaxDueSoonDays),
        Math.Clamp(request.OpenTasksPerGroup ?? DefaultOpenTasksPerGroup, 0, MaxOpenTasksPerGroup));

    /// <summary>"To do", "In progress", "Done".</summary>
    public static string StatusLabel(string status) => TaskBoardStatuses.Normalize(status) switch
    {
        TaskBoardStatuses.ToDo => "To do",
        TaskBoardStatuses.InProgress => "In progress",
        TaskBoardStatuses.Done => "Done",
        _ => status
    };

    private static void Count(TaskBoardOverviewCounts counts, TaskBoardTask task, IReadOnlySet<Guid> blocked, DateTimeOffset now, DateTimeOffset dueSoonUntil)
    {
        counts.Total++;
        switch (task.Status)
        {
            case TaskBoardStatuses.ToDo: counts.ToDo++; break;
            case TaskBoardStatuses.InProgress: counts.InProgress++; break;
            case TaskBoardStatuses.Done: counts.Done++; return;
        }
        counts.Open++;
        if (task.DueAt is { } due)
        {
            if (due < now) counts.Overdue++;
            else if (due <= dueSoonUntil) counts.DueSoon++;
        }
        if (blocked.Contains(task.Id)) counts.Blocked++;
        if (task.Assignee == null && task.AssigneeUserId == null) counts.Unassigned++;
    }

    private static TaskBoardOverviewTask Summary(TaskBoardTask t, IReadOnlySet<Guid> blocked, DateTimeOffset now, DateTimeOffset dueSoonUntil) => new(
        t.Id, t.TaskKey, t.Title, t.Status, t.Priority, t.Severity, t.Assignee, t.AssigneeUserId, t.DueAt,
        t.DueAt is { } due && due < now, t.DueAt is { } soon && soon >= now && soon <= dueSoonUntil, blocked.Contains(t.Id));
}
