using Heimdall.Shared.Entities;

namespace Heimdall.Backend.Api.Security;

/// <summary>Result of resolving directory group identifiers against the enabled security group mappings.</summary>
public sealed record SecurityGroupMappingEvaluation(
    int InputCount,
    IReadOnlyList<SecurityGroupMapping> MatchedMappings,
    IReadOnlyList<string> ResolvedRoles,
    IReadOnlyList<string> TargetOrganizations,
    string? ResolvedOrganizationId);

/// <summary>
/// Pre-flight evaluation of directory groups: the same matching <see cref="DynamicSecurityGroupClaimsTransformer"/>
/// applies at sign-in (enabled mappings, case-insensitive group identifier, first organization wins).
/// </summary>
public static class SecurityGroupMappingEvaluator
{
    public static SecurityGroupMappingEvaluation Evaluate(IEnumerable<SecurityGroupMapping> mappings, IEnumerable<string> groupIdentifiers)
    {
        var groups = groupIdentifiers
            .Where(g => !string.IsNullOrWhiteSpace(g))
            .Select(g => g.Trim())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var matches = mappings.Where(m => m.IsEnabled && groups.Contains(m.GroupIdentifier)).ToList();
        var organizations = matches
            .Select(m => m.OrganizationId)
            .OfType<string>()
            .Where(o => o.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return new SecurityGroupMappingEvaluation(
            groups.Count,
            matches,
            matches.Select(m => m.MappedRole).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            organizations,
            organizations.FirstOrDefault());
    }
}
