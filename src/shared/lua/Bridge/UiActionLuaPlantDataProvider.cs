namespace Heimdall.Shared.Lua.Bridge;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Escalations;

/// <summary>
/// The provider of a UI action invocation: the owning script's top level runs again to rebuild the handler, and its
/// writes are recorded, not applied (<see cref="DryRunLuaPlantDataProvider"/>, as when the registry registers the
/// script); <see cref="ApplyWrites"/> switches to the real provider right before the handler runs, so only the
/// handler's writes are applied. Reads always see the real data.
/// </summary>
public sealed class UiActionLuaPlantDataProvider : ILuaPlantDataProvider
{
    private readonly ILuaPlantDataProvider _real;
    private volatile ILuaPlantDataProvider _current;

    public UiActionLuaPlantDataProvider(ILuaPlantDataProvider real)
    {
        _real = real ?? throw new ArgumentNullException(nameof(real));
        TopLevel = new DryRunLuaPlantDataProvider(real);
        _current = TopLevel;
    }

    /// <summary>The recorder of the top level's writes (discarded: they are what registering the script records too).</summary>
    public DryRunLuaPlantDataProvider TopLevel { get; }

    /// <summary>True once the handler phase started.</summary>
    public bool ApplyingWrites => ReferenceEquals(_current, _real);

    /// <summary>From now on writes go to the real provider (called right before the action's handler).</summary>
    public void ApplyWrites() => _current = _real;

    private ILuaPlantDataProvider Current => _current;

    public Task<Machine?> GetMachineAsync(string machineId, CancellationToken cancellationToken = default) =>
        Current.GetMachineAsync(machineId, cancellationToken);

    public Task<IReadOnlyList<Machine>> ListMachinesAsync(string? status = null, string? machineType = null, string? lineGroupId = null, CancellationToken cancellationToken = default) =>
        Current.ListMachinesAsync(status, machineType, lineGroupId, cancellationToken);

    public Task<bool> UpdateMachineStatusAsync(string machineId, string status, string? reason = null, CancellationToken cancellationToken = default) =>
        Current.UpdateMachineStatusAsync(machineId, status, reason, cancellationToken);

    public Task<bool> SetMachineCustomFieldAsync(string machineId, string key, object? value, CancellationToken cancellationToken = default) =>
        Current.SetMachineCustomFieldAsync(machineId, key, value, cancellationToken);

    public Task<object?> GetMachineCustomFieldAsync(string machineId, string key, CancellationToken cancellationToken = default) =>
        Current.GetMachineCustomFieldAsync(machineId, key, cancellationToken);

