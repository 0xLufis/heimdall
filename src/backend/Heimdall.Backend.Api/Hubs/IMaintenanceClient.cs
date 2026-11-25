using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Telemetry;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Hubs;

public interface IMaintenanceClient
{
    Task TicketCreated(MaintenanceTicket ticket);
    Task TicketUpdated(MaintenanceTicket ticket);
    Task TicketDeleted(Guid ticketId);
    Task StatusChanged(Guid ticketId, string newStatus);
    Task ReceiveNotification(string message);
    /// <summary>
    /// Inventory changed. Agent reports name the client PC (hostname, MAC) and no items; item changes
    /// (create, edit, stock movement, delete) carry the changed <paramref name="itemIds"/> and empty host
    /// fields; a bulk import carries none. Clients refetch their registry window when an id is in it or
    /// none is given.
    /// </summary>
    Task InventoryUpdated(string source, string hostname, string macAddress, IReadOnlyList<Guid>? itemIds = null);
    Task TelemetryReceived(string hostname, string macAddress, object telemetrySummary);
    Task PlcMemoryReceived(string hostname, string machineIdentifier, string amsNetId, string symbolName, object memoryData);
    /// <summary>Station production KPIs derived from ingested PLC telemetry (sent to the station's org group).</summary>
    Task StationTelemetryReceived(string stationId, StationTelemetryBroadcastDto stationKpi);
    /// <summary>Station machine dynamics derived from ingested PLC telemetry (sent to the station's org group).</summary>
    Task StationOscillationReceived(string stationId, StationOscillationBroadcastDto oscillationData);
    /// <summary>An agent lifecycle / power report was ingested (sent to the client PC's org group).</summary>
    Task AgentLifecycleChanged(AgentLifecycleBroadcastDto lifecycle);
    /// <summary>An alert rule fired for a station (sent to the station's org group).</summary>
    Task AlertRaised(AlertRaisedBroadcastDto alert);
    /// <summary>A scheduled / run-now Lua script run finished (sent to the script owner's org group; global scripts: platform administrators).</summary>
    Task LuaScriptRunFinished(Heimdall.Backend.Api.Dtos.LuaScriptRunDto run);
    /// <summary>A Lua access request was filed, decided, revoked or invalidated (to the script's organisation and platform administrators).</summary>
    Task LuaAccessRequestChanged(Heimdall.Backend.Api.Services.LuaAccess.LuaAccessRequestDto request);
    /// <summary>
    /// A board task changed (created, edited / moved, deleted, its blockers or comments), to the task's organization and
    /// platform administrators (tasks without an organization: administrators only). Ids only: open boards refetch.
    /// </summary>
    Task TaskBoardChanged(Heimdall.Backend.Api.Dtos.TaskBoardChangeDto change);
}
