using System.Reflection;
using System.Security.Claims;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Security.RateLimiting;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>Low-severity findings of security review r9 (sets B and D) with a small fix.</summary>
public class SecurityReviewR9LowFindingsTests
{
    private static AppDbContext Scoped(TestDbContextFactory factory, string? organizationId)
    {
        var db = factory.CreateDbContext();
        db.CurrentOrganizationId = organizationId;
        return db;
    }

    // ------------------------------------------------------------------ B-7 cross-organisation group references

    [Fact]
    public async Task B7_AGroupsParent_AndAStationsGroups_AreGlobalOrOfItsOwnOrganisation()
    {
        var factory = TestSupport.NewFactory("r9-b7");
        var lineA = new MachineGroup { Id = Guid.NewGuid(), Name = "Line A", GroupType = MachineGroupType.Line, OrganizationId = "org-a", MachineIdsJson = "[]" };
        var lineB = new MachineGroup { Id = Guid.NewGuid(), Name = "Line B", GroupType = MachineGroupType.Line, OrganizationId = "org-b", MachineIdsJson = "[]" };
        var plant = new MachineGroup { Id = Guid.NewGuid(), Name = "Plant", GroupType = MachineGroupType.BusinessUnit, OrganizationId = null, MachineIdsJson = "[]" };
        var station = new Machine { Id = Guid.NewGuid(), Name = "ST-A", OrganizationId = "org-a" };
        await using (var seed = factory.CreateDbContext())
        {
            seed.AuthOrganizations.AddRange(new AuthOrganization { Id = "org-a", Name = "A" }, new AuthOrganization { Id = "org-b", Name = "B" });
            seed.AuthUsers.Add(new AuthUser { Id = "u-a", Name = "Engineer A", Email = "a@factory.test", Role = HeimdallRoles.Engineer });
            seed.AuthMembers.Add(new AuthMember { Id = "m-a", OrganizationId = "org-a", UserId = "u-a" });
            seed.MachineGroups.AddRange(lineA, lineB, plant);
            seed.Machines.Add(station);
            await seed.SaveChangesAsync();
        }

        await using (var db = Scoped(factory, "org-a"))
        {
            var groups = MachineGroupWriteScopeTests.ControllerFor(new MachineGroupRepository(db), HeimdallRoles.Engineer, "u-a", "org-a");
            // Org A's line inside org B's line: refused; under the global plant group: fine.
            Assert.IsType<BadRequestObjectResult>((await groups.Update(lineA.Id, new MachineGroupWriteDto { Name = "Line A", GroupType = MachineGroupType.Line, ParentId = lineB.Id }, default)).Result);
            Assert.IsType<BadRequestObjectResult>((await groups.Create(new MachineGroupWriteDto { Name = "Cell", GroupType = MachineGroupType.Manual, ParentId = lineB.Id }, default)).Result);
            Assert.IsType<OkObjectResult>((await groups.Update(lineA.Id, new MachineGroupWriteDto { Name = "Line A", GroupType = MachineGroupType.Line, ParentId = plant.Id }, default)).Result);

            // Org A's station in org B's line: 400; in its own line: fine.
            var machines = new MachineController(new StationRepository(db), db).As(TestSupport.Caller("org-a", "u-a", HeimdallRoles.Engineer));
            Assert.IsType<BadRequestObjectResult>(await machines.UpdateMachine(station.Id, new MachineUpdateDto { LineGroupId = lineB.Id }));
            Assert.IsType<BadRequestObjectResult>((await machines.CreateMachine(new Machine { Name = "ST-A2", ProjectGroupId = lineB.Id })).Result);
            Assert.IsType<NoContentResult>(await machines.UpdateMachine(station.Id, new MachineUpdateDto { LineGroupId = lineA.Id }));
        }

        await using var check = factory.CreateDbContext();
        Assert.Equal(plant.Id, (await check.MachineGroups.SingleAsync(g => g.Id == lineA.Id)).ParentId);
        Assert.Equal(lineA.Id, (await check.Machines.SingleAsync(m => m.Id == station.Id)).LineGroupId);
        Assert.False(await check.Machines.AnyAsync(m => m.Name == "ST-A2"));
    }

    // ------------------------------------------------------------------ B-9 Copia cloud sync

    [Fact]
    public void B9_CopiaSyncAndPendingSyncs_NeedEndpointConfigManagement()
    {
        foreach (var action in new[] { nameof(CopiaController.SyncToCopiaCloud), nameof(CopiaController.GetPendingSyncs) })
        {
            var policy = typeof(CopiaController).GetMethod(action)!.GetCustomAttributes<AuthorizeAttribute>().Single().Policy;
            Assert.Equal(AuthorizationPolicies.EndpointConfigManagement, policy);
        }
    }

    [Fact]
    public async Task B9_TheCopiaSeatEmail_ComesFromTheSession_NotTheBody()
    {
        var controller = new CopiaController(null!, new Microsoft.Extensions.Hosting.Internal.HostingEnvironment { EnvironmentName = "Test" },
                Microsoft.Extensions.Logging.Abstractions.NullLogger<CopiaController>.Instance)
            .As(TestSupport.Caller("org-a", "u-a", HeimdallRoles.Engineer)); // no e-mail claim
        var result = await controller.SyncToCopiaCloud(new SyncCloudRequest("sync-1", "key", "someone.else@factory.test", "Someone Else"), default);
        Assert.IsType<BadRequestObjectResult>(result.Result);
    }

