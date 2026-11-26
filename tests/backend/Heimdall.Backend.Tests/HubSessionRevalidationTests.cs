using System.Security.Claims;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Security review r10 C-4 (r9 D-7): hub connections keep the groups of the session they were opened with, so they are
/// closed when that session is evicted by the BFF, signed out, expires, or resolves to another role, organisation or
/// permission set.
/// </summary>
public class HubSessionRevalidationTests
{
    private sealed class Connection(string id) : Microsoft.AspNetCore.SignalR.HubCallerContext
    {
        public bool Aborted { get; private set; }
        public override string ConnectionId => id;
        public override string? UserIdentifier => "u1";
        public override ClaimsPrincipal? User => new(new ClaimsIdentity());
        public override IDictionary<object, object?> Items { get; } = new Dictionary<object, object?>();
        public override Microsoft.AspNetCore.Http.Features.IFeatureCollection Features { get; } = new Microsoft.AspNetCore.Http.Features.FeatureCollection();
        public override CancellationToken ConnectionAborted => CancellationToken.None;
        public override void Abort() => Aborted = true;
    }

    private static async Task<TestDbContextFactory> SeedAsync(string name)
    {
        var factory = TestSupport.NewFactory(name);
        await using var db = factory.CreateDbContext();
        db.AuthUsers.Add(new AuthUser { Id = "u-admin", Name = "Admin", Email = "admin@plant.test", Role = HeimdallRoles.SystemAdmin });
        db.AuthMembers.Add(new AuthMember { Id = "m-1", OrganizationId = "org-a", UserId = "u-admin" });
        db.AuthSessions.AddRange(
            new AuthSession { Id = "s-1", Token = "tok-1", UserId = "u-admin", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1), ActiveOrganizationId = "org-a" },
            new AuthSession { Id = "s-2", Token = "tok-2", UserId = "u-admin", ExpiresAt = DateTimeOffset.UtcNow.AddHours(1) });
        await db.SaveChangesAsync();
        return factory;
    }

    [Fact]
    public async Task ADemotedUsersConnections_AreClosed_OnTheNextRevalidation()
    {
        var factory = await SeedAsync("hub-demotion");
        var registry = new HubSessionRegistry();
        var first = new Connection("c1");
        var second = new Connection("c2");
        await registry.RegisterAsync(first, "tok-1", factory);
        await registry.RegisterAsync(second, "tok-2", factory);

        Assert.Equal(0, await registry.RevalidateAsync(factory));
        Assert.False(first.Aborted);

        await using (var db = factory.CreateDbContext())
        {
            (await db.AuthUsers.SingleAsync()).Role = HeimdallRoles.Operator; // demoted: platform-admins no longer
            await db.SaveChangesAsync();
        }
        Assert.Equal(2, await registry.RevalidateAsync(factory));
        Assert.True(first.Aborted);
        Assert.True(second.Aborted);
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public async Task SignOut_MembershipRemoval_AndEviction_CloseTheSessionsConnections()
    {
        var factory = await SeedAsync("hub-signout");
        var registry = new HubSessionRegistry();
        var inOrg = new Connection("c1");
        var other = new Connection("c2");
        await registry.RegisterAsync(inOrg, "tok-1", factory);
        await registry.RegisterAsync(other, "tok-2", factory);

        // Removed from the active organisation: the session no longer resolves to it.
        await using (var db = factory.CreateDbContext())
        {
            db.AuthMembers.Remove(await db.AuthMembers.SingleAsync());
            await db.SaveChangesAsync();
        }
        Assert.Equal(1, await registry.RevalidateAsync(factory));
        Assert.True(inOrg.Aborted);
        Assert.False(other.Aborted);

        // The BFF's eviction closes the session's connections on this instance at once.
        Assert.Equal(1, registry.AbortSession("tok-2"));
        Assert.True(other.Aborted);

        // A signed-out session (row deleted) is refused at connect time too.
        var late = new Connection("c3");
        await using (var db = factory.CreateDbContext())
        {
            db.AuthSessions.RemoveRange(db.AuthSessions);
            await db.SaveChangesAsync();
        }
        await registry.RegisterAsync(late, "tok-1", factory);
        Assert.True(late.Aborted);
        Assert.Equal(0, registry.Count);
    }

    [Fact]
    public async Task TheEvictionEndpoint_AndTheHub_UseTheRegistry()
    {
        var factory = await SeedAsync("hub-wiring");
        var registry = new HubSessionRegistry();
        var connection = new Connection("c1");
        await registry.RegisterAsync(connection, "tok-1", factory);
        var http = new DefaultHttpContext();
        http.Request.Headers.Authorization = "Bearer tok-1";
        var controller = new Heimdall.Backend.Api.Controllers.V1.AuthController()
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext { HttpContext = http }
        };
        await controller.EvictSessionCache(null, registry);
        Assert.True(connection.Aborted);
    }
}
