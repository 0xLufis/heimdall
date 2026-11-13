using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.SignalR;
using App.Backend.Api.Security;
using App.Contracts.Telemetry;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace App.Backend.Api.Hubs;

public interface IMaintenanceClient
{
    Task TicketCreated(MaintenanceTicket ticket);
    Task TicketUpdated(MaintenanceTicket ticket);
    Task TicketDeleted(Guid ticketId);
    Task StatusChanged(Guid ticketId, string newStatus);
    Task ReceiveNotification(string message);
    Task InventoryUpdated(string source, string hostname, string macAddress);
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
}
