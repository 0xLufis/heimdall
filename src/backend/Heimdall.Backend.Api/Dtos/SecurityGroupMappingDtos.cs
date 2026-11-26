namespace Heimdall.Backend.Api.Dtos;

using Heimdall.Shared.Entities;

/// <summary>
/// Create / replace body for security group mappings (session endpoint
/// <c>api/v1/SecurityGroupMapping</c> and <c>POST api/v1/automation/security-groups/mappings</c>).
/// Server-owned fields (id, timestamps) are not bindable.
/// </summary>
public class SecurityGroupMappingWriteDto
{
    public string IdentityProvider { get; set; } = "EntraID";
    public string GroupIdentifier { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string MappedRole { get; set; } = string.Empty;
    public string? OrganizationId { get; set; }
    public bool IsEnabled { get; set; } = true;
    /// <summary>Change / request ticket. The automation route also accepts it as <c>ticketId</c>.</summary>
    public string? SourceTicketId { get; set; }
    /// <summary>Alias of <see cref="SourceTicketId"/> used by ticketing webhooks.</summary>
    public string? TicketId { get; set; }
    /// <summary>Where the request came from; the session controller defaults it to <c>Heimdall Web UI</c>.</summary>
    public string? SourceSystem { get; set; }
    /// <summary>Requester. Taken from the body by the automation route only; the session controller records the caller.</summary>
    public string? RequestedBy { get; set; }
    /// <summary>Approver. Taken from the body by the automation route only; the session controller records the caller.</summary>
    public string? ApprovedBy { get; set; }
    public string? Reason { get; set; }

    /// <summary>Copies the bindable fields onto <paramref name="mapping"/> (trimmed; empty optional values become null).</summary>
    public void ApplyTo(SecurityGroupMapping mapping)
    {
        mapping.IdentityProvider = string.IsNullOrWhiteSpace(IdentityProvider) ? "EntraID" : IdentityProvider.Trim();
        mapping.GroupIdentifier = GroupIdentifier.Trim();
        mapping.DisplayName = DisplayName.Trim();
        mapping.MappedRole = MappedRole.Trim();
        mapping.OrganizationId = Optional(OrganizationId);
        mapping.IsEnabled = IsEnabled;
        mapping.SourceTicketId = Optional(SourceTicketId) ?? Optional(TicketId);
        mapping.SourceSystem = Optional(SourceSystem);
        mapping.RequestedBy = Optional(RequestedBy);
        mapping.ApprovedBy = Optional(ApprovedBy);
        mapping.Reason = Optional(Reason);
    }

    internal static string? Optional(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>Partial update of a mapping (<c>PATCH api/v1/automation/security-groups/mappings/{id}</c>); null leaves a field unchanged.</summary>
public class SecurityGroupMappingPatchDto
{
    public string? DisplayName { get; set; }
    public string? MappedRole { get; set; }
    public bool? IsEnabled { get; set; }
    public string? SourceTicketId { get; set; }
    public string? TicketId { get; set; }
    public string? RequestedBy { get; set; }
    public string? ApprovedBy { get; set; }
    public string? Reason { get; set; }
}
