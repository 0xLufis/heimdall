using System.IO;
using App.Backend.Api.Controllers.V1;
using App.Backend.Api.Dtos;
using App.Backend.Api.Security;
using App.Backend.Api.Services.Pki;
using App.Contracts.Security;
using App.Contracts.Templates;
using App.Infrastructure.Services;
using App.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace App.Backend.Tests;

/// <summary>
/// Tenant boundaries of certificates (organization column), OU certificate rules, AD OU governance and host import,
/// and per-organization generic template codes.
/// </summary>
public class TenantCertificateAndDirectoryScopingTests
{
    private const string AoiOu = "OU=AOI-Vision,OU=VLAN20-Inspection,DC=factory,DC=corp";

    private static HttpContext WithScope(string? scope)
    {
        var http = new DefaultHttpContext { User = TestSupport.Caller(scope, "u-it", HeimdallRoles.ItAdmin) };
        http.Items[TenantScopeMiddleware.ScopeItemKey] = scope ?? TenantScopeMiddleware.UnscopedCacheScope;
        return http;
    }

    private static CertificateManagementController Certificates(TestDbContextFactory factory, string? scope) =>
        new(factory, NullLogger<CertificateManagementController>.Instance,
            new PkiService(factory, NullLogger<PkiService>.Instance)) { ControllerContext = new ControllerContext { HttpContext = WithScope(scope) } };

    private static ActiveDirectoryController Directory(TestDbContextFactory factory, string? scope) =>
        new(factory, NullLogger<ActiveDirectoryController>.Instance) { ControllerContext = new ControllerContext { HttpContext = WithScope(scope) } };

    [Fact]
    public async Task ServerCertificate_IsNeverIssuedThroughTheApi_WhateverTheKindsSpelling_AndOnlyThePlatformsCountersigns()
    {
        var factory = TestSupport.NewFactory("cert-server-kind");
        var pki = new PkiService(factory, NullLogger<PkiService>.Instance);
        foreach (var kind in new[] { "server", "server ", " Server", "SERVER\t" })
        {
            var request = new IssueCertificateRequest { Kind = kind, Hostname = "x", MachineIdentifier = "heimdall-server" };
            Assert.IsType<BadRequestObjectResult>(await Certificates(factory, "org-a").Issue(request));
            Assert.IsType<BadRequestObjectResult>(await Certificates(factory, null).Issue(request));
            // The service refuses it as well (callers other than the controller, e.g. the BFF proxy's body as is).
            await Assert.ThrowsAsync<ArgumentException>(() => pki.IssueAsync(request, "u-it", "org-a"));
        }
        // The countersigning profile cannot be borrowed by another kind either.
        await Assert.ThrowsAsync<ArgumentException>(() => pki.IssueAsync(
            new IssueCertificateRequest { Kind = "computer", Hostname = "x", ProfileName = " heimdall-server-signing " }, "u-it", "org-a"));
        await using (var db = factory.CreateDbContext())
        {
            Assert.Empty(await db.ClientCertificates.ToListAsync());
        }

        // A tenant-owned row with the server profile and a stored key (e.g. issued before this fix) is never picked as
        // the countersigning certificate; the platform's own is created instead.
        await using (var db = factory.CreateDbContext())
        {
            // A tenant's computer certificate names one of its own client PCs (review sweep-08).
            db.ClientPcs.Add(new ClientPc { Id = Guid.NewGuid(), Name = "tenant-box", Hostname = "tenant-box", OrganizationId = "org-a", MacAddress = "02:00:00:00:0A:01" });
            await db.SaveChangesAsync();
        }
        var foreign = await pki.IssueAsync(new IssueCertificateRequest { Kind = "computer", Hostname = "tenant-box" }, "u-it", "org-a");
        await using (var db = factory.CreateDbContext())
        {
            var row = await db.ClientCertificates.SingleAsync(c => c.Id == foreign.Record.Id);
            row.ProfileName = PkiService.ServerSigningProfile;
            row.PrivateKeyPem = "-----BEGIN PRIVATE KEY-----\nMIIB\n-----END PRIVATE KEY-----";
            await db.SaveChangesAsync();
        }
        using var server = await pki.GetOrCreateServerSigningCertificateAsync();
        Assert.NotEqual(foreign.Record.Thumbprint, server.Thumbprint);
        Assert.Contains("urn:heimdall:machine:heimdall-server", CertificateIdentity.FromCertificate(server).Uris);
    }

