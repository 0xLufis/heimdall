using Heimdall.Contracts.Security;

namespace Heimdall.Backend.Api.Dtos;

// Request / response types of TechnicianController (moved out of the controller file; JSON shapes unchanged).

public class TechnicianCandidateDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Role { get; set; } = HeimdallRoles.Technician;
    /// <summary>Not recorded for users yet; null rather than an invented value.</summary>
    public string? Department { get; set; }
    /// <summary>Not recorded for users yet; null rather than an invented value.</summary>
    public string? Specialization { get; set; }
    public bool IsOutOfOffice { get; set; }
    public int AssignedRulesCount { get; set; }
}
