namespace Heimdall.Shared.Lua.Bridge;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Escalations;

/// <summary>A write a script attempted during a dry run; recorded instead of applied.</summary>
/// <param name="Operation">Lua-facing operation, e.g. <c>tickets.create</c>, <c>machines.update_status</c>.</param>
/// <param name="Target">Id of the entity the write addresses (machine, ticket, group), when there is one.</param>
/// <param name="Arguments">The arguments the script passed (no entity graphs, only primitives).</param>
/// <param name="WouldSucceed">Whether the real provider would have accepted it as far as a read can tell: the target exists and
/// the run's access (rights, schedule targets, tenant scope) allows it.</param>
/// <param name="Reason">Why a real run would refuse it, when its access refuses it (null otherwise).</param>
public sealed record LuaRecordedWrite(string Operation, string? Target, IReadOnlyDictionary<string, object?> Arguments, bool WouldSucceed, string? Reason = null);

/// <summary>
/// Decorator for a dry run (KPI / script "test run"): reads go to the real provider, every write is
/// recorded in <see cref="RecordedWrites"/> and NOT applied. A write answers what the real one would
/// answer when its target exists (checked by a read) and, when the real provider enforces access
/// (<see cref="ILuaWriteAccessCheck"/>), when the run's access allows it; a refused write is recorded with
/// <c>WouldSucceed = false</c> and the reason, so script branches behave as in a real run.
/// Reads do not see recorded writes, except that a ticket or task created in the run can be read back by its id (a task
/// also by its placeholder key). Task writes answer the changed task as a copy; the stored task stays as it was.
/// </summary>
public sealed class DryRunLuaPlantDataProvider : ILuaPlantDataProvider
{
    /// <summary>Most writes recorded per run; further writes are counted in <see cref="DroppedWrites"/>.</summary>
    public const int MaxRecordedWrites = 500;

    private readonly ILuaPlantDataProvider _inner;
    private readonly object _gate = new();
    private readonly List<LuaRecordedWrite> _writes = new();
    private readonly Dictionary<Guid, MaintenanceTicket> _createdTickets = new();
    private readonly Dictionary<string, LuaTask> _createdTasks = new(StringComparer.OrdinalIgnoreCase);
    private int _dropped;

    public DryRunLuaPlantDataProvider(ILuaPlantDataProvider inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    /// <summary>The writes the script attempted, in call order (at most <see cref="MaxRecordedWrites"/>).</summary>
    public IReadOnlyList<LuaRecordedWrite> RecordedWrites
    {
        get { lock (_gate) return _writes.ToList(); }
    }

    /// <summary>Writes beyond <see cref="MaxRecordedWrites"/> that were not recorded (still not applied).</summary>
    public int DroppedWrites
    {
        get { lock (_gate) return _dropped; }
    }

    private bool Record(string operation, string? target, bool wouldSucceed, params (string Key, object? Value)[] arguments) =>
        Record(operation, target, wouldSucceed, null, arguments);

    /// <summary>Records a write; <paramref name="refusal"/> (the real run's access refusal) makes it fail.</summary>
    private bool Record(string operation, string? target, bool wouldSucceed, string? refusal, params (string Key, object? Value)[] arguments)
    {
        var succeeds = wouldSucceed && refusal == null;
        lock (_gate)
        {
            if (_writes.Count >= MaxRecordedWrites)
            {
                _dropped++;
            }
            else
            {
                _writes.Add(new LuaRecordedWrite(operation, target,
                    arguments.ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal), succeeds, refusal));
            }
        }
        return succeeds;
    }

    /// <summary>Why the real run would refuse <paramref name="write"/> (null: allowed, or the real provider enforces no access).</summary>
    private Task<string?> RefusalAsync(LuaWriteCheck write, CancellationToken cancellationToken) =>
        _inner is ILuaWriteAccessCheck check ? check.WriteRefusalAsync(write, cancellationToken) : Task.FromResult<string?>(null);

    private async Task<bool> MachineExistsAsync(string machineId, CancellationToken cancellationToken) =>
        !string.IsNullOrWhiteSpace(machineId) && await _inner.GetMachineAsync(machineId, cancellationToken) != null;

