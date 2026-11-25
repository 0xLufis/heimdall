using System.Security.Cryptography.X509Certificates;
using Heimdall.Backend.Api.Services.Pki;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Trust-store CAs bound to an organisation (main-23 remainder): a certificate of a tenant's AD / imported CA
/// authenticates and maps only inside that organisation (its client PCs, its members), even where the name is unique
/// platform-wide; a platform CA (no organisation; every row stored before the binding existed) keeps the strict
/// cross-organisation rules, and Heimdall's own CAs keep their platform role.
/// </summary>
public class TrustedCaOrganizationTests
{
    private static async Task<ClientPc> Pc(PkiTrustAndMappingTests.Factory factory, string hostname, string? organization)
    {
        await using var db = factory.CreateDbContext();
        var pc = new ClientPc { Id = Guid.NewGuid(), Name = hostname, Hostname = hostname, OrganizationId = organization, MacAddress = $"02:00:00:00:{Random.Shared.Next(16, 255):X2}:{Random.Shared.Next(16, 255):X2}" };
        db.ClientPcs.Add(pc);
        await db.SaveChangesAsync();
        return pc;
    }

    [Fact]
    public async Task CertificatesOfACaBoundToAnOrganisation_MapOnlyToThatOrganisationsClientPcs()
    {
        var (pki, factory) = PkiTrustAndMappingTests.NewPki();
        using var tenantRoot = PkiTrustAndMappingTests.MakeCa("CN=Tenant A AD Root CA");
        using var tenantIssuing = PkiTrustAndMappingTests.MakeCa("CN=Tenant A Issuing CA", tenantRoot);
        // The root is bound to org-a; the issuing CA is a platform row in the store: the chain belongs to org-a.
        await pki.ImportTrustedCasAsync(tenantRoot.ExportCertificatePem(), TrustSources.ActiveDirectory, null, "admin@test", organizationId: "org-a");
        await pki.ImportTrustedCasAsync(tenantIssuing.ExportCertificatePem(), TrustSources.ActiveDirectory, null, "admin@test");
        var foreign = await Pc(factory, "ipc-07", "org-b");
        var unassigned = await Pc(factory, "ipc-08", null);
        var own = await Pc(factory, "ipc-09", "org-a");

        async Task<PkiValidationResult> Validate(string dns)
        {
            using var leaf = PkiTrustAndMappingTests.MakeLeaf(tenantIssuing, $"CN={dns}", s => s.AddDnsName(dns));
            return await pki.ValidateAsync(leaf.ExportCertificatePem());
        }

        // A unique, exact host name of another organisation's PC: a platform CA would map it, org-a's CA does not.
        var toForeign = await Validate("ipc-07");
        Assert.True(toForeign.Valid, toForeign.Reason);
        Assert.Equal("org-a", toForeign.TrustOrganizationId);
        Assert.Null(toForeign.Computer);
        // Nor an organisation-less PC (it may belong to anyone).
        Assert.Null((await Validate("ipc-08")).Computer);
        Assert.Equal(own.Id, (await Validate("ipc-09")).Computer!.ClientPcId);

        // Unbound again (a platform CA): the strict cross-organisation rules apply as before.
        var row = (await pki.ListTrustStoreAsync()).Single(r => r.Thumbprint == tenantRoot.Thumbprint);
        await pki.SetTrustOrganizationAsync(row.Id, null, "admin@test");
        Assert.Equal(foreign.Id, (await Validate("ipc-07")).Computer!.ClientPcId);
        Assert.Equal(unassigned.Id, (await Validate("ipc-08")).Computer!.ClientPcId);

        await using var db = factory.CreateDbContext();
        var audit = await db.AuditLogs.SingleAsync();
        Assert.Equal("TrustedCaOrganizationChanged", audit.Action);
        Assert.Contains("org-a", audit.OldValuesJson);
    }

