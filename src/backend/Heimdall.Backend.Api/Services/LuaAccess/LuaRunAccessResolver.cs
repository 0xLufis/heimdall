using System.Security.Claims;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Services.LuaAccess;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services.LuaAccess;

/// <summary>What a run is limited to besides its identity: a schedule's declared targets.</summary>
public sealed record LuaRunOptions(string? RunAsUserId = null, IReadOnlyList<string>? TargetStationIds = null, IReadOnlyList<string>? TargetMachineGroupIds = null);

/// <summary>
/// The outcome of resolving a script's run-as user when a run starts.
/// <paramref name="Legacy"/>: the script has no run-as user (saved before identities existed, or by a caller without
/// an account) and keeps the restricted behaviour. <paramref name="Refusal"/>: the run must not start.
/// </summary>
public sealed record LuaRunAdmission(bool Legacy, string? Refusal, LuaRunIdentity? Identity, IReadOnlyList<string> GrantedRights, string? RunAsName)
{
    public static LuaRunAdmission LegacyRun { get; } = new(true, null, null, Array.Empty<string>(), null);
    public static LuaRunAdmission Refuse(string reason, string? runAsName) => new(false, reason, null, Array.Empty<string>(), runAsName);
}

public interface ILuaRunAccessResolver
{
    /// <summary>The user as they are now (role, policies, organisations); null when the account does not exist. <c>Suspended</c> for a banned account.</summary>
    Task<(LuaRunIdentity? Identity, bool Suspended)> ResolveUserAsync(AppDbContext db, string userId, CancellationToken cancellationToken = default);

    /// <summary>The identity of an authenticated caller, from its claims (ad-hoc runs: the caller's own rights).</summary>
    Task<LuaRunIdentity> ResolveCallerAsync(ClaimsPrincipal caller, CancellationToken cancellationToken = default);

    /// <summary>Resolves <paramref name="runAsUserId"/> (default: the script's run-as user) and the script's grants in force.</summary>
    Task<LuaRunAdmission> AdmitAsync(AppDbContext db, LuaScriptRecord script, string? runAsUserId = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// Resolves run-as users against the live user directory and the authorization policies of Program.cs (one source
/// of truth for "who may do this"): the same principal the session handler builds is evaluated by
/// <see cref="IAuthorizationService"/>.
/// </summary>
public sealed class LuaRunAccessResolver : ILuaRunAccessResolver
{
    /// <summary>Policies a run-as identity is evaluated against.</summary>
    public static readonly string[] EvaluatedPolicies =
    {
        AuthorizationPolicies.SystemAdministration, AuthorizationPolicies.PlantWideAccess, AuthorizationPolicies.RemoteExecution,
        AuthorizationPolicies.EngineeringAdministration, AuthorizationPolicies.EndpointConfigManagement,
        AuthorizationPolicies.MaintenanceOperations, AuthorizationPolicies.DelegationManagement, AuthorizationPolicies.OrganizationManagement
    };

    private readonly IAuthorizationService _authorization;
    private readonly TimeProvider _clock;

    public LuaRunAccessResolver(IAuthorizationService authorization, TimeProvider? clock = null)
    {
        _authorization = authorization;
        _clock = clock ?? TimeProvider.System;
    }

    public async Task<(LuaRunIdentity? Identity, bool Suspended)> ResolveUserAsync(AppDbContext db, string userId, CancellationToken cancellationToken = default)
    {
        // The system user is not an account: its rights are fixed in code, and a directory row with its id is never read.
        if (LuaSystemUser.Is(userId)) return (LuaAccessRules.SystemIdentity, false);
        var user = await db.AuthUsers.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);
        if (user == null) return (null, false);
        var organizations = await db.AuthMembers.AsNoTracking().Where(m => m.UserId == userId).Select(m => m.OrganizationId).ToListAsync(cancellationToken);

        // The claims BetterAuthHandler issues for a session of this user (without an active organisation).
        var role = string.IsNullOrWhiteSpace(user.Role) ? HeimdallRoles.User : user.Role!;
        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, user.Id),
            new(ClaimTypes.Email, user.Email ?? string.Empty),
            new(ClaimTypes.Name, user.Name ?? string.Empty),
            new(ClaimTypes.Role, role)
        };
        claims.AddRange((user.Permissions ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant()).Distinct().Select(p => new Claim(HeimdallClaimTypes.Permission, p)));
        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, "LuaRunAs"));

        var identity = new LuaRunIdentity
        {
            UserId = user.Id,
            UserName = string.IsNullOrWhiteSpace(user.Name) ? user.Email ?? user.Id : user.Name,
            Role = role,
            Policies = await PoliciesOfAsync(principal),
            OrganizationIds = new HashSet<string>(organizations, StringComparer.Ordinal)
        };
        return (identity, user.Banned == true);
    }

    public async Task<LuaRunIdentity> ResolveCallerAsync(ClaimsPrincipal caller, CancellationToken cancellationToken = default)
    {
        var organization = caller.FindFirstValue(TenantScopeMiddleware.OrgClaimType);
        return new LuaRunIdentity
        {
            UserId = caller.FindFirstValue(ClaimTypes.NameIdentifier) ?? string.Empty,
            UserName = caller.Identity?.Name ?? caller.FindFirstValue(ClaimTypes.NameIdentifier) ?? "caller",
            Role = caller.FindFirstValue(ClaimTypes.Role) ?? HeimdallRoles.User,
            Policies = await PoliciesOfAsync(caller),
            OrganizationIds = string.IsNullOrWhiteSpace(organization) ? new HashSet<string>() : new HashSet<string>(StringComparer.Ordinal) { organization }
        };
    }

    private async Task<HashSet<string>> PoliciesOfAsync(ClaimsPrincipal principal)
    {
        var held = new HashSet<string>(StringComparer.Ordinal);
        foreach (var policy in EvaluatedPolicies)
        {
            if ((await _authorization.AuthorizeAsync(principal, policy)).Succeeded) held.Add(policy);
        }
        return held;
    }

    public async Task<LuaRunAdmission> AdmitAsync(AppDbContext db, LuaScriptRecord script, string? runAsUserId = null, CancellationToken cancellationToken = default)
    {
        var userId = string.IsNullOrWhiteSpace(runAsUserId) ? script.RunAsUserId : runAsUserId;
        if (string.IsNullOrWhiteSpace(userId)) return LuaRunAdmission.LegacyRun;
        var knownName = userId == script.RunAsUserId ? script.RunAsUserName : null;

        var (identity, suspended) = await ResolveUserAsync(db, userId, cancellationToken);
        if (identity == null) return LuaRunAdmission.Refuse($"run-as user '{knownName ?? userId}' no longer exists", knownName);
        if (suspended) return LuaRunAdmission.Refuse($"run-as user '{identity.UserName}' is suspended", identity.UserName);
        if (LuaAccessRules.RunRefusal(identity, script.OrganizationId) is { } refusal) return LuaRunAdmission.Refuse(refusal, identity.UserName);

        var hash = LuaAccessRights.SourceHash(script.Code);
        var now = _clock.GetUtcNow();
        var approved = await db.LuaAccessRequests.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.ScriptId == script.Id && r.Status == LuaAccessRequestStatus.Approved)
            .ToListAsync(cancellationToken);
        var rights = approved.Where(r => r.IsInForce(hash, now)).Select(r => r.Right).Distinct().ToList();
        return new LuaRunAdmission(false, null, identity, rights, identity.UserName);
    }
}
