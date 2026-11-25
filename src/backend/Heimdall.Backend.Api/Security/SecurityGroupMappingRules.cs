using System.Text.Json;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Entities;

namespace Heimdall.Backend.Api.Security;

/// <summary>Validation and audit shared by the session and the automation write paths of security group mappings.</summary>
public static class SecurityGroupMappingRules
{
    /// <summary>Audit log entity type of mapping changes.</summary>
    public const string AuditEntityType = nameof(SecurityGroupMapping);

    /// <summary>
    /// Null when <paramref name="mapping"/> may be stored, otherwise the reason. A mapping needs a group
    /// identifier, a display name and a known role; a role that grants platform administration needs
    /// <paramref name="mayGrantPlatformAdministration"/> (platform administrators only - never an
    /// automation key or a tenant IT administrator, who would otherwise escalate a directory group above themselves).
    /// </summary>
    public static string? Validate(SecurityGroupMapping mapping, bool mayGrantPlatformAdministration)
    {
        if (string.IsNullOrWhiteSpace(mapping.GroupIdentifier) || string.IsNullOrWhiteSpace(mapping.DisplayName)
            || string.IsNullOrWhiteSpace(mapping.MappedRole))
        {
            return "groupIdentifier, displayName and mappedRole are required.";
        }
        if (!HeimdallRoles.All.Contains(mapping.MappedRole))
        {
            return $"Unknown role '{mapping.MappedRole}'.";
        }
        if (!mayGrantPlatformAdministration && HeimdallRoles.PlantWideAccess.Contains(mapping.MappedRole))
        {
            return $"Only platform administrators can map a group to '{mapping.MappedRole}'.";
        }
        return null;
    }

    /// <summary>Audit record of a mapping change (the mapping's provenance is part of the new values).</summary>
    public static AuditLog Audit(string action, SecurityGroupMapping mapping, string actorId, string? actorName, object? oldValues = null) => new()
    {
        UserId = actorId,
        UserName = actorName,
        Action = action,
        EntityType = AuditEntityType,
        EntityId = mapping.Id.ToString(),
        OldValuesJson = oldValues == null ? null : JsonSerializer.Serialize(oldValues),
        NewValuesJson = JsonSerializer.Serialize(Snapshot(mapping)),
        OrganizationId = mapping.OrganizationId,
        Timestamp = DateTimeOffset.UtcNow
    };

    /// <summary>The audited fields of a mapping.</summary>
    public static object Snapshot(SecurityGroupMapping m) => new
    {
        m.IdentityProvider,
        m.GroupIdentifier,
        m.DisplayName,
        m.MappedRole,
        m.OrganizationId,
        m.IsEnabled,
        m.SourceTicketId,
        m.SourceSystem,
        m.RequestedBy,
        m.ApprovedBy,
        m.Reason
    };
}
