namespace Heimdall.Backend.Api.Security;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using Heimdall.Contracts.Security;

/// <summary>
/// Who may dedicate whom through a technician rule (plant governance, formerly enforced only by the web app's
/// BFF in <c>validateDedicationGovernance</c>):
/// <list type="bullet">
/// <item>engineers, technicians and every role below them dedicate themselves only;</item>
/// <item>shift leaders dedicate technicians to machines and groups / lines, never to a technology;</item>
/// <item>group leaders and lead engineers dedicate anyone but plant management and administrators;</item>
/// <item>administrators, the plant director and the managers dedicate anyone to anything.</item>
/// </list>
/// The caller comes from its claims (a caller with several roles gets the widest tier); the dedicated people's
/// roles come from their <c>auth.user</c> rows.
/// </summary>
public static class DedicationGovernance
{
    /// <summary>What a caller may dedicate, from narrowest to widest.</summary>
    public enum Tier
    {
        /// <summary>Only the caller itself (engineers, technicians, operators, users, any role not listed below).</summary>
        SelfOnly,
        /// <summary>Technicians, to machines and groups / lines.</summary>
        ShiftLeader,
        /// <summary>Anyone but plant management and administrators, to any scope.</summary>
        GroupLeader,
        /// <summary>Anyone to any scope.</summary>
        Full
    }

    /// <summary>Roles with full dedication authority: the platform administrators, the plant director and the managers.</summary>
    public static readonly IReadOnlySet<string> FullAuthorityRoles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin, HeimdallRoles.PlantDirector,
        HeimdallRoles.Manager, HeimdallRoles.EngineeringAdmin, HeimdallRoles.PlantEngineeringManager,
        HeimdallRoles.SeniorEngineeringManager
    };

    private static readonly HashSet<string> GroupLeaderRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        HeimdallRoles.GroupLeader, HeimdallRoles.LeadEngineer
    };

    /// <summary>The widest tier among <paramref name="user"/>'s role claims; <see cref="Tier.SelfOnly"/> without one.</summary>
    public static Tier TierOf(ClaimsPrincipal user)
    {
        var roles = user.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList();
        if (roles.Any(FullAuthorityRoles.Contains)) return Tier.Full;
        if (roles.Any(GroupLeaderRoles.Contains)) return Tier.GroupLeader;
        if (roles.Any(r => string.Equals(r, HeimdallRoles.ShiftLeader, StringComparison.OrdinalIgnoreCase))) return Tier.ShiftLeader;
        return Tier.SelfOnly;
    }

    /// <summary>
    /// True when <paramref name="scopeType"/> is a technology scope, read like the web app's <c>normalizeScopeType</c>
    /// (anything containing "tech").
    /// </summary>
    public static bool IsTechnologyScope(string? scopeType) =>
        (scopeType ?? string.Empty).Contains("tech", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Checks one dedication. <paramref name="dedicated"/> are the people the rule dedicates (the technician and
    /// the backup) with their stored role (null when the account has none).
    /// </summary>
    /// <returns>Null when allowed, else the reason for the refusal (to be answered 403).</returns>
    public static string? Check(Tier tier, string? callerId, string? scopeType, IReadOnlyList<(string Id, string? Role)> dedicated)
    {
        switch (tier)
        {
            case Tier.Full:
                return null;
            case Tier.GroupLeader:
                return dedicated.Any(d => d.Role != null && FullAuthorityRoles.Contains(d.Role))
                    ? "Governance violation: group leaders cannot dedicate plant management or administrators."
                    : null;
            case Tier.ShiftLeader:
                if (IsTechnologyScope(scopeType))
                {
                    return "Governance violation: shift leaders can only dedicate technicians to stations and lines, not technology-wide engineering domains.";
                }
                // Fail closed: an account without a role is not known to be a technician.
                return dedicated.Any(d => !string.Equals(d.Role, HeimdallRoles.Technician, StringComparison.OrdinalIgnoreCase))
                    ? "Governance violation: shift leaders can only dedicate shift technicians."
                    : null;
            default:
                return string.IsNullOrEmpty(callerId) || dedicated.Any(d => !string.Equals(d.Id, callerId, StringComparison.Ordinal))
                    ? "Governance violation: engineers and technicians can only dedicate themselves."
                    : null;
        }
    }
}