    private async Task<bool> TicketExistsAsync(Guid ticketId, CancellationToken cancellationToken)
    {
        lock (_gate)
        {
            if (_createdTickets.ContainsKey(ticketId)) return true;
        }
        return await _inner.GetTicketAsync(ticketId, cancellationToken) != null;
    }

    // --- MACHINES ---
    public Task<Machine?> GetMachineAsync(string machineId, CancellationToken cancellationToken = default) =>
        _inner.GetMachineAsync(machineId, cancellationToken);

    public Task<IReadOnlyList<Machine>> ListMachinesAsync(string? status = null, string? machineType = null, string? lineGroupId = null, CancellationToken cancellationToken = default) =>
        _inner.ListMachinesAsync(status, machineType, lineGroupId, cancellationToken);

    public async Task<bool> UpdateMachineStatusAsync(string machineId, string status, string? reason = null, CancellationToken cancellationToken = default) =>
        Record("machines.update_status", machineId, await MachineExistsAsync(machineId, cancellationToken),
            await RefusalAsync(new LuaWriteCheck("machines.update_status", machineId), cancellationToken), ("status", status), ("reason", reason));

    public async Task<bool> SetMachineCustomFieldAsync(string machineId, string key, object? value, CancellationToken cancellationToken = default) =>
        Record("machines.set_property", machineId, await MachineExistsAsync(machineId, cancellationToken),
            await RefusalAsync(new LuaWriteCheck("machines.set_property", machineId), cancellationToken), ("key", key), ("value", Primitive(value)));

    public Task<object?> GetMachineCustomFieldAsync(string machineId, string key, CancellationToken cancellationToken = default) =>
        _inner.GetMachineCustomFieldAsync(machineId, key, cancellationToken);

