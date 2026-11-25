using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services.Pki;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Security;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Trust bundle distribution (signed SET_MASTER_POLICY with only TrustedCaCertificatesPem), trust-store deletion and
/// the revoking user.
/// </summary>
public class TrustBundleDistributionTests
{
    private static HttpContext WithScope(string? scope)
    {
        var http = new DefaultHttpContext { User = TestSupport.Caller(scope, "u-it", HeimdallRoles.ItAdmin) };
        http.Items[TenantScopeMiddleware.ScopeItemKey] = scope ?? TenantScopeMiddleware.UnscopedCacheScope;
        return http;
    }

    private static (CertificateManagementController Controller, PkiService Pki) Controller(TestDbContextFactory factory, string? scope, ICommandSigner? signer)
    {
        var pki = new PkiService(factory, NullLogger<PkiService>.Instance);
        var distributor = new TrustBundleDistributor(factory, pki, NullLogger<TrustBundleDistributor>.Instance, signer);
        var controller = new CertificateManagementController(factory, NullLogger<CertificateManagementController>.Instance, pki, null, distributor)
        {
            ControllerContext = new ControllerContext { HttpContext = WithScope(scope) }
        };
        return (controller, pki);
    }

    private static async Task<TestDbContextFactory> FactoryWithPcsAsync()
    {
        var factory = TestSupport.NewFactory("trust-bundle");
        await using var db = factory.CreateDbContext();
        db.ClientPcs.AddRange(
            new ClientPc { Id = Guid.NewGuid(), Hostname = "A1", MacAddress = "02:00:00:00:00:A1", MachineIdentifier = "m-a1", OrganizationId = "org-a" },
            new ClientPc { Id = Guid.NewGuid(), Hostname = "A2", MacAddress = "02:00:00:00:00:A2", MachineIdentifier = "", OrganizationId = "org-a" },
            new ClientPc { Id = Guid.NewGuid(), Hostname = "B1", MacAddress = "02:00:00:00:00:B1", MachineIdentifier = "m-b1", OrganizationId = "org-b" });
        await db.SaveChangesAsync();
        return factory;
    }

    [Fact]
    public async Task TrustStoreChanges_QueueOneSignedBundleCommandPerAgent_ReplacingUndeliveredOnes()
    {
        var factory = await FactoryWithPcsAsync();
        using var signer = new CommandSigner(privateKeyPem: null, allowTemporaryKey: true);
        var (controller, pki) = Controller(factory, null, signer);

        Assert.IsType<OkObjectResult>(await controller.CreateSelfSignedRoot(null));
        Assert.IsType<OkObjectResult>(await controller.CreateSelfSignedRoot(null));

        await using var db = factory.CreateDbContext();
        var commands = await db.QueuedAgentCommands.ToListAsync();
        // Two agents with a machine identifier (both organizations: the trust store is global); the second change replaced the first.
        Assert.Equal(2, commands.Count);
        Assert.All(commands, c =>
        {
            Assert.Equal("SET_MASTER_POLICY", c.Type);
            Assert.NotNull(c.EnvelopeSignature);
            var payload = JsonDocument.Parse(c.Payload).RootElement;
            Assert.Equal(new[] { "TrustedCaCertificatesPem" }, payload.EnumerateObject().Select(p => p.Name));
        });
        var bundle = await pki.GetTrustBundlePemAsync();
        Assert.Equal(bundle, JsonDocument.Parse(commands[0].Payload).RootElement.GetProperty("TrustedCaCertificatesPem").GetString());
        Assert.Equal(2, bundle.Split("BEGIN CERTIFICATE").Length - 1);
    }

    [Fact]
    public async Task Push_IsScopedLikeTheMasterPolicyPush_AndNeedsASigner()
    {
        var factory = await FactoryWithPcsAsync();
        using var signer = new CommandSigner(privateKeyPem: null, allowTemporaryKey: true);

        Assert.Equal(StatusCodes.Status503ServiceUnavailable,
            Assert.IsType<ObjectResult>(await Controller(factory, "org-a", null).Controller.PushTrustBundle()).StatusCode);

        var tenant = Controller(factory, "org-a", signer).Controller;
        Assert.IsType<ConflictObjectResult>(await tenant.PushTrustBundle());
        await new PkiService(factory, NullLogger<PkiService>.Instance).EnsureHeimdallCaAsync("test");
        var result = Assert.IsType<TrustBundlePushResult>(Assert.IsType<OkObjectResult>(await tenant.PushTrustBundle()).Value);
        Assert.Equal((1, 1, "org-a"), (result.DispatchedCount, result.SkippedCount, result.OrganizationId));
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(
            await tenant.PushTrustBundle(new TrustBundlePushRequest { AllOrganizations = true })).StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(
            await tenant.PushTrustBundle(new TrustBundlePushRequest { OrganizationId = "org-b" })).StatusCode);

        var platform = Controller(factory, null, signer).Controller;
        Assert.IsType<BadRequestObjectResult>(await platform.PushTrustBundle());
        var everyone = Assert.IsType<TrustBundlePushResult>(Assert.IsType<OkObjectResult>(
            await platform.PushTrustBundle(new TrustBundlePushRequest { AllOrganizations = true })).Value);
        Assert.Equal(2, everyone.DispatchedCount);
        Assert.Equal(1, everyone.ReplacedCount);
    }

    [Fact]
    public async Task Revoke_RecordsWhoRevoked_AndKeepsTheFirstRevocation()
    {
        var factory = TestSupport.NewFactory("revoked-by");
        var cert = new ClientCertificateRecord { CommonName = "PC-R", Thumbprint = "R", OrganizationId = "org-a" };
        await using (var db = factory.CreateDbContext())
        {
            db.ClientCertificates.Add(cert);
            await db.SaveChangesAsync();
        }
        var controller = Controller(factory, "org-a", null).Controller;
        Assert.IsType<OkObjectResult>(await controller.RevokeCertificate(cert.Id, new RevokeCertificateRequest { Reason = "KeyCompromise" }));

        var other = Controller(factory, "org-a", null).Controller;
        other.ControllerContext.HttpContext.User = TestSupport.Caller("org-a", "someone-else", HeimdallRoles.ItAdmin);
        Assert.IsType<OkObjectResult>(await other.RevokeCertificate(cert.Id, new RevokeCertificateRequest { Reason = "Superseded" }));

        await using var check = factory.CreateDbContext();
        var stored = await check.ClientCertificates.SingleAsync();
        Assert.Equal(("u-it", "Superseded"), (stored.RevokedBy, stored.RevocationReason));
    }
}
