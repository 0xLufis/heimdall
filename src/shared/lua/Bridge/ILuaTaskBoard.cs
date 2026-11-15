namespace App.Shared.Lua.Bridge;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using App.Shared.Data;
using App.Shared.Entities;

/// <summary>A ticket a board task is linked to, as <c>tasks.*</c> returns it.</summary>
public sealed record LuaTaskTicketRef(Guid TicketId, string? TicketNumber, string Title, string Status, bool BlocksClosure);

/// <summary>A board task with the tickets it is linked to.</summary>
public sealed record LuaTask(TaskBoardTask Task, IReadOnlyList<LuaTaskTicketRef> Tickets);

/// <summary>
/// The task board part of the Lua data bridge (<c>tasks</c> global). Implementations answer null / false / an empty
/// list for unknown or invisible tasks and tickets and for refused writes; they never throw for bad input. A status
/// change to Done goes through the same path as the board (linked tickets update and may auto-close).
/// </summary>
public interface ILuaTaskBoard
{
    Task<IReadOnlyList<LuaTask>> ListTasksAsync(TaskBoardFilter filter, CancellationToken cancellationToken = default);
    /// <summary>A task by id (GUID) or key (TASK-000012).</summary>
    Task<LuaTask?> GetTaskAsync(string idOrKey, CancellationToken cancellationToken = default);
    Task<LuaTask?> CreateTaskAsync(TaskBoardDraft draft, CancellationToken cancellationToken = default);
    Task<LuaTask?> UpdateTaskAsync(string idOrKey, TaskBoardChanges changes, CancellationToken cancellationToken = default);
    /// <summary>Moves a task to a column (ToDo, InProgress, Done; case-insensitive).</summary>
    Task<LuaTask?> MoveTaskAsync(string idOrKey, string status, CancellationToken cancellationToken = default);
    /// <summary>All links of a ticket (board tasks, Jira, generic trackers); null when the ticket is unknown.</summary>
    Task<IReadOnlyList<TicketTaskLink>?> ListTaskLinksAsync(string ticketIdOrNumber, CancellationToken cancellationToken = default);
    /// <summary>Links a board task to a ticket; null when either is unknown or the link is refused (other organization, duplicate).</summary>
    Task<TicketTaskLink?> LinkTaskAsync(string ticketIdOrNumber, string taskIdOrKey, bool blocksClosure, CancellationToken cancellationToken = default);
}
