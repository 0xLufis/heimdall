using App.Backend.Api.Controllers.V1;
using App.Contracts.Security;
using App.Infrastructure.Repositories;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace App.Backend.Tests;

/// <summary>
/// Cross-tenant access by id (2026-11 security review): a tenant caller who knows another organization's
/// GUIDs must get 404 / nothing, never the other organization's rows.
/// </summary>
public class SecurityReviewTenantIsolationTests
{
    private static (TestDbContextFactory Factory, ClientPc Own, ClientPc Foreign) TwoTenants(string prefix)
    {
        var factory = TestSupport.NewFactory(prefix);
        var own = new ClientPc { Id = Guid.NewGuid(), Name = "PC-A", Hostname = "PC-A", MacAddress = "02:00:00:00:00:0A", MachineIdentifier = "m-a", OrganizationId = "org-a" };
        var foreign = new ClientPc { Id = Guid.NewGuid(), Name = "PC-B", Hostname = "PC-B", MacAddress = "02:00:00:00:00:0B", MachineIdentifier = "m-b", OrganizationId = "org-b" };
        using var db = factory.CreateDbContext();
        db.ClientPcs.AddRange(own, foreign);
        db.SaveChanges();
        return (factory, own, foreign);
    }

    private static AppDbContext Scoped(TestDbContextFactory factory, string? organizationId)
    {
        var db = factory.CreateDbContext();
        db.CurrentOrganizationId = organizationId;
        return db;
    }

    [Fact]
    public async Task DiagnosticSnapshots_OfAnotherOrganizationsClientPc_AreNotReadable()
    {
        var (factory, _, foreign) = TwoTenants("snapshots");
        var snapshot = new DiagnosticSnapshot
        {
            Id = Guid.NewGuid(), ClientPcId = foreign.Id, Hostname = "PC-B", SnapshotPayloadJson = "{\"secret\":true}",
            PayloadHashSha256 = "x", OrganizationId = "org-b"
        };
        // A snapshot stamped with the wrong organization (an older platform-admin capture) must not leak either.
        var misStamped = new DiagnosticSnapshot
        {
            Id = Guid.NewGuid(), ClientPcId = foreign.Id, Hostname = "PC-B", SnapshotPayloadJson = "{}", PayloadHashSha256 = "y", OrganizationId = "org-a"
        };
        await using (var db = factory.CreateDbContext())
        {
            db.DiagnosticSnapshots.AddRange(snapshot, misStamped);
            await db.SaveChangesAsync();
        }

        await using var tenant = Scoped(factory, "org-a");
        var repository = new ControllerRepository(tenant);
        Assert.Null(await repository.GetSnapshotByIdAsync(snapshot.Id));
        Assert.Null(await repository.GetSnapshotByIdAsync(misStamped.Id));
        Assert.Empty(await repository.GetSnapshotsByClientPcIdAsync(foreign.Id));

        var controller = new DiagnosticSnapshotController(repository, NullLogger<DiagnosticSnapshotController>.Instance)
            .As(TestSupport.Caller("org-a", "u-a", HeimdallRoles.Engineer));
        Assert.IsType<NotFoundObjectResult>(await controller.GetRawDump(snapshot.Id));

        await using var owner = Scoped(factory, "org-b");
        Assert.NotNull(await new ControllerRepository(owner).GetSnapshotByIdAsync(snapshot.Id));
        Assert.Equal(2, (await new ControllerRepository(owner).GetSnapshotsByClientPcIdAsync(foreign.Id)).Count);
    }

    [Fact]
    public async Task DiagnosticSnapshot_TakenByAPlatformAdministrator_BelongsToTheClientPcsOrganization()
    {
        var (factory, _, foreign) = TwoTenants("snapshot-owner");
        await using var admin = Scoped(factory, null);
        var snapshot = await new ControllerRepository(admin).CreateDiagnosticSnapshotAsync(foreign.Id, "u-admin", "Admin", orgId: "org-a");
        Assert.Equal("org-b", snapshot.OrganizationId);
        Assert.All(admin.AgentEvents.Local, e => Assert.Equal("org-b", e.OrganizationId));
        Assert.All(admin.QueuedAgentCommands.Local, c => Assert.Equal("org-b", c.OrganizationId));
    }
}