    // ------------------------------------------------------------------ B-12 no invented organisation

    [Fact]
    public async Task B12_AStationIsNeverCreatedForAnInventedOrganisation()
    {
        var factory = TestSupport.NewFactory("r9-b12");
        var authorization = MachineGroupWriteScopeTests.BuildAuthorization();
        await using (var db = Scoped(factory, TenantWriteScope.NoOrganizationScope))
        {
            // A tenant user without an organisation creates nothing (it used to land in organisation "default").
            var tenant = new MachineController(new StationRepository(db), db, null, authorization).As(TestSupport.Caller(null, "u-x", HeimdallRoles.Engineer));
            Assert.IsType<ForbidResult>((await tenant.CreateMachine(new Machine { Name = "ST-X" })).Result);
        }
        await using (var db = Scoped(factory, null))
        {
            // A platform administrator without an active organisation creates a station without one.
            var platform = new MachineController(new StationRepository(db), db, null, authorization).As(TestSupport.PlatformAdmin());
            Assert.IsType<CreatedAtActionResult>((await platform.CreateMachine(new Machine { Name = "ST-P" })).Result);
        }
        await using var check = factory.CreateDbContext();
        Assert.False(await check.Machines.AnyAsync(m => m.OrganizationId == "default"));
        Assert.Null((await check.Machines.SingleAsync(m => m.Name == "ST-P")).OrganizationId);
        Assert.False(await check.Machines.AnyAsync(m => m.Name == "ST-X"));
    }

    // ------------------------------------------------------------------ D-5 report exports

    [Fact]
    public void D5_ReportExports_AreRateLimited()
    {
        var limit = typeof(ReportExportController).GetCustomAttribute<EnableRateLimitingAttribute>();
        Assert.NotNull(limit);
        Assert.Equal(RateLimitPolicies.Reports, limit!.PolicyName);
    }

    // ------------------------------------------------------------------ D-6 alert acknowledge

    [Fact]
    public async Task D6_AnAlertOfASharedStation_IsAcknowledgedOnlyInThePlatformScope()
    {
        var factory = TestSupport.NewFactory("r9-d6");
        var shared = new AlertEvent { Id = Guid.NewGuid(), OrganizationId = null, RuleName = "Temp", Message = "hot", TriggeredAt = DateTimeOffset.UtcNow };
        var own = new AlertEvent { Id = Guid.NewGuid(), OrganizationId = "org-a", RuleName = "Temp", Message = "hot", TriggeredAt = DateTimeOffset.UtcNow };
        await using (var seed = factory.CreateDbContext())
        {
            seed.AlertEvents.AddRange(shared, own);
            await seed.SaveChangesAsync();
        }
        await using (var db = Scoped(factory, "org-a"))
        {
            var controller = new AlertRuleController(db, null!, MachineGroupWriteScopeTests.BuildAuthorization()).As(TestSupport.Caller("org-a", "u-a", HeimdallRoles.User));
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.Acknowledge(shared.Id, default));
            Assert.IsType<OkObjectResult>((await controller.Acknowledge(own.Id, default)).Result);
        }
        await using (var check = factory.CreateDbContext())
        {
            Assert.Null((await check.AlertEvents.SingleAsync(a => a.Id == shared.Id)).AcknowledgedAt);
            Assert.NotNull((await check.AlertEvents.SingleAsync(a => a.Id == own.Id)).AcknowledgedAt);
        }
        await using (var db = Scoped(factory, null))
        {
            var platform = new AlertRuleController(db, null!, MachineGroupWriteScopeTests.BuildAuthorization()).As(TestSupport.PlatformAdmin());
            Assert.IsType<OkObjectResult>((await platform.Acknowledge(shared.Id, default)).Result);
        }
    }

#if HEIMDALL_DEV
    // ------------------------------------------------------------------ B-11 dev snapshot seed (dev builds only)

    [Fact]
    public async Task B11_TheDevSnapshotSeed_FollowsTheCaptureRules()
    {
        var factory = TestSupport.NewFactory("r9-b11");
        var sharedPc = new ClientPc { Id = Guid.NewGuid(), Name = "KIOSK-G", Hostname = "KIOSK-G", MacAddress = "02:00:00:00:0E:01", MachineIdentifier = "m-g", OrganizationId = null };
        await using (var seed = factory.CreateDbContext())
        {
            seed.ClientPcs.Add(sharedPc);
            await seed.SaveChangesAsync();
        }
        await using var db = Scoped(factory, "org-a");
        var flags = new Heimdall.Contracts.Configuration.BackendFeatureFlags { EnableDevFeatures = true };
        var controller = new DiagnosticSnapshotController(new ControllerRepository(db), Microsoft.Extensions.Logging.Abstractions.NullLogger<DiagnosticSnapshotController>.Instance, flags)
            .As(TestSupport.Caller("org-a", "u-a", HeimdallRoles.Engineer));
        var refused = Assert.IsType<ObjectResult>(await controller.DevSeedSnapshot(sharedPc.Id, MachineGroupWriteScopeTests.BuildAuthorization()));
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        Assert.Empty(await db.DiagnosticSnapshots.IgnoreQueryFilters().ToListAsync());
    }
#endif
}
