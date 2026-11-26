using System.Text.Json;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Security;

/// <summary>Validation and audit shared by the session and the automation write paths of security group mappings.</summary>
public static class SecurityGroupMappingRules
{
    /// <summary>Audit log entity type of mapping changes.</summary>
    public const string AuditEntityType = nameof(SecurityGroupMapping);

    /// <summary>
    /// Roles only a platform administrator may map a directory group to: the platform-wide roles and the IT and
    /// engineering administration roles (rank 1 and above in the web app's <c>roleRank</c>). A tenant IT administrator
    /// or an organisation's automation key maps groups to roles below its own rank only, as user administration grants
    /// roles only below the granter's rank (review r9 C-1).
    /// </summary>
    public static readonly IReadOnlySet<string> PlatformOnlyRoles = new HashSet<string>(StringComparer.Ordinal)
    {
        HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin, HeimdallRoles.PlantDirector,
        HeimdallRoles.ItAdmin, HeimdallRoles.ItSiteAdmin,
        HeimdallRoles.EngineeringAdmin, HeimdallRoles.PlantEngineeringManager, HeimdallRoles.SeniorEngineeringManager
    };

    /// <summary>
    /// Null when <paramref name="mapping"/> may be stored, otherwise the reason. A mapping needs a group
    /// identifier, a display name and a known role; a role that grants platform administration needs
    /// <paramref name="mayGrantPlatformAdministration"/> (platform administrators only - never an automation key or a
    /// tenant IT administrator, who would otherwise escalate a directory group above themselves), and any other role of
    /// <see cref="PlatformOnlyRoles"/> needs <paramref name="mayGrantAdministration"/> (platform administrators and
    /// platform automation keys; default: the same as <paramref name="mayGrantPlatformAdministration"/>).
    /// </summary>
    public static string? Validate(SecurityGroupMapping mapping, bool mayGrantPlatformAdministration, bool? mayGrantAdministration = null)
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
        if (!(mayGrantAdministration ?? mayGrantPlatformAdministration) && PlatformOnlyRoles.Contains(mapping.MappedRole))
        {
            return $"Only platform administrators can map a group to '{mapping.MappedRole}': an organisation maps groups to roles below IT and engineering administration.";
        }
        return null;
    }

    /// <summary>
    /// Null when organisation <paramref name="organizationId"/> may map <paramref name="groupIdentifier"/>, else the refusal
    /// (answered 403). Directory groups cannot be attributed to an organisation: every organisation signs in through the same
    /// directory tenant, so any member can read any group's object id (security review r10 A3-7: tenant A mapped tenant B's
    /// group, and B's new sign-ins became members of A). An organisation therefore only manages groups it already maps
    /// (compared case-insensitively, same identity provider); the first mapping of a group for an organisation is made by a
    /// platform administrator or a platform automation key. <paramref name="exceptMappingId"/> is the mapping being changed.
    /// </summary>
    public static async Task<string?> RefuseUnownedGroupAsync(AppDbContext db, string organizationId, string identityProvider,
        string groupIdentifier, Guid? exceptMappingId, CancellationToken cancellationToken = default)
    {
        var group = groupIdentifier.Trim().ToLowerInvariant();
        var provider = identityProvider.Trim().ToLowerInvariant();
        var owned = await db.SecurityGroupMappings.AsNoTracking()
            .Where(m => m.OrganizationId == organizationId && (exceptMappingId == null || m.Id != exceptMappingId))
            .AnyAsync(m => m.GroupIdentifier.ToLower() == group && m.IdentityProvider.ToLower() == provider, cancellationToken);
        return owned
            ? null
            : $"Directory group '{groupIdentifier.Trim()}' is not mapped for your organisation yet. Directory groups cannot be attributed to an organisation, so a platform administrator maps a group for an organisation first; the organisation then manages its mappings of that group.";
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