    // --- GROUPINGS ---
    public Task<object?> GetGroupAsync(string groupId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        _inner.GetGroupAsync(groupId, groupType, cancellationToken);

    public Task<IReadOnlyList<object>> ListGroupsAsync(string groupType = "machine", CancellationToken cancellationToken = default) =>
        _inner.ListGroupsAsync(groupType, cancellationToken);

    public Task<IReadOnlyList<string>> GetGroupMembersAsync(string groupId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        _inner.GetGroupMembersAsync(groupId, groupType, cancellationToken);

    public async Task<bool> AddGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        Record("groupings.add_member", groupId, await _inner.GetGroupAsync(groupId, groupType, cancellationToken) != null,
            await RefusalAsync(new LuaWriteCheck("groupings.add_member", groupId, Member: memberId, GroupType: groupType), cancellationToken),
            ("memberId", memberId), ("groupType", groupType));

    public async Task<bool> RemoveGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        Record("groupings.remove_member", groupId, await _inner.IsGroupMemberAsync(groupId, memberId, groupType, cancellationToken),
            await RefusalAsync(new LuaWriteCheck("groupings.remove_member", groupId, Member: memberId, GroupType: groupType), cancellationToken),
            ("memberId", memberId), ("groupType", groupType));

    public Task<bool> IsGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        _inner.IsGroupMemberAsync(groupId, memberId, groupType, cancellationToken);

    // --- TELEMETRY ---
    public Task<double?> GetLatestTelemetryValueAsync(string machineId, string metric, CancellationToken cancellationToken = default) =>
        _inner.GetLatestTelemetryValueAsync(machineId, metric, cancellationToken);

    public Task<IReadOnlyList<(double Value, DateTimeOffset Timestamp)>> GetTelemetryHistoryAsync(string machineId, string metric, int count = 20, CancellationToken cancellationToken = default) =>
        _inner.GetTelemetryHistoryAsync(machineId, metric, count, cancellationToken);

    public async Task EmitTelemetryAsync(string machineId, string metric, double value, Dictionary<string, object?>? metadata = null, CancellationToken cancellationToken = default)
    {
        Record("telemetry.emit", machineId, true, await RefusalAsync(new LuaWriteCheck("telemetry.emit", machineId), cancellationToken),
            ("metric", metric), ("value", value), ("metadata", metadata?.ToDictionary(m => m.Key, m => Primitive(m.Value))));
    }

    // --- TICKETS ---
    public Task<MaintenanceTicket?> GetTicketAsync(Guid ticketId, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (_createdTickets.TryGetValue(ticketId, out var created)) return Task.FromResult<MaintenanceTicket?>(created);
        }
        return _inner.GetTicketAsync(ticketId, cancellationToken);
    }

    public Task<IReadOnlyList<MaintenanceTicket>> ListTicketsAsync(string? status = null, string? machineId = null, string? priority = null, bool? isEscalated = null, CancellationToken cancellationToken = default) =>
        _inner.ListTicketsAsync(status, machineId, priority, isEscalated, cancellationToken);

    /// <summary>
    /// Records the ticket and answers it (readable by its id later in the run). A create the real run would refuse (which
    /// there raises and ends the run) is recorded as failing with the reason; the dry run goes on.
    /// </summary>
    public async Task<MaintenanceTicket> CreateTicketAsync(MaintenanceTicket ticket, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (ticket.Id == Guid.Empty) ticket.Id = Guid.NewGuid();
        ticket.CreatedAt = DateTimeOffset.UtcNow;
        var refusal = await RefusalAsync(new LuaWriteCheck("tickets.create", MachineId: ticket.MachineId), cancellationToken);
        lock (_gate)
        {
            _createdTickets[ticket.Id] = ticket;
        }
        Record("tickets.create", ticket.MachineId?.ToString(), true, refusal,
            ("ticketId", ticket.Id.ToString()), ("title", ticket.Title), ("priority", ticket.Priority), ("status", ticket.Status));
        return ticket;
    }

    public async Task<bool> UpdateTicketStatusAsync(Guid ticketId, string status, string? notes = null, CancellationToken cancellationToken = default) =>
        Record("tickets.update_status", ticketId.ToString(), await TicketExistsAsync(ticketId, cancellationToken) && !string.IsNullOrWhiteSpace(status),
            await RefusalAsync(new LuaWriteCheck("tickets.update_status", ticketId.ToString()), cancellationToken), ("status", status), ("notes", notes));

    public async Task<bool> EscalateTicketAsync(Guid ticketId, string reason, string escalatedBy, string? target = null, CancellationToken cancellationToken = default) =>
        Record("tickets.escalate", ticketId.ToString(), await TicketExistsAsync(ticketId, cancellationToken) && !string.IsNullOrWhiteSpace(reason),
            await RefusalAsync(new LuaWriteCheck("tickets.escalate", ticketId.ToString()), cancellationToken), ("reason", reason), ("escalatedBy", escalatedBy), ("target", target));

    /// <summary>The task-write refusal of the real run (tasks.* need tasks.write in the run's scope).</summary>
    private Task<string?> TaskRefusalAsync(string operation, CancellationToken cancellationToken) =>
        RefusalAsync(new LuaWriteCheck(operation), cancellationToken);

    // --- TASKS ---
    public Task<IReadOnlyList<LuaTask>> ListTasksAsync(TaskBoardFilter filter, CancellationToken cancellationToken = default) =>
        _inner.ListTasksAsync(filter, cancellationToken);

    public Task<LuaTask?> GetTaskAsync(string idOrKey, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (idOrKey != null && _createdTasks.TryGetValue(idOrKey.Trim(), out var created)) return Task.FromResult<LuaTask?>(created);
        }
        return _inner.GetTaskAsync(idOrKey!, cancellationToken);
    }

