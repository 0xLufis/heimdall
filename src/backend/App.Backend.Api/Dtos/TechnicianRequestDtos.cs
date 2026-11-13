using App.Contracts.Security;

namespace App.Backend.Api.Dtos;

// Request / response types of TechnicianController (moved out of the controller file; JSON shapes unchanged).

public class TechnicianCandidateDto
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Role { get; set; } = HeimdallRoles.Technician;
    public string Department { get; set; } = "Plant Maintenance";
    public string Specialization { get; set; } = "General";
    public bool IsOutOfOffice { get; set; }
    public int AssignedRulesCount { get; set; }
}
