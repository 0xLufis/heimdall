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