    public async Task<LuaTask?> CreateTaskAsync(TaskBoardDraft draft, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(draft);
        if (await TaskRefusalAsync("tasks.create", cancellationToken) is { } refused)
        {
            Record("tasks.create", draft.TicketId, false, refused, ("title", draft.Title), ("ticketId", draft.TicketId));
            return null;
        }
        MaintenanceTicket? ticket = null;
        if (!string.IsNullOrWhiteSpace(draft.TicketId))
        {
            ticket = Guid.TryParse(draft.TicketId, out var ticketId) ? await GetTicketAsync(ticketId, cancellationToken) : null;
            if (ticket == null && await _inner.ListTaskLinksAsync(draft.TicketId, cancellationToken) == null)
            {
                Record("tasks.create", draft.TicketId, false, ("title", draft.Title), ("ticketId", draft.TicketId));
                return null;
            }
        }
        var task = TaskBoardRules.NewTask(draft, DateTimeOffset.UtcNow, "Lua dry run", out var error, ticket?.Priority, ticket?.IsLineStop ?? false);
        if (task == null)
        {
            Record("tasks.create", draft.TicketId, false, ("title", draft.Title), ("error", error));
            return null;
        }
        LuaTask created;
        lock (_gate)
        {
            task.TaskKey = $"TASK-DRYRUN-{_createdTasks.Count / 2 + 1}";
            var tickets = ticket == null ? Array.Empty<LuaTaskTicketRef>()
                : new[] { new LuaTaskTicketRef(ticket.Id, ticket.TicketNumber, ticket.Title, ticket.Status, draft.BlocksClosure) };
            created = new LuaTask(task, tickets);
            _createdTasks[task.Id.ToString()] = created;
            _createdTasks[task.TaskKey] = created;
        }
        Record("tasks.create", draft.TicketId, true, ("taskId", task.Id.ToString()), ("title", task.Title), ("priority", task.Priority),
            ("severity", task.Severity), ("status", task.Status), ("assignee", task.Assignee), ("ticketId", draft.TicketId));
        return created;
    }

    public Task<LuaTask?> UpdateTaskAsync(string idOrKey, TaskBoardChanges changes, CancellationToken cancellationToken = default) =>
        RecordChangeAsync("tasks.update", idOrKey, changes, cancellationToken);

    public Task<LuaTask?> MoveTaskAsync(string idOrKey, string status, CancellationToken cancellationToken = default) =>
        RecordChangeAsync("tasks.move", idOrKey, new TaskBoardChanges { Status = status ?? string.Empty }, cancellationToken);

