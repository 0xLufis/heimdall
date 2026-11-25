namespace Heimdall.Shared.Lua.Bridge;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Escalations;

/// <summary>
/// Pass-through decorator that counts the writes a real (not dry) run applied successfully, for the run history
/// of scheduled scripts (<c>lua_script_runs.writes_applied</c>). Reads and writes go to the inner provider unchanged.
/// </summary>
public sealed class CountingLuaPlantDataProvider : ILuaPlantDataProvider
{
    private readonly ILuaPlantDataProvider _inner;
    private int _writes;

    public CountingLuaPlantDataProvider(ILuaPlantDataProvider inner)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
    }

    /// <summary>Writes that succeeded so far.</summary>
    public int WritesApplied => Volatile.Read(ref _writes);

    private bool Count(bool applied)
    {
        if (applied) Interlocked.Increment(ref _writes);
        return applied;
    }

    public Task<Machine?> GetMachineAsync(string machineId, CancellationToken cancellationToken = default) =>
        _inner.GetMachineAsync(machineId, cancellationToken);

    public Task<IReadOnlyList<Machine>> ListMachinesAsync(string? status = null, string? machineType = null, string? lineGroupId = null, CancellationToken cancellationToken = default) =>
        _inner.ListMachinesAsync(status, machineType, lineGroupId, cancellationToken);

    public async Task<bool> UpdateMachineStatusAsync(string machineId, string status, string? reason = null, CancellationToken cancellationToken = default) =>
        Count(await _inner.UpdateMachineStatusAsync(machineId, status, reason, cancellationToken));

    public async Task<bool> SetMachineCustomFieldAsync(string machineId, string key, object? value, CancellationToken cancellationToken = default) =>
        Count(await _inner.SetMachineCustomFieldAsync(machineId, key, value, cancellationToken));

    public Task<object?> GetMachineCustomFieldAsync(string machineId, string key, CancellationToken cancellationToken = default) =>
        _inner.GetMachineCustomFieldAsync(machineId, key, cancellationToken);

    public Task<object?> GetGroupAsync(string groupId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        _inner.GetGroupAsync(groupId, groupType, cancellationToken);

    public Task<IReadOnlyList<object>> ListGroupsAsync(string groupType = "machine", CancellationToken cancellationToken = default) =>
        _inner.ListGroupsAsync(groupType, cancellationToken);

    public Task<IReadOnlyList<string>> GetGroupMembersAsync(string groupId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        _inner.GetGroupMembersAsync(groupId, groupType, cancellationToken);

    public async Task<bool> AddGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        Count(await _inner.AddGroupMemberAsync(groupId, memberId, groupType, cancellationToken));

    public async Task<bool> RemoveGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        Count(await _inner.RemoveGroupMemberAsync(groupId, memberId, groupType, cancellationToken));

    public Task<bool> IsGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        _inner.IsGroupMemberAsync(groupId, memberId, groupType, cancellationToken);

    public Task<double?> GetLatestTelemetryValueAsync(string machineId, string metric, CancellationToken cancellationToken = default) =>
        _inner.GetLatestTelemetryValueAsync(machineId, metric, cancellationToken);

    public Task<IReadOnlyList<(double Value, DateTimeOffset Timestamp)>> GetTelemetryHistoryAsync(string machineId, string metric, int count = 20, CancellationToken cancellationToken = default) =>
        _inner.GetTelemetryHistoryAsync(machineId, metric, count, cancellationToken);

    public async Task EmitTelemetryAsync(string machineId, string metric, double value, Dictionary<string, object?>? metadata = null, CancellationToken cancellationToken = default)
    {
        await _inner.EmitTelemetryAsync(machineId, metric, value, metadata, cancellationToken);
        Count(true);
    }

    public Task<MaintenanceTicket?> GetTicketAsync(Guid ticketId, CancellationToken cancellationToken = default) =>
        _inner.GetTicketAsync(ticketId, cancellationToken);

    public Task<IReadOnlyList<MaintenanceTicket>> ListTicketsAsync(string? status = null, string? machineId = null, string? priority = null, bool? isEscalated = null, CancellationToken cancellationToken = default) =>
        _inner.ListTicketsAsync(status, machineId, priority, isEscalated, cancellationToken);

    public async Task<MaintenanceTicket> CreateTicketAsync(MaintenanceTicket ticket, CancellationToken cancellationToken = default)
    {
        var created = await _inner.CreateTicketAsync(ticket, cancellationToken);
        Count(true);
        return created;
    }

    public async Task<bool> UpdateTicketStatusAsync(Guid ticketId, string status, string? notes = null, CancellationToken cancellationToken = default) =>
        Count(await _inner.UpdateTicketStatusAsync(ticketId, status, notes, cancellationToken));

    public async Task<bool> EscalateTicketAsync(Guid ticketId, string reason, string escalatedBy, string? target = null, CancellationToken cancellationToken = default) =>
        Count(await _inner.EscalateTicketAsync(ticketId, reason, escalatedBy, target, cancellationToken));

    // --- TASKS ---
    public Task<IReadOnlyList<LuaTask>> ListTasksAsync(TaskBoardFilter filter, CancellationToken cancellationToken = default) =>
        _inner.ListTasksAsync(filter, cancellationToken);

    public Task<LuaTask?> GetTaskAsync(string idOrKey, CancellationToken cancellationToken = default) =>
        _inner.GetTaskAsync(idOrKey, cancellationToken);

    public async Task<LuaTask?> CreateTaskAsync(TaskBoardDraft draft, CancellationToken cancellationToken = default) =>
        Counted(await _inner.CreateTaskAsync(draft, cancellationToken));

    public async Task<LuaTask?> UpdateTaskAsync(string idOrKey, TaskBoardChanges changes, CancellationToken cancellationToken = default) =>
        Counted(await _inner.UpdateTaskAsync(idOrKey, changes, cancellationToken));

    public async Task<LuaTask?> MoveTaskAsync(string idOrKey, string status, CancellationToken cancellationToken = default) =>
        Counted(await _inner.MoveTaskAsync(idOrKey, status, cancellationToken));

    public Task<IReadOnlyList<TicketTaskLink>?> ListTaskLinksAsync(string ticketIdOrNumber, CancellationToken cancellationToken = default) =>
        _inner.ListTaskLinksAsync(ticketIdOrNumber, cancellationToken);

    public async Task<TicketTaskLink?> LinkTaskAsync(string ticketIdOrNumber, string taskIdOrKey, bool blocksClosure, CancellationToken cancellationToken = default) =>
        Counted(await _inner.LinkTaskAsync(ticketIdOrNumber, taskIdOrKey, blocksClosure, cancellationToken));

    public async Task<LuaTask?> AddBlockerAsync(string idOrKey, string blockerIdOrKey, CancellationToken cancellationToken = default) =>
        Counted(await _inner.AddBlockerAsync(idOrKey, blockerIdOrKey, cancellationToken));

    public async Task<LuaTask?> RemoveBlockerAsync(string idOrKey, string blockerIdOrKey, CancellationToken cancellationToken = default) =>
        Counted(await _inner.RemoveBlockerAsync(idOrKey, blockerIdOrKey, cancellationToken));

    public Task<IReadOnlyList<TaskBoardTaskRef>?> ListBlockersAsync(string idOrKey, CancellationToken cancellationToken = default) =>
        _inner.ListBlockersAsync(idOrKey, cancellationToken);

    public Task<IReadOnlyList<LuaTaskComment>?> ListCommentsAsync(string idOrKey, CancellationToken cancellationToken = default) =>
        _inner.ListCommentsAsync(idOrKey, cancellationToken);

    public async Task<LuaTaskComment?> AddCommentAsync(string idOrKey, string body, CancellationToken cancellationToken = default) =>
        Counted(await _inner.AddCommentAsync(idOrKey, body, cancellationToken));

    public Task<string?> ResolveMentionAsync(string kind, string id, CancellationToken cancellationToken = default) =>
        _inner.ResolveMentionAsync(kind, id, cancellationToken);

    public Task<TaskBoardOverview?> OverviewAsync(TaskBoardOverviewRequest request, CancellationToken cancellationToken = default) =>
        _inner.OverviewAsync(request, cancellationToken);

    private T? Counted<T>(T? result) where T : class
    {
        Count(result != null);
        return result;
    }

    // --- ESCALATIONS (reads, not counted) ---
    public Task<TicketEscalationState?> GetTicketEscalationAsync(Guid ticketId, CancellationToken cancellationToken = default) =>
        _inner.GetTicketEscalationAsync(ticketId, cancellationToken);

    public Task<EscalationMatrixSnapshot> GetEscalationMatrixAsync(CancellationToken cancellationToken = default) =>
        _inner.GetEscalationMatrixAsync(cancellationToken);
    // --- END ESCALATIONS ---
}
