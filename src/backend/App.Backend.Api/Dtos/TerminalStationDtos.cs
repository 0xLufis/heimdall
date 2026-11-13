namespace App.Backend.Api.Dtos;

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
    /// <summary>Newest first, at most 20.</summary>
    public List<TerminalTicketSummaryDto> RecentTickets { get; set; } = new();
}