    private async Task<LuaTask?> RecordChangeAsync(string operation, string idOrKey, TaskBoardChanges changes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changes);
        var refusal = await TaskRefusalAsync(operation, cancellationToken);
        var changed = refusal == null ? await ChangedCopyAsync(idOrKey, changes, cancellationToken) : null;
        var arguments = new List<(string, object?)>();
        if (changes.Title != null) arguments.Add(("title", changes.Title));
        if (changes.Priority != null) arguments.Add(("priority", changes.Priority));
        if (changes.Severity != null) arguments.Add(("severity", changes.Severity));
        if (changes.Assignee != null) arguments.Add(("assignee", changes.Assignee));
        if (changes.Status != null) arguments.Add(("status", changes.Status));
        if (changes.ClearDueAt || changes.DueAt != null) arguments.Add(("dueAt", changes.ClearDueAt ? null : changes.DueAt!.Value.ToString("o")));
        Record(operation, changed?.Task.TaskKey ?? idOrKey, changed != null, refusal, arguments.ToArray());
        return changed;
    }

    /// <summary>
    /// The task with the changes applied to a copy, or null when it is unknown, a value is invalid or the change moves a
    /// task with an open blocker to Done (refused like the real board).
    /// </summary>
    private async Task<LuaTask?> ChangedCopyAsync(string idOrKey, TaskBoardChanges changes, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(idOrKey)) return null;
        var current = await GetTaskAsync(idOrKey, cancellationToken);
        if (current == null) return null;
        if (TaskBoardDependencyRules.MovesToDone(current.Task, changes) && current.View.IsBlocked) return null;
        var copy = TaskBoardRules.Copy(current.Task);
        return TaskBoardRules.Apply(copy, changes, DateTimeOffset.UtcNow) == null ? current with { Task = copy } : null;
    }

    // --- TASK DEPENDENCIES, COMMENTS, MENTIONS ---

    public async Task<LuaTask?> AddBlockerAsync(string idOrKey, string blockerIdOrKey, CancellationToken cancellationToken = default)
    {
        var task = string.IsNullOrWhiteSpace(idOrKey) ? null : await GetTaskAsync(idOrKey, cancellationToken);
        var blocker = string.IsNullOrWhiteSpace(blockerIdOrKey) ? null : await GetTaskAsync(blockerIdOrKey, cancellationToken);
        var refusal = TaskDependencyRefusal.None;
        if (task != null && blocker != null)
        {
            refusal = await TaskBoardDependencyRules.CheckAsync(task.Task, blocker.Task, task.View.BlockedBy.Select(b => b.Id).ToList(), BlockersOfAsync);
        }
        var accessRefusal = await TaskRefusalAsync("tasks.block", cancellationToken);
        bool ok = task != null && blocker != null && refusal == TaskDependencyRefusal.None
                  && task.View.BlockedBy.Count < TaskBoardDependencyRules.MaxBlockersPerTask && accessRefusal == null;
        Record("tasks.block", task?.Task.TaskKey ?? idOrKey, ok, accessRefusal, ("blocker", blocker?.Task.TaskKey ?? blockerIdOrKey),
            ("refusal", refusal == TaskDependencyRefusal.None ? null : refusal.ToString()));
        if (!ok) return null;
        var view = task!.View;
        return task with { Relations = view with { BlockedBy = view.BlockedBy.Append(TaskBoardTaskRef.From(blocker!.Task)).ToList() } };
    }

    public async Task<LuaTask?> RemoveBlockerAsync(string idOrKey, string blockerIdOrKey, CancellationToken cancellationToken = default)
    {
        var task = string.IsNullOrWhiteSpace(idOrKey) ? null : await GetTaskAsync(idOrKey, cancellationToken);
        var blocker = string.IsNullOrWhiteSpace(blockerIdOrKey) ? null : await GetTaskAsync(blockerIdOrKey, cancellationToken);
        var refusal = await TaskRefusalAsync("tasks.unblock", cancellationToken);
        bool ok = task != null && blocker != null && task.View.BlockedBy.Any(b => b.Id == blocker.Task.Id) && refusal == null;
        Record("tasks.unblock", task?.Task.TaskKey ?? idOrKey, ok, refusal, ("blocker", blocker?.Task.TaskKey ?? blockerIdOrKey));
        if (!ok) return null;
        var view = task!.View;
        return task with { Relations = view with { BlockedBy = view.BlockedBy.Where(b => b.Id != blocker!.Task.Id).ToList() } };
    }

    public async Task<IReadOnlyList<TaskBoardTaskRef>?> ListBlockersAsync(string idOrKey, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (idOrKey != null && _createdTasks.TryGetValue(idOrKey.Trim(), out var created)) return created.View.BlockedBy;
        }
        return await _inner.ListBlockersAsync(idOrKey!, cancellationToken);
    }

    /// <summary>One step of the dry run's cycle walk: the stored blockers (tasks created in the run have none).</summary>
    private async Task<IReadOnlyCollection<Guid>> BlockersOfAsync(IReadOnlyCollection<Guid> taskIds)
    {
        var result = new List<Guid>();
        foreach (var id in taskIds)
        {
            var blockers = await ListBlockersAsync(id.ToString());
            if (blockers != null) result.AddRange(blockers.Select(b => b.Id));
        }
        return result;
    }

    public async Task<IReadOnlyList<LuaTaskComment>?> ListCommentsAsync(string idOrKey, CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            if (idOrKey != null && _createdTasks.ContainsKey(idOrKey.Trim())) return Array.Empty<LuaTaskComment>();
        }
        return await _inner.ListCommentsAsync(idOrKey!, cancellationToken);
    }

    public async Task<LuaTaskComment?> AddCommentAsync(string idOrKey, string body, CancellationToken cancellationToken = default)
    {
        var task = string.IsNullOrWhiteSpace(idOrKey) ? null : await GetTaskAsync(idOrKey, cancellationToken);
        var text = body?.Trim() ?? string.Empty;
        var refusal = await TaskRefusalAsync("tasks.comment", cancellationToken);
        bool ok = task != null && text.Length > 0 && text.Length <= TaskBoardRules.MaxCommentLength && refusal == null;
        Record("tasks.comment", task?.Task.TaskKey ?? idOrKey, ok, refusal, ("body", text.Length > 200 ? text[..200] : text));
        if (!ok) return null;
        var mentions = new List<TaskMentionRef>();
        foreach (var token in TaskMentions.Parse(text))
        {
            if (token.Kind == null || TaskMentions.NormalizeId(token.Kind, token.Id) is not { } id) continue;
            if (mentions.Any(m => m.Kind == token.Kind && m.Id == id)) continue;
            if (await _inner.ResolveMentionAsync(token.Kind, id, cancellationToken) is { } label)
            {
                mentions.Add(new TaskMentionRef(token.Kind, id, label, TaskMentions.Url(token.Kind, id)));
            }
        }
        var comment = new TaskBoardComment
        {
            OrganizationId = task!.Task.OrganizationId,
            TaskId = task.Task.Id,
            AuthorName = "Lua dry run",
            Body = text,
            CreatedAt = DateTimeOffset.UtcNow
        };
        return new LuaTaskComment(comment, mentions.Select(m => m with { CommentId = comment.Id }).ToList());
    }

    public Task<string?> ResolveMentionAsync(string kind, string id, CancellationToken cancellationToken = default) =>
        _inner.ResolveMentionAsync(kind, id, cancellationToken);

    public Task<TaskBoardOverview?> OverviewAsync(TaskBoardOverviewRequest request, CancellationToken cancellationToken = default) =>
        _inner.OverviewAsync(request, cancellationToken);

    public Task<IReadOnlyList<TicketTaskLink>?> ListTaskLinksAsync(string ticketIdOrNumber, CancellationToken cancellationToken = default) =>
        _inner.ListTaskLinksAsync(ticketIdOrNumber, cancellationToken);

    public async Task<TicketTaskLink?> LinkTaskAsync(string ticketIdOrNumber, string taskIdOrKey, bool blocksClosure, CancellationToken cancellationToken = default)
    {
        var links = string.IsNullOrWhiteSpace(ticketIdOrNumber) ? null : await _inner.ListTaskLinksAsync(ticketIdOrNumber, cancellationToken);
        var task = string.IsNullOrWhiteSpace(taskIdOrKey) ? null : await GetTaskAsync(taskIdOrKey, cancellationToken);
        var refusal = await TaskRefusalAsync("tasks.link", cancellationToken);
        bool ok = links != null && task != null && !links.Any(l => l.Provider == TaskTrackerProviders.Heimdall && l.ExternalId == task.Task.Id.ToString()) && refusal == null;
        Record("tasks.link", ticketIdOrNumber, ok, refusal, ("task", task?.Task.TaskKey ?? taskIdOrKey), ("blocksClosure", blocksClosure));
        if (!ok) return null;
        var ticketId = links!.FirstOrDefault()?.MaintenanceTicketId
                       ?? (Guid.TryParse(ticketIdOrNumber, out var parsed) ? parsed : Guid.Empty);
        return new TicketTaskLink
        {
            MaintenanceTicketId = ticketId,
            OrganizationId = task!.Task.OrganizationId,
            Provider = TaskTrackerProviders.Heimdall,
            ExternalKey = task.Task.TaskKey ?? task.Task.Id.ToString(),
            ExternalId = task.Task.Id.ToString(),
            Title = task.Task.Title,
            Status = task.Task.Status,
            StatusCategory = TaskBoardStatuses.Normalize(task.Task.Status) ?? TaskStatusCategories.Unknown,
            Assignee = task.Task.Assignee,
            BlocksClosure = blocksClosure
        };
    }

    // --- ESCALATIONS (reads go to the real provider) ---
    public Task<TicketEscalationState?> GetTicketEscalationAsync(Guid ticketId, CancellationToken cancellationToken = default) =>
        _inner.GetTicketEscalationAsync(ticketId, cancellationToken);

    public Task<EscalationMatrixSnapshot> GetEscalationMatrixAsync(CancellationToken cancellationToken = default) =>
        _inner.GetEscalationMatrixAsync(cancellationToken);
    // --- END ESCALATIONS ---

    /// <summary>Keeps recorded arguments serialisable: primitives as they are, anything else as text.</summary>
    private static object? Primitive(object? value) => value switch
    {
        null or string or bool or double or float or int or long or decimal => value,
        _ => value.ToString()
    };
}
