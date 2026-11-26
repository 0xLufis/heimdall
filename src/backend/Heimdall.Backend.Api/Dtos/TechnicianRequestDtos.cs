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

/// <summary>
/// Body of <c>POST</c> / <c>PUT api/v1/Technician/rules</c>: what a dedication says. Id, organisation, creation time
/// and <c>assignedByRole</c> are not part of it: the server sets them (a body value is ignored). Who may dedicate
/// whom is checked against the caller's roles (<see cref="Heimdall.Backend.Api.Security.DedicationGovernance"/>).
/// </summary>
public class TechnicianRuleWriteDto
{
    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.MaxLength(255)]
    public string Name { get; set; } = string.Empty;

    /// <summary>The dedicated person: an existing user's id (400 otherwise).</summary>
    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.MaxLength(128)]
    public string TechnicianId { get; set; } = string.Empty;

    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.MaxLength(255)]
    public string TechnicianName { get; set; } = string.Empty;

    [System.ComponentModel.DataAnnotations.MaxLength(255)]
    public string? TechnicianEmail { get; set; }

    /// <summary><c>technology</c>, <c>group</c> / line or <c>machine</c>.</summary>
    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.MaxLength(64)]
    public string ScopeType { get; set; } = "technology";

    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.MaxLength(128)]
    public string TargetId { get; set; } = string.Empty;

    [System.ComponentModel.DataAnnotations.MaxLength(128)]
    public string? CategoryFilter { get; set; }

    /// <summary>An existing user's id (400 otherwise); dedicated as well, so the same governance applies.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(128)]
    public string? BackupTechnicianId { get; set; }

    [System.ComponentModel.DataAnnotations.MaxLength(255)]
    public string? BackupTechnicianName { get; set; }
}

/// <summary>
/// Body of <c>POST</c> / <c>PUT api/v1/Technician/absences</c> (review r9 C-4): who is absent, why and when. Id,
/// organisation and <c>markedBy</c> (the caller) are the server's. The absent person and the backup must be users of
/// the caller's organisation (400), and the caller must be allowed to manage the absent person
/// (<see cref="Heimdall.Backend.Api.Security.DedicationGovernance"/>: everyone marks themselves; shift leaders their
/// technicians; group leaders anyone but plant management; managers and administrators anyone; 403 otherwise).
/// </summary>
public class ShiftAbsenceWriteDto
{
    /// <summary>The absent person's user id.</summary>
    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.MaxLength(128)]
    public string TechnicianId { get; set; } = string.Empty;

    /// <summary>Display name; the user's name when empty.</summary>
    [System.ComponentModel.DataAnnotations.MaxLength(255)]
    public string? TechnicianName { get; set; }

    [System.ComponentModel.DataAnnotations.Required]
    [System.ComponentModel.DataAnnotations.MaxLength(64)]
    public string Reason { get; set; } = "Sick";

    /// <summary>Start of the absence; now when omitted.</summary>
    public DateTimeOffset? StartDate { get; set; }

    public DateTimeOffset EndDate { get; set; }

    [System.ComponentModel.DataAnnotations.MaxLength(128)]
    public string? BackupTechnicianId { get; set; }

    [System.ComponentModel.DataAnnotations.MaxLength(255)]
    public string? BackupTechnicianName { get; set; }

    public bool Active { get; set; } = true;
}
