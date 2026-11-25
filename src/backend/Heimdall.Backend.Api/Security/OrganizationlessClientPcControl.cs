using System.Security.Claims;
using Heimdall.Contracts.Security;
using Microsoft.AspNetCore.Authorization;

namespace Heimdall.Backend.Api.Security;

/// <summary>
/// Who may control a client PC without an organisation (an auto-registered, unassigned device that may belong to any
/// organisation): only <c>SystemAdministration</c>. Controlling means opening a remote session to it (the VNC endpoint
/// <c>GET api/v1/ClientPc/{id}/remote-access</c> that the dashboard and the BFF's remote-desktop gateway read as the
/// caller) and queuing any agent command for it (<c>AgentCommand</c>, plugin pushes, diagnostic snapshots). Tenants are
/// refused, and so are platform-wide roles without system administration (the plant director). Reading the shared row
/// stays as it is. SECURITY_AND_COMPLIANCE.md section 9.1a.
/// </summary>
public static class OrganizationlessClientPcControl
{
    /// <summary>The refusal callers read (403).</summary>
    public const string RefusalMessage =
        "Only system administrators open remote sessions to, or run commands on, a client PC without an organisation. Assign it to an organisation first.";

    /// <summary>
    /// True when <paramref name="user"/> may control a PC of <paramref name="organizationId"/>: always for a PC with an
    /// organisation (the tenant rules apply as before), only with <c>SystemAdministration</c> for one without. Without an
    /// authorization service the platform administration roles decide; without a user, nobody may.
    /// </summary>
    public static async Task<bool> MayControlAsync(ClaimsPrincipal? user, IAuthorizationService? authorization, string? organizationId)
    {
        if (!string.IsNullOrEmpty(organizationId)) return true;
        if (user?.Identity?.IsAuthenticated != true) return false;
        if (authorization != null) return (await authorization.AuthorizeAsync(user, AuthorizationPolicies.SystemAdministration)).Succeeded;
        return HeimdallRoles.PlatformAdministration.Any(user.IsInRole);
    }
}