    [Fact]
    public async Task UserCertificatesOfABoundCa_MapOnlyToMembersOfItsOrganisation()
    {
        var (pki, factory) = PkiTrustAndMappingTests.NewPki();
        using var tenantRoot = PkiTrustAndMappingTests.MakeCa("CN=Tenant A User CA");
        await pki.ImportTrustedCasAsync(tenantRoot.ExportCertificatePem(), TrustSources.Imported, null, "admin@test", organizationId: "org-a");
        await using (var db = factory.CreateDbContext())
        {
            db.AuthOrganizations.AddRange(new AuthOrganization { Id = "org-a", Name = "A" }, new AuthOrganization { Id = "org-b", Name = "B" });
            db.AuthUsers.AddRange(new AuthUser { Id = "u-a", Email = "eng@a.test", Name = "A" }, new AuthUser { Id = "u-b", Email = "eng@b.test", Name = "B" });
            db.AuthMembers.AddRange(new AuthMember { Id = "m-a", UserId = "u-a", OrganizationId = "org-a", Role = "member" },
                new AuthMember { Id = "m-b", UserId = "u-b", OrganizationId = "org-b", Role = "member" });
            await db.SaveChangesAsync();
        }

        async Task<UserMapping?> Map(string email)
        {
            using var leaf = PkiTrustAndMappingTests.MakeLeaf(tenantRoot, $"CN={email}", s => s.AddEmailAddress(email));
            var result = await pki.ValidateAsync(leaf.ExportCertificatePem());
            Assert.True(result.Valid, result.Reason);
            return result.User;
        }

        Assert.Equal("u-a", (await Map("eng@a.test"))!.UserId);
        // org-a's CA cannot vouch for org-b's engineer (e.g. to sign a plugin as them).
        Assert.Null(await Map("eng@b.test"));
    }

    [Fact]
    public async Task ChainsThroughCasOfDifferentOrganisations_AreNotTrusted()
    {
        var (pki, _) = PkiTrustAndMappingTests.NewPki();
        using var root = PkiTrustAndMappingTests.MakeCa("CN=Shared Root");
        using var issuing = PkiTrustAndMappingTests.MakeCa("CN=Tenant B Issuing", root);
        await pki.ImportTrustedCasAsync(root.ExportCertificatePem(), TrustSources.ActiveDirectory, null, "admin@test", organizationId: "org-a");
        await pki.ImportTrustedCasAsync(issuing.ExportCertificatePem(), TrustSources.ActiveDirectory, null, "admin@test", organizationId: "org-b");
        using var leaf = PkiTrustAndMappingTests.MakeLeaf(issuing, "CN=ipc", s => s.AddDnsName("ipc"));
        var result = await pki.ValidateAsync(leaf.ExportCertificatePem());
        Assert.False(result.Valid);
        Assert.Equal("UntrustedIssuer", result.Status);
    }

    [Fact]
    public async Task HeimdallCas_KeepTheirPlatformRole_AndReimportsDoNotRebindSilently()
    {
        var (pki, _) = PkiTrustAndMappingTests.NewPki();
        var heimdall = await pki.EnsureHeimdallCaAsync("admin@test");
        await Assert.ThrowsAsync<ArgumentException>(() => pki.SetTrustOrganizationAsync(heimdall.Id, "org-a", "admin@test"));
        Assert.Null((await pki.ListTrustStoreAsync()).Single(r => r.Id == heimdall.Id).OrganizationId);

        using var root = PkiTrustAndMappingTests.MakeCa("CN=Tenant A AD Root CA");
        await pki.ImportTrustedCasAsync(root.ExportCertificatePem(), TrustSources.ActiveDirectory, null, "admin@test", organizationId: "org-a");
        await Assert.ThrowsAsync<ArgumentException>(() => pki.ImportTrustedCasAsync(root.ExportCertificatePem(), TrustSources.ActiveDirectory, null, "admin@test", organizationId: "org-b"));
        Assert.Equal("org-a", (await pki.ListTrustStoreAsync()).Single(r => r.Thumbprint == root.Thumbprint).OrganizationId);
        Assert.Null(await pki.SetTrustOrganizationAsync(Guid.NewGuid(), "org-a", "admin@test"));
    }
}
