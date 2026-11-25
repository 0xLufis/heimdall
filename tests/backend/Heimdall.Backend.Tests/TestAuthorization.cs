using Heimdall.Contracts.Security;
using Microsoft.AspNetCore.Authorization;

namespace Heimdall.Backend.Tests;

/// <summary>The two scope policies of Program.cs, for tests that build their own authorization service.</summary>
internal static class TestAuthorization
{
    /// <summary>
    /// Registers <see cref="AuthorizationPolicies.SystemAdministration"/> (platform administrators) and
    /// <see cref="AuthorizationPolicies.PlantWideAccess"/> (platform administrators and the plant director).
    /// </summary>
    public static void AddPlantScopePolicies(this AuthorizationOptions options)
    {
        options.AddPolicy(AuthorizationPolicies.SystemAdministration, p => p.RequireRole(HeimdallRoles.PlatformAdministration));
        options.AddPolicy(AuthorizationPolicies.PlantWideAccess, p => p.RequireRole(HeimdallRoles.PlantWideAccess));
    }
}
