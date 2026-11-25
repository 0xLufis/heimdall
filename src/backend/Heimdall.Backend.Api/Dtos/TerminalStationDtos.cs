namespace Heimdall.Backend.Api.Dtos;

/// <summary>One of a ticket's latest comments as a kiosk terminal shows it.</summary>
public sealed class TerminalTicketCommentDto
{
    public string Author { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
}

/// <summary>A ticket as a kiosk terminal lists it.</summary>
public sealed class TerminalTicketSummaryDto
{
    public Guid Id { get; set; }
    public string? TicketNumber { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string Priority { get; set; } = string.Empty;
    public bool IsLineStop { get; set; }
    public string? AlarmCode { get; set; }
    public string? AssignedTo { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? Description { get; set; }
    public string IssueType { get; set; } = string.Empty;
    public string? CreatedBy { get; set; }
    public string? ExternalOperatorName { get; set; }
    /// <summary>When a technician checked in at the station with the ticket's QR code; null when nobody did.</summary>
    public DateTimeOffset? QrScannedAt { get; set; }
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? ResolvedAt { get; set; }
    /// <summary>At most 3, newest first.</summary>
    public List<TerminalTicketCommentDto> LatestComments { get; set; } = new();
    /// <summary>False for the closed statuses (<c>Resolved</c>, <c>Closed</c>).</summary>
    public bool IsOpen { get; set; }
}

/// <summary>
/// The station's latest real telemetry (<c>StationTelemetrySnapshot</c>). Every measurement is null until a PLC has
/// reported it; <see cref="State"/> is the verdict the analytics station endpoints give the station.
/// </summary>
public sealed class TerminalStationTelemetryDto
{
    /// <summary>NO_DATA, OFFLINE, STALE, UNKNOWN, or the PLC-reported state (RUNNING, IDLE, WARNING, FAULTED, MAINTENANCE).</summary>
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? LastDataAt { get; set; }
    public double? CycleTimeMs { get; set; }
    public double? SpindleRpm { get; set; }
    public double? TemperatureC { get; set; }
    public double? VibrationMmS { get; set; }
    public double? PowerKw { get; set; }
    public long? TotalPartsProduced { get; set; }
    public long? ScrapParts { get; set; }
    /// <summary>OEE as reported, else A x P x Q when all three are known.</summary>
    public double? Oee { get; set; }
}

/// <summary>Answer of <c>GET api/v1/terminal/stations/{key}</c>.</summary>
public sealed class TerminalStationDto
{
    public Guid Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? CustomIdentifier { get; set; }
    public string? Status { get; set; }
    public string? OperationalState { get; set; }
    public Guid WorkstationId { get; set; }
    public string? WorkstationHostname { get; set; }
    public string? MachineType { get; set; }
    /// <summary>The legacy line / group text of the station.</summary>
    public string? GroupId { get; set; }
    public Guid? LineGroupId { get; set; }
    /// <summary>Name of the station's line group, when it has one.</summary>
    public string? LineName { get; set; }
    /// <summary>Null when the station has no telemetry snapshot.</summary>
    public TerminalStationTelemetryDto? Telemetry { get; set; }
    /// <summary>
    /// At most 20: the open tickets first (line stops first, then newest first), then the newest closed ones fill the
    /// remaining slots, so an old open ticket never drops out because newer closed ones exist.
    /// </summary>
    public List<TerminalTicketSummaryDto> RecentTickets { get; set; } = new();
}
