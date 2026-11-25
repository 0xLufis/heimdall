using System.Security.Claims;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The test host's stand-in for the dev builds' anonymous "Dev Administrator" (<c>DevAdministratorFallback</c>):
/// a build without <c>HEIMDALL_DEV</c> has none, so <see cref="CustomWebApplicationFactory"/> registers this one
/// there and the integration tests run unauthenticated requests as the same full-privilege principal.
/// </summary>
public sealed class TestHostAdministratorFallback : IAnonymousPrincipalFallback
{
    public const string UserId = "dev-admin-id";

    public Task<IReadOnlyList<Claim>?> ResolveAsync(bool ensureProfile, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<Claim>?>(new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, UserId),
            new(ClaimTypes.Email, "admin-dev@heimdall.local"),
            new(ClaimTypes.Name, "Dev Administrator"),
            new(ClaimTypes.Role, HeimdallRoles.Admin),
            new(ClaimTypes.Role, HeimdallRoles.SystemAdmin),
            new(ClaimTypes.Role, HeimdallRoles.Technician),
            new(ClaimTypes.Role, HeimdallRoles.Engineer),
            new(ClaimTypes.Role, HeimdallRoles.LeadEngineer),
            new(ClaimTypes.Role, HeimdallRoles.ControlsEngineer),
            new(TenantScopeMiddleware.OrgClaimType, "Heimdall Root")
        });
}
