using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Contexts from <c>IDbContextFactory</c> are outside <see cref="TenantScopeMiddleware"/>; request code that
/// uses one must apply the request's scope (<see cref="TenantScopedDbContextFactoryExtensions"/>).
/// </summary>
public class TenantScopedFactoryContextTests
{
    private static HttpContext WithScope(string? scope)
    {
        var http = new DefaultHttpContext { User = TestSupport.Caller(scope, "u-it", Heimdall.Contracts.Security.HeimdallRoles.ItAdmin) };
        http.Items[TenantScopeMiddleware.ScopeItemKey] = scope ?? TenantScopeMiddleware.UnscopedCacheScope;
        return http;
    }

    [Fact]
    public void RequestScope_MapsTheUnscopedMarkerAndAnonymousRequestsToNull()
    {
        Assert.Null(TenantScopeMiddleware.RequestScope(null));
        Assert.Null(TenantScopeMiddleware.RequestScope(new DefaultHttpContext()));
        Assert.Null(TenantScopeMiddleware.RequestScope(WithScope(null)));
        Assert.Equal("org-a", TenantScopeMiddleware.RequestScope(WithScope("org-a")));
    }

    [Fact]
    public async Task Certificates_OfAnotherOrganizationsClientPcs_AreNeitherListedNorRevocable()
    {
        var factory = TestSupport.NewFactory("certs");
        var own = new ClientPc { Id = Guid.NewGuid(), Hostname = "PC-A", MacAddress = "02:00:00:00:00:0A", MachineIdentifier = "m-a", OrganizationId = "org-a" };
        var foreign = new ClientPc { Id = Guid.NewGuid(), Hostname = "PC-B", MacAddress = "02:00:00:00:00:0B", MachineIdentifier = "m-b", OrganizationId = "org-b" };
        var ownCert = new ClientCertificateRecord { CommonName = "PC-A", Thumbprint = "A", ClientPcId = own.Id, OrganizationId = "org-a" };
        var foreignCert = new ClientCertificateRecord { CommonName = "PC-B", Thumbprint = "B", ClientPcId = foreign.Id, OrganizationId = "org-b" };
        var userCert = new ClientCertificateRecord { CommonName = "user@example.com", Thumbprint = "U", OrganizationId = "org-a" };
        await using (var db = factory.CreateDbContext())
        {
            db.ClientPcs.AddRange(own, foreign);
            db.ClientCertificates.AddRange(ownCert, foreignCert, userCert);
            await db.SaveChangesAsync();
        }

        CertificateManagementController Controller(string? scope) =>
            new(factory, NullLogger<CertificateManagementController>.Instance) { ControllerContext = new ControllerContext { HttpContext = WithScope(scope) } };

        var listed = (IEnumerable<ClientCertificateRecord>)Assert.IsType<OkObjectResult>(await Controller("org-a").GetAll()).Value!;
        Assert.Equal(new[] { "A", "U" }, listed.Select(c => c.Thumbprint).OrderBy(t => t));
        Assert.IsType<NotFoundResult>(await Controller("org-a").RevokeCertificate(foreignCert.Id));
        Assert.IsType<NotFoundObjectResult>(await Controller("org-a").GenerateCertificate(new GenerateCertRequest { CommonName = "x", ClientPcId = foreign.Id }));

        var all = (IEnumerable<ClientCertificateRecord>)Assert.IsType<OkObjectResult>(await Controller(null).GetAll()).Value!;
        Assert.Equal(3, all.Count());
        Assert.IsType<OkObjectResult>(await Controller(null).RevokeCertificate(foreignCert.Id));
    }
}
