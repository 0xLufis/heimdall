using Heimdall.Shared.Entities;

namespace Heimdall.Backend.Api.Dtos;

// Request / response types of AutomationSecurityGroupController (moved out of the controller file; JSON shapes unchanged).

/// <summary>Response of <c>GET api/v1/automation/security-groups/mappings</c>.</summary>
public sealed class AutomationMappingListDto
{
    public int Count { get; init; }
    /// <summary>Id of the key that made the call.</summary>
    public string KeyId { get; init; } = string.Empty;
    public IReadOnlyList<SecurityGroupMapping> Data { get; init; } = Array.Empty<SecurityGroupMapping>();
}

/// <summary>Response of <c>POST api/v1/automation/security-groups/mappings</c>.</summary>
public sealed class AutomationMappingWriteResultDto
{
    /// <summary>True when a new mapping was created, false when an existing one was updated.</summary>
    public bool Created { get; init; }
    public string KeyId { get; init; } = string.Empty;
    public SecurityGroupMapping Mapping { get; init; } = new();
}

/// <summary>
/// Body of <c>POST api/v1/automation/security-groups/sync</c>: a user (by id, or by e-mail) and the directory groups
/// they belong to, with an optional ticket reference for the audit trail.
/// </summary>
public sealed class AutomationMembershipSyncRequest
{
    /// <summary>Better-Auth user id (<c>auth.user.id</c>); either this or <see cref="Email"/>.</summary>
    public string? UserId { get; set; }
    public string? Email { get; set; }
    public List<string> GroupIdentifiers { get; set; } = new();
    /// <summary>Change or request ticket that authorised the sync (e.g. "RITM0012345").</summary>
    public string? TicketId { get; set; }
}

/// <summary>One organization a membership sync enrolled the user in (or found them in).</summary>
public sealed record AutomationEnrolledOrganizationDto(string OrganizationId, string OrganizationName, string Role, bool IsNew);

/// <summary>The sync's outcome (the former BFF route's <c>syncResult</c>).</summary>
public sealed class AutomationMembershipSyncResultDto
{
    public string UserId { get; init; } = string.Empty;
    /// <summary>Group identifiers that matched an enabled mapping visible to the key.</summary>
    public IReadOnlyList<string> MatchedGroups { get; init; } = Array.Empty<string>();
    public IReadOnlyList<AutomationEnrolledOrganizationDto> EnrolledOrganizations { get; init; } = Array.Empty<AutomationEnrolledOrganizationDto>();
    /// <summary>
    /// Matched organizations not enrolled: unknown organization ids, and mappings that grant platform administration
    /// (automation never acts on those).
    /// </summary>
    public IReadOnlyList<string> Skipped { get; init; } = Array.Empty<string>();
}

/// <summary>Response of <c>POST api/v1/automation/security-groups/sync</c> (the former BFF route's shape).</summary>
public sealed class AutomationMembershipSyncResponseDto
{
    public bool Success { get; init; } = true;
    public string Message { get; init; } = string.Empty;
    public AutomationMembershipSyncResultDto SyncResult { get; init; } = new();
    public string? TicketReference { get; init; }
    public string KeyId { get; init; } = string.Empty;
}
