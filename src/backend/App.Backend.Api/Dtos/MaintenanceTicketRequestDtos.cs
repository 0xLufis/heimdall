using App.Contracts.Enums;

namespace App.Backend.Api.Dtos;

// Request / response types of MaintenanceTicketController (moved out of the controller file; JSON shapes unchanged).

public record EscalateTicketRequest(
    string Reason,
    string EscalatedBy,
    EscalationHandoverState HandoverState = EscalationHandoverState.Notification,
    string? Target = null
);

public record DeescalateTicketRequest(string ResolvedBy, string? ResolutionNotes = null);

public record SetPendingRequest(PendingReason PendingReason, string? PendingDetails);

public record ReserveTicketRequest(string Technician);

public record QrPickupRequest(string Technician);

public record AutoCloseTicketRequest(string? MachineId, string? ControllerId, string? ClearedReason, string? ResolutionNotes);

public record RetractTicketRequest(string? RetractedBy, string? Reason);

public record StoppageDepartmentSummary(string Department, double StoppageMinutes, int IncidentCount);

public record StoppageStatsResponse(
    double TotalStoppageMinutesThisWeek,
    int TotalLineStopIncidents,
    IReadOnlyList<StoppageDepartmentSummary> DepartmentBreakdown,
    IReadOnlyList<object> TopWorstMachines
);
