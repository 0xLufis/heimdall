namespace App.Backend.Api.Dtos;

// Request / response types of TerminalTicketController (moved out of the controller file; JSON shapes unchanged).

/// <summary>Body of <c>POST api/v1/terminal/tickets</c>.</summary>
public sealed class TerminalTicketRequestDto
{
    /// <summary>Workstation certificate the trusted proxy verified (preferred): re-validated here against the trust store.</summary>
    public string? CertificatePem { get; set; }
    /// <summary>Workstation the BFF authenticated by its workstation token (used without a certificate).</summary>
    public Guid? ClientPcId { get; set; }
    /// <summary>Station id or custom identifier; must be bound to the workstation.</summary>
    public string StationId { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Category { get; set; }
    public string? ErrorCode { get; set; }
    /// <summary>Low, Medium, High or Critical (default High; Critical for a line stop).</summary>
    public string? Priority { get; set; }
    public bool IsLineStop { get; set; }
    /// <summary>Operator name or badge typed at the kiosk (informational).</summary>
    public string? OperatorName { get; set; }
}