    [Fact]
    public async Task IssuedCertificates_CarryTheClientPcsOrTheIssuersOrganization_AndStayWithinIt()
    {
        var factory = TestSupport.NewFactory("cert-org");
        var pcB = new ClientPc { Id = Guid.NewGuid(), Hostname = "PC-B", MacAddress = "02:00:00:00:00:0B", MachineIdentifier = "m-b", OrganizationId = "org-b" };
        await using (var db = factory.CreateDbContext())
        {
            db.ClientPcs.Add(pcB);
            await db.SaveChangesAsync();
        }

        // A user certificate issued by a tenant belongs to the tenant; one for a client PC to the PC's organization,
        // even when a platform administrator issues it.
        var userCert = Assert.IsType<IssuedCertificate>(Assert.IsType<OkObjectResult>(await Certificates(factory, "org-a").Issue(
            new IssueCertificateRequest { Kind = "user", UserPrincipalName = "jane@a.example" })).Value).Record;
        var pcCert = Assert.IsType<IssuedCertificate>(Assert.IsType<OkObjectResult>(await Certificates(factory, null).Issue(
            new IssueCertificateRequest { Kind = "computer", Hostname = "PC-B", ClientPcId = pcB.Id })).Value).Record;
        var platformCert = Assert.IsType<IssuedCertificate>(Assert.IsType<OkObjectResult>(await Certificates(factory, null).Issue(
            new IssueCertificateRequest { Kind = "user", UserPrincipalName = "root@platform.example" })).Value).Record;
        Assert.Equal("org-a", userCert.OrganizationId);
        Assert.Equal("org-b", pcCert.OrganizationId);
        Assert.Null(platformCert.OrganizationId);

        async Task<string[]> Listed(string? scope) =>
            ((IEnumerable<ClientCertificateRecord>)Assert.IsType<OkObjectResult>(await Certificates(factory, scope).GetAll()).Value!)
                .Select(c => c.CommonName).OrderBy(n => n).ToArray();

        Assert.Equal(new[] { "jane@a.example" }, await Listed("org-a"));
        Assert.Equal(new[] { "PC-B" }, await Listed("org-b"));
        Assert.Equal(3, (await Listed(null)).Length);

        // Neither a user certificate of another tenant nor a platform certificate can be revoked by a tenant.
        Assert.IsType<NotFoundResult>(await Certificates(factory, "org-b").RevokeCertificate(userCert.Id));
        Assert.IsType<NotFoundResult>(await Certificates(factory, "org-a").RevokeCertificate(platformCert.Id));
        Assert.IsType<OkObjectResult>(await Certificates(factory, "org-a").RevokeCertificate(userCert.Id));

        // Without an active organization nothing is issued (the certificate would belong to nobody).
        var denied = Assert.IsType<ObjectResult>(await Certificates(factory, TenantScopeMiddleware.NoOrganizationSentinel).Issue(
            new IssueCertificateRequest { Kind = "user", UserPrincipalName = "nobody@example" }));
        Assert.Equal(StatusCodes.Status403Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task OuCertificateRules_TenantsSeeGlobalAndOwn_AndChangeOnlyTheirOwn()
    {
        var factory = TestSupport.NewFactory("ou-rules");
        var seeded = (List<OuCertificateRule>)Assert.IsType<OkObjectResult>(await Certificates(factory, "org-a").GetOuRules()).Value!;
        Assert.NotEmpty(seeded);
        Assert.All(seeded, r => Assert.Null(r.OrganizationId));

        var global = seeded[0];
        var forbidden = Assert.IsType<ObjectResult>(await Certificates(factory, "org-a").SaveOuRule(new SaveOuRuleDto { Id = global.Id, OuPath = global.OuPath, ProfileName = "Hijacked" }));
        Assert.Equal(StatusCodes.Status403Forbidden, forbidden.StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await Certificates(factory, "org-a").DeleteOuRule(global.Id)).StatusCode);

        var own = Assert.IsType<OuCertificateRule>(Assert.IsType<OkObjectResult>(await Certificates(factory, "org-a").SaveOuRule(
            new SaveOuRuleDto { OuPath = "OU=Line7,DC=factory,DC=corp", ProfileName = "Org-A-Profile" })).Value);
        Assert.Equal("org-a", own.OrganizationId);

        var seenByB = (List<OuCertificateRule>)Assert.IsType<OkObjectResult>(await Certificates(factory, "org-b").GetOuRules()).Value!;
        Assert.DoesNotContain(seenByB, r => r.Id == own.Id);
        Assert.Equal(seeded.Count, seenByB.Count);
        Assert.IsType<NotFoundResult>(await Certificates(factory, "org-b").DeleteOuRule(own.Id));

        // Platform administrators change global rules.
        Assert.IsType<OkObjectResult>(await Certificates(factory, null).SaveOuRule(new SaveOuRuleDto { Id = global.Id, OuPath = global.OuPath, ProfileName = "Renamed" }));
    }

    [Fact]
    public async Task OuCertificateRules_SavingTheSameOuAgain_UpdatesInsteadOfDuplicating()
    {
        var factory = TestSupport.NewFactory("ou-rules-upsert");
        var first = Assert.IsType<OuCertificateRule>(Assert.IsType<OkObjectResult>(await Certificates(factory, "org-a").SaveOuRule(
            new SaveOuRuleDto { OuPath = "OU=Milling,DC=factory,DC=corp", ProfileName = "Milling-v1" })).Value);
        var second = Assert.IsType<OuCertificateRule>(Assert.IsType<OkObjectResult>(await Certificates(factory, "org-a").SaveOuRule(
            new SaveOuRuleDto { OuPath = " ou=milling,dc=factory,dc=corp ", ProfileName = "Milling-v2" })).Value);

        Assert.Equal(first.Id, second.Id);
        Assert.Equal("Milling-v2", second.ProfileName);
        var rules = (List<OuCertificateRule>)Assert.IsType<OkObjectResult>(await Certificates(factory, "org-a").GetOuRules()).Value!;
        Assert.Single(rules, r => r.OrganizationId == "org-a");

        // Another organization's rule for the same OU is its own row.
        var other = Assert.IsType<OuCertificateRule>(Assert.IsType<OkObjectResult>(await Certificates(factory, "org-b").SaveOuRule(
            new SaveOuRuleDto { OuPath = "OU=Milling,DC=factory,DC=corp", ProfileName = "Org-B" })).Value);
        Assert.NotEqual(first.Id, other.Id);
    }

#if HEIMDALL_DEV
    // The simulated directory (discovery from the plant dataset) exists in dev builds only.
    [Fact]
    public void PlantDatasetFixture_IsFoundFromTheProjectDirectory()
    {
        // dotnet watch runs the backend with src/backend/App.Backend.Api as working directory.
        var repoRoot = new DirectoryInfo(AppContext.BaseDirectory);
        while (repoRoot != null && !File.Exists(Path.Combine(repoRoot.FullName, "fixtures", "enterprise_plant_dataset.json")))
            repoRoot = repoRoot.Parent;
        if (repoRoot == null) return; // build output outside the repository (artifacts path): nothing to find

        var previous = System.IO.Directory.GetCurrentDirectory();
        try
        {
            System.IO.Directory.SetCurrentDirectory(Path.Combine(repoRoot.FullName, "src", "backend", "App.Backend.Api"));
            Assert.Contains(App.Backend.Api.Controllers.V1.ActiveDirectoryController.PlantDatasetCandidatePaths(), File.Exists);
        }
        finally
        {
            System.IO.Directory.SetCurrentDirectory(previous);
        }
    }

    [Fact]
    public async Task ActiveDirectory_DiscoveryAndImport_SeeOnlyTheCallersClientPcs()
    {
        var factory = TestSupport.NewFactory("ad-tenancy");
        var foreignPc = new ClientPc { Id = Guid.NewGuid(), Name = "B's AOI", Hostname = "CPC-L06-AOI-01", MacAddress = "00:1A:2B:3C:4D:31", MachineIdentifier = "HW-AOI-201", OrganizationId = "org-b" };
        await using (var db = factory.CreateDbContext())
        {
            db.ClientPcs.Add(foreignPc);
            await db.SaveChangesAsync();
        }

        static AdCandidateHost Host(IEnumerable<AdOrganizationalUnit> ous) =>
            ous.SelectMany(o => o.CandidateHosts).Single(h => h.Hostname == "CPC-L06-AOI-01");

        // Another tenant's hostname is not disclosed through "already imported".
        var ousA = (List<AdOrganizationalUnit>)Assert.IsType<OkObjectResult>(await Directory(factory, "org-a").GetOrganizationalUnits()).Value!;
        Assert.False(Host(ousA).AlreadyImported);
        var ousB = (List<AdOrganizationalUnit>)Assert.IsType<OkObjectResult>(await Directory(factory, "org-b").GetOrganizationalUnits()).Value!;
        Assert.True(Host(ousB).AlreadyImported);

        // A tenant's approval is its own: it neither creates nor changes the global approval.
        await Directory(factory, "org-a").ApproveOrganizationalUnit(new AdOuApprovalRequest { OuPath = AoiOu, AccessLevel = "read_write" });
        Assert.False(((List<AdOrganizationalUnit>)((OkObjectResult)await Directory(factory, "org-b").GetOrganizationalUnits()).Value!)
            .Single(o => o.OuPath == AoiOu).IsApproved);
        await using (var db = factory.CreateDbContext())
        {
            Assert.Equal("org-a", (await db.AdOuGovernances.SingleAsync()).OrganizationId);
        }
        // The listing names whose approval applies: the tenant's own, or null for a global one (read-only for tenants).
        Assert.Equal("org-a", ((List<AdOrganizationalUnit>)((OkObjectResult)await Directory(factory, "org-a").GetOrganizationalUnits()).Value!)
            .Single(o => o.OuPath == AoiOu).OrganizationId);
        var otherOu = ousB.First(o => o.OuPath != AoiOu).OuPath;
        await using (var db = factory.CreateDbContext())
        {
            db.AdOuGovernances.Add(new AdOuGovernance { Id = Guid.NewGuid(), OrganizationId = null, OuPath = otherOu, AccessLevel = "read_only", IsApproved = true, ApprovedBy = "platform-admin" });
            await db.SaveChangesAsync();
        }
        var globalForB = ((List<AdOrganizationalUnit>)((OkObjectResult)await Directory(factory, "org-b").GetOrganizationalUnits()).Value!).Single(o => o.OuPath == otherOu);
        Assert.True(globalForB.IsApproved);
        Assert.Null(globalForB.OrganizationId);

        // Importing the same hostname creates org-a's own client PC and leaves org-b's untouched.
        var import = new AdHostImportRequest
        {
            Hosts = { new AdHostPreviewItem { Hostname = "CPC-L06-AOI-01", Name = "A's AOI", MacAddress = "00:1A:2B:3C:4D:31", IpAddress = "10.10.20.31", AdOuPath = AoiOu } }
        };
        Assert.IsType<OkObjectResult>(await Directory(factory, "org-a").ImportHosts(import));
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await Directory(factory, "org-b").ImportHosts(import)).StatusCode);
        await using (var db = factory.CreateDbContext())
        {
            var pcs = await db.ClientPcs.Where(p => p.Hostname == "CPC-L06-AOI-01").OrderBy(p => p.OrganizationId).ToListAsync();
            Assert.Equal(new[] { "org-a", "org-b" }, pcs.Select(p => p.OrganizationId));
            Assert.Equal("B's AOI", pcs[1].Name);
        }
    }
