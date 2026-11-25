namespace Heimdall.Backend.Api.Dtos;

// Request / response types of SkillsController (moved out of the controller file; JSON shapes unchanged).

public record AssignSkillRequest(
    string UserId,
    Guid SkillId,
    string? CertificateNumber = null,
    string? VerifiedBy = null,
    DateTimeOffset? ExpiresAt = null
);
