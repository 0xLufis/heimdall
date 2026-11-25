using Heimdall.Shared.Entities;

namespace Heimdall.Shared.Data;

/// <summary>A board task as other tasks refer to it (blockers, blocked tasks, open blockers of a refused move).</summary>
public sealed record TaskBoardTaskRef(Guid Id, string? Key, string Title, string Status, string? Assignee)
{
    public static TaskBoardTaskRef From(TaskBoardTask task) => new(task.Id, task.TaskKey, task.Title, task.Status, task.Assignee);

    /// <summary>Not Done: keeps the tasks it blocks blocked.</summary>
    public bool IsOpen => Status != TaskBoardStatuses.Done;
}

/// <summary>Why a dependency between two tasks is refused (<see cref="TaskBoardDependencyRules"/>).</summary>
public enum TaskDependencyRefusal
{
    None = 0,
    /// <summary>A task cannot block itself.</summary>
    Self,
    /// <summary>The tasks belong to different organizations.</summary>
    OtherOrganization,
    /// <summary>The pair exists already.</summary>
    Duplicate,
    /// <summary>The blocker already waits (directly or transitively) for the task it would block.</summary>
    Cycle
}

/// <summary>
/// Rules of task dependencies ("A is blocked by B"), shared by the REST API, the Lua bridge, the dry run and the test
/// provider so they agree: no self-dependency, both tasks of the same organization, no duplicate pair, no cycle (a
/// transitive check), and a task with an open blocker (one that is not Done) cannot be moved to Done; other moves are
/// allowed. Visibility (both tasks exist for the caller) is the caller's lookup: an invisible task is "not found".
/// </summary>
public static class TaskBoardDependencyRules
{
    /// <summary>
    /// Most tasks the cycle check visits. A larger graph is refused as a cycle (fail closed) rather than walked
    /// without bound; real boards stay far below it.
    /// </summary>
    public const int MaxCycleCheckVisits = 5000;

    /// <summary>Most blockers one task may have (keeps the board view and the Done check bounded).</summary>
    public const int MaxBlockersPerTask = 100;

    /// <summary>
    /// Checks a new dependency "<paramref name="blocked"/> is blocked by <paramref name="blocking"/>".
    /// <paramref name="existingBlockerIds"/> are the blocked task's current blockers; <paramref name="blockersOf"/>
    /// answers the blocker ids of a set of tasks (one step of the graph walk, batched).
    /// </summary>
    public static async Task<TaskDependencyRefusal> CheckAsync(TaskBoardTask blocked, TaskBoardTask blocking,
        IReadOnlyCollection<Guid> existingBlockerIds,
        Func<IReadOnlyCollection<Guid>, Task<IReadOnlyCollection<Guid>>> blockersOf)
    {
        ArgumentNullException.ThrowIfNull(blocked);
        ArgumentNullException.ThrowIfNull(blocking);
        ArgumentNullException.ThrowIfNull(blockersOf);
        if (blocked.Id == blocking.Id) return TaskDependencyRefusal.Self;
        if (!SameOrganization(blocked.OrganizationId, blocking.OrganizationId)) return TaskDependencyRefusal.OtherOrganization;
        if (existingBlockerIds.Contains(blocking.Id)) return TaskDependencyRefusal.Duplicate;
        return await CreatesCycleAsync(blocked.Id, blocking.Id, blockersOf) ? TaskDependencyRefusal.Cycle : TaskDependencyRefusal.None;
    }

    /// <summary>
    /// Whether "<paramref name="blocked"/> is blocked by <paramref name="blocking"/>" closes a cycle: the blocker
    /// already waits, directly or through other tasks, for <paramref name="blocked"/>. A breadth-first walk over the
    /// blockers of <paramref name="blocking"/>, one batched lookup per level, at most <see cref="MaxCycleCheckVisits"/> tasks.
    /// </summary>
    public static async Task<bool> CreatesCycleAsync(Guid blocked, Guid blocking,
        Func<IReadOnlyCollection<Guid>, Task<IReadOnlyCollection<Guid>>> blockersOf)
    {
        if (blocked == blocking) return true;
        var visited = new HashSet<Guid> { blocking };
        IReadOnlyCollection<Guid> frontier = new[] { blocking };
        while (frontier.Count > 0)
        {
            var next = new List<Guid>();
            foreach (var id in await blockersOf(frontier))
            {
                if (id == blocked) return true;
                if (visited.Add(id)) next.Add(id);
            }
            if (visited.Count > MaxCycleCheckVisits) return true;
            frontier = next;
        }
        return false;
    }

    /// <summary>The same organization (both null: shared tasks).</summary>
    public static bool SameOrganization(string? a, string? b) =>
        string.Equals(string.IsNullOrEmpty(a) ? null : a, string.IsNullOrEmpty(b) ? null : b, StringComparison.Ordinal);

    /// <summary>A task is blocked while any of its blockers is not Done.</summary>
    public static bool IsBlocked(IEnumerable<TaskBoardTaskRef>? blockers) => blockers?.Any(b => b.IsOpen) == true;

    /// <summary>The blockers that keep a task from being Done.</summary>
    public static IReadOnlyList<TaskBoardTaskRef> OpenBlockers(IEnumerable<TaskBoardTaskRef>? blockers) =>
        blockers?.Where(b => b.IsOpen).ToList() ?? (IReadOnlyList<TaskBoardTaskRef>)Array.Empty<TaskBoardTaskRef>();

    /// <summary>Whether <paramref name="changes"/> move <paramref name="task"/> into Done (from another column).</summary>
    public static bool MovesToDone(TaskBoardTask task, TaskBoardChanges changes) =>
        changes.Status != null && TaskBoardStatuses.Normalize(changes.Status) == TaskBoardStatuses.Done && task.Status != TaskBoardStatuses.Done;

    /// <summary>The message of a refused dependency.</summary>
    public static string Describe(TaskDependencyRefusal refusal, string? blockedKey, string? blockingKey) => refusal switch
    {
        TaskDependencyRefusal.Self => "A task cannot block itself.",
        TaskDependencyRefusal.OtherOrganization => $"{blockingKey} belongs to another organization than {blockedKey}; only tasks of the same organization can block each other.",
        TaskDependencyRefusal.Duplicate => $"{blockingKey} already blocks {blockedKey}.",
        TaskDependencyRefusal.Cycle => $"{blockingKey} already waits for {blockedKey} (directly or through other tasks); the dependency would form a cycle.",
        _ => string.Empty
    };

    /// <summary>The message of a refused move to Done (409 <c>TaskBlocked</c>).</summary>
    public static string DescribeBlocked(string? taskKey, IReadOnlyList<TaskBoardTaskRef> openBlockers)
    {
        var keys = string.Join(", ", openBlockers.Select(b => $"{b.Key ?? b.Id.ToString()} ({b.Status})"));
        return openBlockers.Count == 1
            ? $"{taskKey} cannot be done while its blocker {keys} is not done."
            : $"{taskKey} cannot be done while {openBlockers.Count} blockers are not done: {keys}.";
    }
}
