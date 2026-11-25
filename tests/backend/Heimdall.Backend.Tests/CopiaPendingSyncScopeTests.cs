using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Copia pending cloud syncs (2026-11 security review, round 2): each record belongs to an organisation, a
/// tenant sees and authorises only its own, and the in-process list is bounded.
/// </summary>
public class CopiaPendingSyncScopeTests
{
    private static CopiaIntegrationService ServiceAs(TestDbContextFactory factory, string? scope)
    {
        var http = new DefaultHttpContext { User = TestSupport.Caller(scope, "u", HeimdallRoles.Engineer) };
        http.Items[TenantScopeMiddleware.ScopeItemKey] = scope ?? TenantScopeMiddleware.UnscopedCacheScope;
        return new CopiaIntegrationService(NullLogger<CopiaIntegrationService>.Instance, factory, null, new HttpContextAccessor { HttpContext = http });
    }

    [Fact]
    public async Task PendingSyncs_AreVisibleAndAuthorisableOnlyWithinTheirOrganisation()
    {
        var factory = TestSupport.NewFactory("copia-scope");
        var tag = Guid.NewGuid().ToString("N")[..8];
        var deviceB = $"PLC-B-{tag}";
        await using (var seed = factory.CreateDbContext())
        {
            seed.Machines.Add(new Machine { Id = Guid.NewGuid(), Name = deviceB, CustomIdentifier = deviceB, OrganizationId = $"org-b-{tag}" });
            await seed.SaveChangesAsync();
        }

        var a = await ServiceAs(factory, $"org-a-{tag}").TrackLocalPlcChangeAsync($"PLC-A-{tag}", "repos/a", "main", Array.Empty<string>());
        // A platform administrator's record takes the device's machine organisation.
        var b = await ServiceAs(factory, null).TrackLocalPlcChangeAsync(deviceB, "repos/b", "main", Array.Empty<string>());

        var tenantA = ServiceAs(factory, $"org-a-{tag}");
        Assert.Equal(new[] { a.SyncId }, tenantA.GetPendingCloudSyncs().Where(r => r.DeviceId.EndsWith(tag)).Select(r => r.SyncId));
        Assert.Null(tenantA.GetPendingCloudSyncById(b.SyncId));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => tenantA.SyncLocalRepoToCopiaCloudAsync(b.SyncId, "pat-engineer-a", "a@example.com"));

        var tenantB = ServiceAs(factory, $"org-b-{tag}");
        Assert.Equal($"org-b-{tag}", tenantB.GetPendingCloudSyncById(b.SyncId)!.OrganizationId);
        Assert.Equal(2, ServiceAs(factory, null).GetPendingCloudSyncs().Count(r => r.DeviceId.EndsWith(tag)));
    }

    [Fact]
    public async Task PendingSyncs_AreBoundedPerOrganisation()
    {
        var factory = TestSupport.NewFactory("copia-bound");
        var org = $"org-bound-{Guid.NewGuid():N}";
        var service = ServiceAs(factory, org);
        string? first = null;
        for (var i = 0; i < CopiaIntegrationService.MaxPendingSyncsPerOrganization + 5; i++)
        {
            var result = await service.TrackLocalPlcChangeAsync($"PLC-{i}", "repos/x", "main", Array.Empty<string>());
            first ??= result.SyncId;
        }
        Assert.Equal(CopiaIntegrationService.MaxPendingSyncsPerOrganization, service.GetPendingCloudSyncs().Count);
        Assert.Null(service.GetPendingCloudSyncById(first!));
    }
}
