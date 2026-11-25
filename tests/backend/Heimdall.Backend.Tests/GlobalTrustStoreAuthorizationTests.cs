using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Contracts.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The trust store and the Heimdall CA are global: changing them changes trust for every tenant and pushes a
/// bundle to every tenant's agents. Writes therefore need a platform administrator in addition to
/// ItAdministration; a tenant IT administrator can read but not change them.
/// </summary>
public class GlobalTrustStoreAuthorizationTests : IClassFixture<CustomWebApplicationFactory>
{
    private static readonly string[] GlobalTrustWrites =
    {
        "root-ca/import", "root-ca/self-signed", "root-ca/subordinate/csr", "root-ca/subordinate/complete",
        "trust-store/import", "trust-store/{id:guid}/disable", "trust-store/{id:guid}/enable", "trust-store/{id:guid}",
    };

    private readonly CustomWebApplicationFactory _factory;
    public GlobalTrustStoreAuthorizationTests(CustomWebApplicationFactory factory) => _factory = factory;

    [Fact]
    public void EveryGlobalTrustWrite_RequiresSystemAdministration()
    {
        var actions = typeof(CertificateManagementController).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(m => (Method: m, Route: m.GetCustomAttributes<HttpMethodAttribute>().FirstOrDefault()?.Template))
            .Where(a => a.Route != null && GlobalTrustWrites.Contains(a.Route))
            .ToList();
        Assert.Equal(GlobalTrustWrites.Length, actions.Count);
        foreach (var (method, route) in actions)
        {
            Assert.Contains(method.GetCustomAttributes<AuthorizeAttribute>(),
                a => a.Policy == AuthorizationPolicies.SystemAdministration);
        }
    }

    [Theory]
    [InlineData(HeimdallRoles.ItAdmin, false)]
    [InlineData(HeimdallRoles.ItSiteAdmin, false)]
    [InlineData(HeimdallRoles.SystemAdmin, true)]
    public async Task TenantItAdmin_CannotChangeGlobalTrust(string role, bool allowed)
    {
        var auth = _factory.Services.GetRequiredService<IAuthorizationService>();
        var user = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Role, role) }, "test"));
        var it = await auth.AuthorizeAsync(user, AuthorizationPolicies.ItAdministration);
        var platform = await auth.AuthorizeAsync(user, AuthorizationPolicies.SystemAdministration);
        Assert.True(it.Succeeded);
        Assert.Equal(allowed, platform.Succeeded);
    }
}
