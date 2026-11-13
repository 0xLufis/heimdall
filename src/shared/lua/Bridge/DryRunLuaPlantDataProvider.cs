namespace App.Shared.Lua.Bridge;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using App.Shared.Entities;

/// <summary>A write a script attempted during a dry run; recorded instead of applied.</summary>
/// <param name="Operation">Lua-facing operation, e.g. <c>tickets.create</c>, <c>machines.update_status</c>.</param>
/// <param name="Target">Id of the entity the write addresses (machine, ticket, group), when there is one.</param>
/// <param name="Arguments">The arguments the script passed (no entity graphs, only primitives).</param>
/// <param name="WouldSucceed">Whether the real provider would have accepted it as far as a read can tell (the target exists).</param>
public sealed record LuaRecordedWrite(string Operation, string? Target, IReadOnlyDictionary<string, object?> Arguments, bool WouldSucceed);

/// <summary>
/// Decorator for a dry run (KPI / script "test run"): reads go to the real provider, every write is
/// recorded in <see cref="RecordedWrites"/> and NOT applied. A write answers what the real one would
/// answer when its target exists (checked by a read), so script branches behave as in a real run.
/// Reads do not see recorded writes, except that a ticket created in the run can be read back by its id.
/// </summary>
public sealed class DryRunLuaPlantDataProvider : ILuaPlantDataProvider
{
    /// <summary>Most writes recorded per run; further writes are counted in <see cref="DroppedWrites"/>.</summary>
    public const int MaxRecordedWrites = 500;

    private readonly ILuaPlantDataProvider _inner;
    private readonly object _gate = new();
    private readonly List<LuaRecordedWrite> _writes = new();
    private readonly Dictionary<Guid, MaintenanceTicket> _createdTickets = new();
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

    private bool Record(string operation, string? target, bool wouldSucceed, params (string Key, object? Value)[] arguments)
    {
        lock (_gate)
        {
            if (_writes.Count >= MaxRecordedWrites)
            {
                _dropped++;
            }
            else
            {
                _writes.Add(new LuaRecordedWrite(operation, target,
                    arguments.ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal), wouldSucceed));
            }
        }
        return wouldSucceed;
    }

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
        Record("machines.update_status", machineId, await MachineExistsAsync(machineId, cancellationToken), ("status", status), ("reason", reason));

    public async Task<bool> SetMachineCustomFieldAsync(string machineId, string key, object? value, CancellationToken cancellationToken = default) =>
        Record("machines.set_property", machineId, await MachineExistsAsync(machineId, cancellationToken), ("key", key), ("value", Primitive(value)));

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
        Record("groupings.add_member", groupId, await _inner.GetGroupAsync(groupId, groupType, cancellationToken) != null, ("memberId", memberId), ("groupType", groupType));

    public async Task<bool> RemoveGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        Record("groupings.remove_member", groupId, await _inner.IsGroupMemberAsync(groupId, memberId, groupType, cancellationToken), ("memberId", memberId), ("groupType", groupType));

    public Task<bool> IsGroupMemberAsync(string groupId, string memberId, string groupType = "machine", CancellationToken cancellationToken = default) =>
        _inner.IsGroupMemberAsync(groupId, memberId, groupType, cancellationToken);

    // --- TELEMETRY ---
    public Task<double?> GetLatestTelemetryValueAsync(string machineId, string metric, CancellationToken cancellationToken = default) =>
        _inner.GetLatestTelemetryValueAsync(machineId, metric, cancellationToken);

    public Task<IReadOnlyList<(double Value, DateTimeOffset Timestamp)>> GetTelemetryHistoryAsync(string machineId, string metric, int count = 20, CancellationToken cancellationToken = default) =>
        _inner.GetTelemetryHistoryAsync(machineId, metric, count, cancellationToken);

    public Task EmitTelemetryAsync(string machineId, string metric, double value, Dictionary<string, object?>? metadata = null, CancellationToken cancellationToken = default)
    {
        Record("telemetry.emit", machineId, true, ("metric", metric), ("value", value),
            ("metadata", metadata?.ToDictionary(m => m.Key, m => Primitive(m.Value))));
        return Task.CompletedTask;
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

    public Task<MaintenanceTicket> CreateTicketAsync(MaintenanceTicket ticket, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (ticket.Id == Guid.Empty) ticket.Id = Guid.NewGuid();
        ticket.CreatedAt = DateTimeOffset.UtcNow;
        lock (_gate)
        {
            _createdTickets[ticket.Id] = ticket;
        }
        Record("tickets.create", ticket.MachineId?.ToString(), true,
            ("ticketId", ticket.Id.ToString()), ("title", ticket.Title), ("priority", ticket.Priority), ("status", ticket.Status));
        return Task.FromResult(ticket);
    }

    public async Task<bool> UpdateTicketStatusAsync(Guid ticketId, string status, string? notes = null, CancellationToken cancellationToken = default) =>
        Record("tickets.update_status", ticketId.ToString(), await TicketExistsAsync(ticketId, cancellationToken), ("status", status), ("notes", notes));

    public async Task<bool> EscalateTicketAsync(Guid ticketId, string reason, string escalatedBy, string? target = null, CancellationToken cancellationToken = default) =>
        Record("tickets.escalate", ticketId.ToString(), await TicketExistsAsync(ticketId, cancellationToken), ("reason", reason), ("escalatedBy", escalatedBy), ("target", target));

    /// <summary>Keeps recorded arguments serialisable: primitives as they are, anything else as text.</summary>
    private static object? Primitive(object? value) => value switch
    {
        null or string or bool or double or float or int or long or decimal => value,
        _ => value.ToString()
    };
}
