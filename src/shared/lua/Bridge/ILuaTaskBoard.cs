namespace Heimdall.Shared.Lua.Bridge;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;

/// <summary>A ticket a board task is linked to, as <c>tasks.*</c> returns it.</summary>
public sealed record LuaTaskTicketRef(Guid TicketId, string? TicketNumber, string Title, string Status, bool BlocksClosure);

/// <summary>A board task with the tickets it is linked to and its relations (blockers, blocked tasks, mentions, comments).</summary>
public sealed record LuaTask(TaskBoardTask Task, IReadOnlyList<LuaTaskTicketRef> Tickets, TaskBoardRelations? Relations = null)
{
    /// <summary>The relations, empty when the provider has none.</summary>
    public TaskBoardRelations View => Relations ?? TaskBoardRelations.Empty;
}

/// <summary>A task comment with its resolved mentions, as <c>tasks.comments</c> returns it.</summary>
public sealed record LuaTaskComment(TaskBoardComment Comment, IReadOnlyList<TaskMentionRef> Mentions);

/// <summary>
/// The task board part of the Lua data bridge (<c>tasks</c> global). Implementations answer null / false / an empty
/// list for unknown or invisible tasks and tickets and for refused writes; they never throw for bad input. A status
/// change to Done goes through the same path as the board (linked tickets update and may auto-close; a task with an
/// open blocker is refused).
/// </summary>
public interface ILuaTaskBoard
{
    Task<IReadOnlyList<LuaTask>> ListTasksAsync(TaskBoardFilter filter, CancellationToken cancellationToken = default);
    /// <summary>A task by id (GUID) or key (TASK-000012).</summary>
    Task<LuaTask?> GetTaskAsync(string idOrKey, CancellationToken cancellationToken = default);
    Task<LuaTask?> CreateTaskAsync(TaskBoardDraft draft, CancellationToken cancellationToken = default);
    Task<LuaTask?> UpdateTaskAsync(string idOrKey, TaskBoardChanges changes, CancellationToken cancellationToken = default);
    /// <summary>Moves a task to a column (ToDo, InProgress, Done; case-insensitive). Done is refused while a blocker is open.</summary>
    Task<LuaTask?> MoveTaskAsync(string idOrKey, string status, CancellationToken cancellationToken = default);
    /// <summary>All links of a ticket (board tasks, Jira, generic trackers); null when the ticket is unknown.</summary>
    Task<IReadOnlyList<TicketTaskLink>?> ListTaskLinksAsync(string ticketIdOrNumber, CancellationToken cancellationToken = default);
    /// <summary>Links a board task to a ticket; null when either is unknown or the link is refused (other organization, duplicate).</summary>
    Task<TicketTaskLink?> LinkTaskAsync(string ticketIdOrNumber, string taskIdOrKey, bool blocksClosure, CancellationToken cancellationToken = default);

    /// <summary>
    /// "<paramref name="idOrKey"/> is blocked by <paramref name="blockerIdOrKey"/>"; the blocked task afterwards, or null
    /// when either is unknown or the dependency is refused (self, other organization, duplicate, cycle).
    /// </summary>
    Task<LuaTask?> AddBlockerAsync(string idOrKey, string blockerIdOrKey, CancellationToken cancellationToken = default);
    /// <summary>Removes a dependency; the task afterwards, or null when either task is unknown or the pair does not exist.</summary>
    Task<LuaTask?> RemoveBlockerAsync(string idOrKey, string blockerIdOrKey, CancellationToken cancellationToken = default);
    /// <summary>The tasks blocking a task (Done ones included); null when the task is unknown.</summary>
    Task<IReadOnlyList<TaskBoardTaskRef>?> ListBlockersAsync(string idOrKey, CancellationToken cancellationToken = default);

    /// <summary>The comments of a task, oldest first; null when the task is unknown.</summary>
    Task<IReadOnlyList<LuaTaskComment>?> ListCommentsAsync(string idOrKey, CancellationToken cancellationToken = default);
    /// <summary>Adds a comment (mentions in the body are resolved); null when the task is unknown or the comment refused.</summary>
    Task<LuaTaskComment?> AddCommentAsync(string idOrKey, string body, CancellationToken cancellationToken = default);

    /// <summary>
    /// The name of a mention target the script may see (<see cref="TaskMentionKinds"/>), or null when it is unknown,
    /// invisible or the kind is unknown (the two are not told apart).
    /// </summary>
    Task<string?> ResolveMentionAsync(string kind, string id, CancellationToken cancellationToken = default);

    /// <summary>
    /// The overview of the board (<see cref="TaskBoardOverviewScopes"/>, <see cref="TaskBoardOverviewGroupings"/>); null
    /// when the scope needs a person and the run has none, or a value is unknown.
    /// </summary>
    Task<TaskBoardOverview?> OverviewAsync(TaskBoardOverviewRequest request, CancellationToken cancellationToken = default);
}