#endif

    [Fact]
    public async Task GenericTemplateCodes_AreUniquePerOrganization_AndDoNotRevealOtherTenantsCodes()
    {
        await using var db = TestSupport.NewFactory("tpl-codes").CreateDbContext();
        var service = new GenericTemplateService(db, NullLogger<GenericTemplateService>.Instance);
        var global = await service.CreateTemplateAsync(new CreateGenericTemplateDto { Code = "BASE", Name = "Global" });

        await service.CreateTemplateAsync(new CreateGenericTemplateDto { Code = "PUMP", Name = "A's pump" }, "org-a");
        // Another organization may use the same code: the check does not see org-a's templates.
        var pumpB = await service.CreateTemplateAsync(new CreateGenericTemplateDto { Code = "pump", Name = "B's pump" }, "org-b");
        Assert.Equal("PUMP", pumpB.Code);

        // Within an organization, and against the global catalogue every tenant sees, codes stay unique.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateTemplateAsync(new CreateGenericTemplateDto { Code = "PUMP", Name = "dup" }, "org-b"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateTemplateAsync(new CreateGenericTemplateDto { Code = "BASE", Name = "dup" }, "org-b"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.DeriveTemplateAsync(global.Id, new DeriveTemplateRequestDto { NewCode = "BASE", NewName = "dup" }, "org-a"));
        // A new global code must be unused everywhere (tenants would otherwise see two templates with one code).
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreateTemplateAsync(new CreateGenericTemplateDto { Code = "PUMP", Name = "global pump" }));

        db.CurrentOrganizationId = "org-b";
        Assert.Equal("B's pump", (await service.GetTemplateByCodeAsync("PUMP"))!.Name);
    }

    [PostgresFact]
    public async Task CertificateOrganizationBackfill_UsesTheClientPcThenTheSingleOrganizationOfTheUser_OnPostgres()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_cert_backfill");
        await using var db = ScratchPostgresDatabase.Context(database.ConnectionString);
        await db.Database.ExecuteSqlRawAsync("""
            DROP TABLE IF EXISTS auth.member, auth.session, auth."user", auth.organization CASCADE;
            CREATE TABLE auth."user" (id text PRIMARY KEY, email text NOT NULL);
            CREATE TABLE auth.member (id text PRIMARY KEY, organization_id text NOT NULL, user_id text NOT NULL);
            INSERT INTO auth."user" VALUES ('u1', 'Jane@A.example'), ('u2', 'multi@example');
            INSERT INTO auth.member VALUES ('m1', 'org-a', 'u1'), ('m2', 'org-a', 'u2'), ('m3', 'org-b', 'u2');
            """);
        var pc = new ClientPc { Id = Guid.NewGuid(), Hostname = "PC-B", MacAddress = "02:00:00:00:00:0B", MachineIdentifier = "m-b", OrganizationId = "org-b" };
        db.ClientPcs.Add(pc);
        db.ClientCertificates.AddRange(
            new ClientCertificateRecord { CommonName = "PC-B", Thumbprint = "PC", ClientPcId = pc.Id },
            new ClientCertificateRecord { CommonName = "jane@a.example", Thumbprint = "JANE" },
            new ClientCertificateRecord { CommonName = "multi@example", Thumbprint = "MULTI" },
            new ClientCertificateRecord { CommonName = "Heimdall Server", Thumbprint = "SERVER" });
        await db.SaveChangesAsync();

        await db.Database.ExecuteSqlRawAsync(App.Shared.Migrations.TenantScopedCertificatesOuGovernanceTemplateCodes.CertificateOrganizationBackfillSql);

        var owners = await db.ClientCertificates.AsNoTracking().ToDictionaryAsync(c => c.Thumbprint, c => c.OrganizationId);
        Assert.Equal("org-b", owners["PC"]);
        Assert.Equal("org-a", owners["JANE"]);
        Assert.Null(owners["MULTI"]);
        Assert.Null(owners["SERVER"]);
    }
}
