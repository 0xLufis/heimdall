using App.Shared.Data;
using App.Shared.Entities;
using App.Shared.Lua.Bridge;
using Microsoft.EntityFrameworkCore;

namespace App.Backend.Api.Services.TaskTracking;

/// <summary>
/// The built-in task board's operations, shared by <c>TaskBoardController</c> and the Lua <c>tasks</c> API
/// (<see cref="LuaTaskBoardBridge"/>): filtered / sorted listing, create, edit and move. Every change of a task goes
/// through <see cref="ChangeAsync"/>, which saves and then hands the task to
/// <see cref="TicketTaskLinkService.OnNativeTaskChangedAsync"/> (linked tickets take the new status; a Resolved ticket
/// whose last blocking task became Done closes). Reads and writes use the request's tenant-scoped context.
/// Refusals are <see cref="TaskLinkException"/>s.
/// </summary>
public sealed class TaskBoardService
{
    private readonly AppDbContext _db;
    private readonly TicketTaskLinkService _links;
    private readonly TimeProvider _clock;

    public TaskBoardService(AppDbContext db, TicketTaskLinkService links, TimeProvider? clock = null)
    {
        _db = db;
        _links = links;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Visible tasks matching <paramref name="filter"/>, in its order.</summary>
    public async Task<List<TaskBoardTask>> ListAsync(TaskBoardFilter filter, CancellationToken cancellationToken = default)
        => await TaskBoardQueries.Apply(_db.TaskBoardTasks.AsNoTracking(), filter, _db.TicketTaskLinks.AsNoTracking()).ToListAsync(cancellationToken);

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
    /// Creates a task for <paramref name="organizationId"/> at the end of its column (or at <paramref name="sortOrder"/>).
    /// <paramref name="ticket"/>: the ticket it is created for, whose priority (and line stop) are the defaults.
    /// </summary>
    public async Task<TaskBoardTask> CreateAsync(TaskBoardDraft draft, string? organizationId, string? actor,
        double? sortOrder = null, MaintenanceTicket? ticket = null, CancellationToken cancellationToken = default)
    {
        var task = TaskBoardRules.NewTask(draft, _clock.GetUtcNow(), Truncate(actor), out var error, ticket?.Priority, ticket?.IsLineStop ?? false)
                   ?? throw TaskLinkException.BadRequest(error!);
        task.OrganizationId = organizationId;
        task.SortOrder = sortOrder ?? await EndOfColumnAsync(task.Status, null, cancellationToken);
        _db.TaskBoardTasks.Add(task);
        await _db.SaveChangesAsync(cancellationToken);
        return task;
    }

    /// <summary>
    /// Validates and applies <paramref name="changes"/> to a tracked task and saves it; a task that changes column goes
    /// to the end of the new column unless <paramref name="sortOrder"/> places it. Linked tickets see the change at once
    /// (and a Resolved ticket closes when its last blocking task became Done).
    /// </summary>
    public async Task<TaskBoardTask> ChangeAsync(TaskBoardTask task, TaskBoardChanges changes, string? actor,
        double? sortOrder = null, CancellationToken cancellationToken = default)
    {
        var before = task.Status;
        var error = TaskBoardRules.Apply(task, changes, _clock.GetUtcNow());
        if (error != null) throw TaskLinkException.BadRequest(error);
        if (sortOrder != null) task.SortOrder = sortOrder.Value;
        else if (task.Status != before) task.SortOrder = await EndOfColumnAsync(task.Status, task.Id, cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        await _links.OnNativeTaskChangedAsync(task, actor, cancellationToken);
        return task;
    }

    private async Task<double> EndOfColumnAsync(string status, Guid? except, CancellationToken cancellationToken)
        => (await _db.TaskBoardTasks.Where(t => t.Status == status && t.Id != except).Select(t => (double?)t.SortOrder).MaxAsync(cancellationToken) ?? 0) + 1;

    private static string? Truncate(string? value) => value == null ? null : App.Contracts.Sanitization.StringSanitizer.Truncate(value, 255);
}