    public Task<object?> GetGroupAsync(string groupId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        Current.GetGroupAsync(groupId, groupType, cancellationToken);

    public Task<IReadOnlyList<object>> ListGroupsAsync(string groupType = "machine", CancellationToken cancellationToken = default) =>
        Current.ListGroupsAsync(groupType, cancellationToken);

    public Task<IReadOnlyList<string>> GetGroupMembersAsync(string groupId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        Current.GetGroupMembersAsync(groupId, groupType, cancellationToken);

    public Task<bool> AddGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        Current.AddGroupMemberAsync(groupId, memberId, groupType, cancellationToken);

    public Task<bool> RemoveGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        Current.RemoveGroupMemberAsync(groupId, memberId, groupType, cancellationToken);

    public Task<bool> IsGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        Current.IsGroupMemberAsync(groupId, memberId, groupType, cancellationToken);

    public Task<double?> GetLatestTelemetryValueAsync(string machineId, string metric, CancellationToken cancellationToken = default) =>
        Current.GetLatestTelemetryValueAsync(machineId, metric, cancellationToken);

    public Task<IReadOnlyList<(double Value, DateTimeOffset Timestamp)>> GetTelemetryHistoryAsync(string machineId, string metric, int count = 20, CancellationToken cancellationToken = default) =>
        Current.GetTelemetryHistoryAsync(machineId, metric, count, cancellationToken);

    public Task EmitTelemetryAsync(string machineId, string metric, double value, Dictionary<string, object?>? metadata = null, CancellationToken cancellationToken = default) =>
        Current.EmitTelemetryAsync(machineId, metric, value, metadata, cancellationToken);

    public Task<MaintenanceTicket?> GetTicketAsync(Guid ticketId, CancellationToken cancellationToken = default) =>
        Current.GetTicketAsync(ticketId, cancellationToken);

    public Task<IReadOnlyList<MaintenanceTicket>> ListTicketsAsync(string? status = null, string? machineId = null, string? priority = null, bool? isEscalated = null, CancellationToken cancellationToken = default) =>
        Current.ListTicketsAsync(status, machineId, priority, isEscalated, cancellationToken);

    public Task<MaintenanceTicket> CreateTicketAsync(MaintenanceTicket ticket, CancellationToken cancellationToken = default) =>
        Current.CreateTicketAsync(ticket, cancellationToken);

    public Task<bool> UpdateTicketStatusAsync(Guid ticketId, string status, string? notes = null, CancellationToken cancellationToken = default) =>
        Current.UpdateTicketStatusAsync(ticketId, status, notes, cancellationToken);

    public Task<bool> EscalateTicketAsync(Guid ticketId, string reason, string escalatedBy, string? target = null, CancellationToken cancellationToken = default) =>
        Current.EscalateTicketAsync(ticketId, reason, escalatedBy, target, cancellationToken);

    // --- TASKS ---
    public Task<IReadOnlyList<LuaTask>> ListTasksAsync(TaskBoardFilter filter, CancellationToken cancellationToken = default) =>
        Current.ListTasksAsync(filter, cancellationToken);

    public Task<LuaTask?> GetTaskAsync(string idOrKey, CancellationToken cancellationToken = default) =>
        Current.GetTaskAsync(idOrKey, cancellationToken);

    public Task<LuaTask?> CreateTaskAsync(TaskBoardDraft draft, CancellationToken cancellationToken = default) =>
        Current.CreateTaskAsync(draft, cancellationToken);

    public Task<LuaTask?> UpdateTaskAsync(string idOrKey, TaskBoardChanges changes, CancellationToken cancellationToken = default) =>
        Current.UpdateTaskAsync(idOrKey, changes, cancellationToken);

    public Task<LuaTask?> MoveTaskAsync(string idOrKey, string status, CancellationToken cancellationToken = default) =>
        Current.MoveTaskAsync(idOrKey, status, cancellationToken);

    public Task<IReadOnlyList<TicketTaskLink>?> ListTaskLinksAsync(string ticketIdOrNumber, CancellationToken cancellationToken = default) =>
        Current.ListTaskLinksAsync(ticketIdOrNumber, cancellationToken);

    public Task<TicketTaskLink?> LinkTaskAsync(string ticketIdOrNumber, string taskIdOrKey, bool blocksClosure, CancellationToken cancellationToken = default) =>
        Current.LinkTaskAsync(ticketIdOrNumber, taskIdOrKey, blocksClosure, cancellationToken);

    public Task<LuaTask?> AddBlockerAsync(string idOrKey, string blockerIdOrKey, CancellationToken cancellationToken = default) =>
        Current.AddBlockerAsync(idOrKey, blockerIdOrKey, cancellationToken);

    public Task<LuaTask?> RemoveBlockerAsync(string idOrKey, string blockerIdOrKey, CancellationToken cancellationToken = default) =>
        Current.RemoveBlockerAsync(idOrKey, blockerIdOrKey, cancellationToken);

    public Task<IReadOnlyList<TaskBoardTaskRef>?> ListBlockersAsync(string idOrKey, CancellationToken cancellationToken = default) =>
        Current.ListBlockersAsync(idOrKey, cancellationToken);

    public Task<IReadOnlyList<LuaTaskComment>?> ListCommentsAsync(string idOrKey, CancellationToken cancellationToken = default) =>
        Current.ListCommentsAsync(idOrKey, cancellationToken);

    public Task<LuaTaskComment?> AddCommentAsync(string idOrKey, string body, CancellationToken cancellationToken = default) =>
        Current.AddCommentAsync(idOrKey, body, cancellationToken);

    public Task<string?> ResolveMentionAsync(string kind, string id, CancellationToken cancellationToken = default) =>
        Current.ResolveMentionAsync(kind, id, cancellationToken);

    public Task<TaskBoardOverview?> OverviewAsync(TaskBoardOverviewRequest request, CancellationToken cancellationToken = default) =>
        Current.OverviewAsync(request, cancellationToken);

    // --- ESCALATIONS (reads) ---
    public Task<TicketEscalationState?> GetTicketEscalationAsync(Guid ticketId, CancellationToken cancellationToken = default) =>
        Current.GetTicketEscalationAsync(ticketId, cancellationToken);

    public Task<EscalationMatrixSnapshot> GetEscalationMatrixAsync(CancellationToken cancellationToken = default) =>
        Current.GetEscalationMatrixAsync(cancellationToken);
    // --- END ESCALATIONS ---
}
