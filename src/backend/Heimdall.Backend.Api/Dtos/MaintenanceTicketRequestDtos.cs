using Heimdall.Contracts.Enums;

namespace Heimdall.Backend.Api.Dtos;

// Request / response types of MaintenanceTicketController (moved out of the controller file; JSON shapes unchanged).

public record EscalateTicketRequest(
    string Reason,
    string EscalatedBy,
    EscalationHandoverState HandoverState = EscalationHandoverState.Notification,
    string? Target = null,
    // Escalation-matrix level (1-based) to escalate to; null = one level up (or the level of the legacy target keyword).
    int? Level = null
);

public record DeescalateTicketRequest(string ResolvedBy, string? ResolutionNotes = null);

public record SetPendingRequest(PendingReason PendingReason, string? PendingDetails);

public record ReserveTicketRequest(string Technician);

public record QrPickupRequest(string Technician);

public record AutoCloseTicketRequest(string? MachineId, string? ControllerId, string? ClearedReason, string? ResolutionNotes);

public record RetractTicketRequest(string? RetractedBy, string? Reason);

/// <summary>
/// Body of <c>POST /api/v1/tickets/{id}/resolve</c>: the structured closing note (<c>issue</c> and
/// <c>immediateAction</c> required; <c>rootCause</c> and <c>longTermAction</c> optional) and, optional, the
/// technician's own free-text note, kept as written. Each field at most 4,000 characters, the free text 10,000.
/// </summary>
public record ResolveTicketRequest(string? Issue, string? ImmediateAction, string? RootCause = null, string? LongTermAction = null, string? FreeText = null);

/// <summary>
/// Body of <c>PATCH /api/v1/tickets/{id}/closing-note</c>: the parts to change. A missing (null) part stays as it is, an
/// empty one is cleared; <c>issue</c> and <c>immediateAction</c> cannot be cleared once set.
/// </summary>
public record UpdateClosingNoteRequest(string? Issue = null, string? ImmediateAction = null, string? RootCause = null, string? LongTermAction = null, string? FreeText = null);

/// <summary>
/// Answer of <c>GET /api/v1/tickets/closing-note-structurer</c>: whether a structurer can propose closing notes from
/// free text (<c>IClosingNoteStructurer</c>) and its identifier. Without one (the default) <c>available</c> is false.
/// </summary>
public record ClosingNoteStructurerStatusDto(bool Available, string? ConverterId);

public record StoppageDepartmentSummary(string Department, double StoppageMinutes, int IncidentCount);

public record StoppageStatsResponse(
    double TotalStoppageMinutesThisWeek,
    int TotalLineStopIncidents,
    IReadOnlyList<StoppageDepartmentSummary> DepartmentBreakdown,
    IReadOnlyList<object> TopWorstMachines
);

/// <summary>
/// Body of <c>POST /api/v1/tickets</c>: the fields a reporter states. Everything else is the server's: the id and
/// number, the reporter (<c>createdBy</c>), the change history, the timing and KPI fields (<c>startedAt</c>,
/// <c>qrScannedAt</c>, <c>reactionTimeMinutes</c>, <c>resolvedAt</c>, <c>slaDueAt</c>), <c>reservedBy</c>, the
/// escalation level and the resolved error definition. Properties not listed here are ignored when sent.
/// </summary>
public sealed class CreateTicketRequest
{
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    /// <summary><c>Open</c> (default) or <c>InProgress</c> (work starts now: started at creation, reaction time 0); anything else is 400.</summary>
    public string? Status { get; set; }
    public string? Priority { get; set; }
    public bool IsLineStop { get; set; }
    /// <summary>The stoppage the reporter states so far, in minutes; null or 0 lets the server measure it when the ticket resolves.</summary>
    public double? LineStopDurationMinutes { get; set; }
    public string? ResponsibleDepartment { get; set; }
    public string? OriginatorType { get; set; }
    public string? IssueType { get; set; }
    public string? ExternalOperatorId { get; set; }
    public string? ExternalOperatorName { get; set; }
    public string? Tags { get; set; }
    /// <summary>An existing user (id, name or e-mail) who is a member of the ticket's organisation; else 400.</summary>
    public string? AssignedTo { get; set; }
    /// <summary>A ticket that arrives escalated (always recorded as the caller's escalation, at the server's time).</summary>
    public bool IsEscalated { get; set; }
    public string? EscalationReason { get; set; }
    public string? EscalationTarget { get; set; }
    public EscalationHandoverState EscalationHandoverState { get; set; } = EscalationHandoverState.None;
    /// <summary>Honoured for platform administrators only (imports acting for someone else).</summary>
    public string? EscalatedBy { get; set; }
    public Guid? MachineId { get; set; }
    public Guid? ClientPcId { get; set; }
    public Guid? EquipmentId { get; set; }
    /// <summary>Alias of <see cref="EquipmentId"/>.</summary>
    public Guid? AssetId { get; set; }
    public Guid? TargetComponentId { get; set; }
    public string? TargetComponentBmk { get; set; }
    public string? AlarmCode { get; set; }
    public string? PlcErrorId { get; set; }
    public int? ReportedErrorNumber { get; set; }
    public string? ReportedErrorName { get; set; }
    public int? ReportedCatalogRevision { get; set; }
    public int? ReportedErrorVersion { get; set; }
    public string? ControllerSource { get; set; }
    public string? TelemetrySnapshot { get; set; }
    public string? TelemetryProbesJson { get; set; }
    public string? AffectedComponentIdsJson { get; set; }
    /// <summary>Platform administrators only (unscoped); a tenant's ticket always belongs to its organisation.</summary>
    public string? OrganizationId { get; set; }
    /// <summary>Platform administrators only, and never in the future (imports); everyone else gets the server's time.</summary>
    public DateTimeOffset? CreatedAt { get; set; }
}

/// <summary>
/// Body of <c>PUT /api/v1/tickets/{id}</c>: the editable fields of a ticket. Status changes go through
/// <c>PATCH /status</c>, <c>/pending</c>, <c>/reserve</c>, <c>/qr-pickup</c> and the closing endpoints; escalation through
/// <c>/escalate</c> and <c>/deescalate</c>; history, timing and KPI fields are written by the server. Properties not
/// listed here (a client that PUTs the ticket it read) are ignored.
/// </summary>
public sealed class UpdateTicketRequest
{
    /// <summary>Optional; when present it must equal the route id (400 otherwise).</summary>
    public Guid? Id { get; set; }
    public string Title { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string? Priority { get; set; }
    /// <summary>Detail of a Pending ticket; the status itself is not changed here.</summary>
    public PendingReason PendingReason { get; set; } = PendingReason.None;
    public string? PendingDetails { get; set; }
    public bool IsLineStop { get; set; }
    /// <summary>A correction of the stoppage; every change is recorded in the ticket history with the caller.</summary>
    public double? LineStopDurationMinutes { get; set; }
    public string? ResponsibleDepartment { get; set; }
    public string? OriginatorType { get; set; }
    public string? IssueType { get; set; }
    public string? ExternalOperatorId { get; set; }
    public string? ExternalOperatorName { get; set; }
    public string? Tags { get; set; }
    /// <summary>An existing user who is a member of the ticket's organisation (checked when it changes); else 400.</summary>
    public string? AssignedTo { get; set; }
    public Guid? MachineId { get; set; }
    public Guid? ClientPcId { get; set; }
    public Guid? EquipmentId { get; set; }
    /// <summary>Alias of <see cref="EquipmentId"/>.</summary>
    public Guid? AssetId { get; set; }
}
