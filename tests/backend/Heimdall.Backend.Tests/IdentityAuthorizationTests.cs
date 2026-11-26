using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Configuration;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Regression tests for the identity review: who the backend authenticates, which organization a
/// session is scoped to, and which identity endpoints require a signed-in caller.
/// </summary>
public class IdentityAuthorizationTests
{
    private const string LegacyAutomationKey = "hmd_0123456789abcdef0123456789abcdef";

    private sealed class TestDbContextFactory : IDbContextFactory<AppDbContext>
    {
        private readonly DbContextOptions<AppDbContext> _options;
        public TestDbContextFactory(DbContextOptions<AppDbContext> options) => _options = options;
        public AppDbContext CreateDbContext() => new(_options);
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AppDbContext(_options));
    }

    private sealed class FakeEnvironment : IWebHostEnvironment
    {
        public FakeEnvironment(string name) => EnvironmentName = name;
        public string EnvironmentName { get; set; }
        public string ApplicationName { get; set; } = "heimdall-tests";
        public string WebRootPath { get; set; } = string.Empty;
        public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
        public string ContentRootPath { get; set; } = string.Empty;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class StaticOptionsMonitor : IOptionsMonitor<BetterAuthOptions>
    {
        public BetterAuthOptions CurrentValue { get; } = new();
        public BetterAuthOptions Get(string? name) => CurrentValue;
        public IDisposable? OnChange(Action<BetterAuthOptions, string?> listener) => null;
    }

    private static TestDbContextFactory NewDatabase() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"Identity_{Guid.NewGuid():N}").Options);

    private static ICacheService NewCache() => new CacheService(
        new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())),
        new MemoryCache(new MemoryCacheOptions()),
        NullLogger<CacheService>.Instance);

    private static HttpContext Request(Action<HttpRequest>? configure = null)
    {
        var ctx = new DefaultHttpContext();
        configure?.Invoke(ctx.Request);
        return ctx;
    }

    private static HttpContext WithSessionCookie(string token) =>
        Request(r => r.Headers["Cookie"] = $"{BetterAuthHandler.SessionCookieName}={token}.c2lnbmF0dXJl");

    private static async Task<AuthenticateResult> AuthenticateAsync(
        HttpContext ctx,
        IDbContextFactory<AppDbContext> factory,
        string environment,
        ICacheService? cache = null,
        BackendFeatureFlags? featureFlags = null)
    {
        var handler = new BetterAuthHandler(
            new StaticOptionsMonitor(), NullLoggerFactory.Instance, UrlEncoder.Default,
            factory, new FakeEnvironment(environment), cache, featureFlags);
        await handler.InitializeAsync(new AuthenticationScheme("BetterAuth", null, typeof(BetterAuthHandler)), ctx);
        return await handler.AuthenticateAsync();
    }

    private static async Task SeedSessionAsync(
        IDbContextFactory<AppDbContext> factory, string token, string userId, string? role,
        string? activeOrganizationId = null, string[]? memberOf = null, DateTimeOffset? expiresAt = null)
    {
        await using var db = await factory.CreateDbContextAsync();
        db.AuthUsers.Add(new AuthUser { Id = userId, Name = $"User {userId}", Email = $"{userId}@factory.test", Role = role });
        foreach (var org in (memberOf ?? Array.Empty<string>()).Append(activeOrganizationId).Where(o => o != null).Distinct())
        {
            if (!await db.AuthOrganizations.AnyAsync(o => o.Id == org)) db.AuthOrganizations.Add(new AuthOrganization { Id = org!, Name = org! });
        }
        foreach (var org in memberOf ?? Array.Empty<string>())
        {
            db.AuthMembers.Add(new AuthMember { Id = $"mem-{userId}-{org}", OrganizationId = org, UserId = userId });
        }
        db.AuthSessions.Add(new AuthSession
        {
            Id = $"sess-{token}",
            Token = token,
            UserId = userId,
            ExpiresAt = expiresAt ?? DateTimeOffset.UtcNow.AddHours(1),
            ActiveOrganizationId = activeOrganizationId
        });
        await db.SaveChangesAsync();
    }

    private static string[] Roles(AuthenticateResult result) =>
        result.Principal!.FindAll(ClaimTypes.Role).Select(c => c.Value).ToArray();

    // ------------------------------------------------------------------------------------------
    // 1. API keys: "any hmd_ value is a system admin" became "configured HEIMDALL_AUTOMATION_API_KEYS
    //    are a system admin", which is now removed too. Only scoped database keys exist.
    // ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Production", "X-Api-Key")]
    [InlineData("Staging", "X-Api-Key")]
    [InlineData("Production", "X-Extension-Key")]
    [InlineData("Development", "X-Api-Key")]
    [InlineData("Test", "X-Api-Key")]
    public async Task NonDatabaseApiKey_IsRejected_InEveryEnvironment(string environment, string header)
    {
        var ctx = Request(r => r.Headers[header] = "hmd_anything");

        var result = await AuthenticateAsync(ctx, NewDatabase(), environment);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Failure);
    }

    [Fact]
    public async Task FormerlyConfiguredLegacyKey_NoLongerAuthenticates_EvenWhenTheVariableIsStillSet()
    {
        // The variable is ignored: the handler no longer reads configuration at all.
        Environment.SetEnvironmentVariable(BetterAuthHandler.LegacyAutomationApiKeysConfigKey, LegacyAutomationKey);
        try
        {
            var ctx = Request(r => r.Headers["X-Api-Key"] = LegacyAutomationKey);
            var result = await AuthenticateAsync(ctx, NewDatabase(), "Production");

            Assert.False(result.Succeeded);
            Assert.DoesNotContain(HeimdallRoles.SystemAdmin, result.Principal?.FindAll(ClaimTypes.Role).Select(c => c.Value) ?? []);
        }
        finally
        {
            Environment.SetEnvironmentVariable(BetterAuthHandler.LegacyAutomationApiKeysConfigKey, null);
        }
    }

    [Fact]
    public async Task WrongApiKey_IsRejected_EvenWithAValidSession()
    {
        var factory = NewDatabase();
        await SeedSessionAsync(factory, "tok-admin", "u-admin", HeimdallRoles.SystemAdmin);
        var ctx = WithSessionCookie("tok-admin");
        ctx.Request.Headers["X-Api-Key"] = LegacyAutomationKey + "x";

        var result = await AuthenticateAsync(ctx, factory, "Production");

        Assert.False(result.Succeeded);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public async Task DatabaseAutomationKey_IsLeftToItsOwnScheme(string environment)
    {
        // Neither a principal (no role) nor the Development administrator fallback.
        var ctx = Request(r => r.Headers["X-Api-Key"] = AutomationApiKeyDefaults.KeyPrefix + "0123456789abcdef");

        var result = await AuthenticateAsync(ctx, NewDatabase(), environment);

        Assert.True(result.None);
    }

    // ------------------------------------------------------------------------------------------
    // 2. Development shortcuts
    // ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task AnonymousRequest_IsNotAuthenticated_OutsideDevelopment(string environment)
    {
        var result = await AuthenticateAsync(Request(), NewDatabase(), environment);

        Assert.False(result.Succeeded);
        Assert.True(result.None);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public async Task UnknownOrExpiredSession_Fails_OutsideDevelopment(string environment)
    {
        var factory = NewDatabase();
        await SeedSessionAsync(factory, "tok-expired", "u1", HeimdallRoles.SystemAdmin, expiresAt: DateTimeOffset.UtcNow.AddMinutes(-1));

        Assert.NotNull((await AuthenticateAsync(WithSessionCookie("tok-unknown"), factory, environment)).Failure);
        Assert.NotNull((await AuthenticateAsync(WithSessionCookie("tok-expired"), factory, environment)).Failure);
    }

#if HEIMDALL_DEV
    [Theory]
    [InlineData("Development")]
    [InlineData("Test")]
    public async Task AnonymousRequest_RunsAsDevAdministrator_InDevelopmentAndTest(string environment)
    {
        var result = await AuthenticateAsync(Request(), NewDatabase(), environment);

        Assert.True(result.Succeeded);
        Assert.Equal(DevAdministratorFallback.DevAdminUserId, result.Principal!.FindFirstValue(ClaimTypes.NameIdentifier));
        Assert.Contains(HeimdallRoles.SystemAdmin, Roles(result));
    }

    [Fact]
    public async Task DevAdministratorFallback_WritesTheSeedsDevAdminRow_NotTheSignInAdminsOrAnotherUsersEmail()
    {
        // seed_data/seed_pipeline.py writes the same dev-admin-id row (DEV_REQUEST_ADMIN); test_seed_data.py checks
        // these constants against it. admin@heimdall.local is the seeded usr-admin's e-mail, admin@heimdall.dev the
        // sign-in administrator's (usr-admin-primary).
        var factory = NewDatabase();
        var fallback = new DevAdministratorFallback(new FakeEnvironment("Development"), new BackendFeatureFlags { EnableDevFeatures = true },
            factory, NullLogger.Instance);

        var claims = await fallback.ResolveAsync(ensureProfile: true, CancellationToken.None);

        Assert.NotNull(claims);
        Assert.Equal("admin-dev@heimdall.local", DevAdministratorFallback.DevAdminEmail);
        Assert.Equal("Dev Administrator", DevAdministratorFallback.DevAdminName);
        Assert.Equal(DevAdministratorFallback.DevAdminEmail, claims!.Single(c => c.Type == ClaimTypes.Email).Value);
        Assert.Equal(DevAdministratorFallback.DevAdminName, claims!.Single(c => c.Type == ClaimTypes.Name).Value);
        await using var db = await factory.CreateDbContextAsync();
        var row = await db.AuthUsers.SingleAsync();
        Assert.Equal((DevAdministratorFallback.DevAdminUserId, DevAdministratorFallback.DevAdminName, DevAdministratorFallback.DevAdminEmail),
            (row.Id, row.Name, row.Email));
    }

    [Fact]
    public async Task DevAdministratorFallback_HonoursTheDevFeaturesKillSwitch()
    {
        var devFeaturesOff = new BackendFeatureFlags { EnableDevFeatures = false };

        var anonymous = await AuthenticateAsync(Request(), NewDatabase(), "Development", featureFlags: devFeaturesOff);
        var unknownToken = await AuthenticateAsync(WithSessionCookie("tok-unknown"), NewDatabase(), "Development", featureFlags: devFeaturesOff);

        Assert.False(anonymous.Succeeded);
        Assert.False(unknownToken.Succeeded);
    }
#else
    [Theory]
    [InlineData("Development")]
    [InlineData("Test")]
    public async Task AnonymousRequest_IsNotAuthenticated_InABuildWithoutDevFeatures(string environment)
    {
        // A release build has no dev administrator, whatever the environment or HEIMDALL_ENABLE_DEV says.
        var result = await AuthenticateAsync(Request(), NewDatabase(), environment, featureFlags: new BackendFeatureFlags { EnableDevFeatures = true });
        var unknownToken = await AuthenticateAsync(WithSessionCookie("tok-unknown"), NewDatabase(), environment, featureFlags: new BackendFeatureFlags { EnableDevFeatures = true });

        Assert.False(result.Succeeded);
        Assert.True(result.None);
        Assert.False(unknownToken.Succeeded);
    }
#endif

    // ------------------------------------------------------------------------------------------
    // 3. Session -> role / organization claims
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task ValidSession_CarriesRoleAndActiveOrganization_WhenTheUserIsAMember()
    {
        var factory = NewDatabase();
        await SeedSessionAsync(factory, "tok-1", "u1", HeimdallRoles.Technician, activeOrganizationId: "org-a", memberOf: new[] { "org-a" });

        var result = await AuthenticateAsync(WithSessionCookie("tok-1"), factory, "Production");

        Assert.True(result.Succeeded);
        Assert.Equal(new[] { HeimdallRoles.Technician }, Roles(result));
        Assert.Equal("org-a", result.Principal!.FindFirstValue(TenantScopeMiddleware.OrgClaimType));
    }

    [Fact]
    public async Task ActiveOrganization_IsDropped_WhenTheMembershipNoLongerExists()
    {
        var factory = NewDatabase();
        // Session still points at org-b, but the user was removed from it (only org-a remains).
        await SeedSessionAsync(factory, "tok-2", "u2", HeimdallRoles.Engineer, activeOrganizationId: "org-b", memberOf: new[] { "org-a" });

        var result = await AuthenticateAsync(WithSessionCookie("tok-2"), factory, "Production");

        Assert.True(result.Succeeded);
        Assert.Null(result.Principal!.FindFirst(TenantScopeMiddleware.OrgClaimType));
    }

    [Fact]
    public async Task UserWithoutRole_GetsTheLeastPrivilegedRole()
    {
        var factory = NewDatabase();
        await SeedSessionAsync(factory, "tok-3", "u3", role: null);

        var result = await AuthenticateAsync(WithSessionCookie("tok-3"), factory, "Production");

        Assert.Equal(new[] { HeimdallRoles.User }, Roles(result));
    }

    [Fact]
    public async Task SecurePrefixedCookie_OfHttpsDeployments_IsAccepted()
    {
        var factory = NewDatabase();
        await SeedSessionAsync(factory, "tok-5", "u5", HeimdallRoles.Technician);
        var ctx = Request(r => r.Headers["Cookie"] = $"{BetterAuthHandler.SecureSessionCookieName}=tok-5.signature");

        Assert.Equal("tok-5", BetterAuthHandler.ResolveSessionToken(ctx.Request));
        Assert.Equal(new[] { HeimdallRoles.Technician }, Roles(await AuthenticateAsync(ctx, factory, "Production")));
    }

    [Fact]
    public async Task BearerToken_IsAcceptedLikeTheCookie()
    {
        var factory = NewDatabase();
        await SeedSessionAsync(factory, "tok-4", "u4", HeimdallRoles.Operator);
        var ctx = Request(r => r.Headers["Authorization"] = "Bearer tok-4");

        var result = await AuthenticateAsync(ctx, factory, "Production");

        Assert.Equal(new[] { HeimdallRoles.Operator }, Roles(result));
        Assert.Equal("tok-4", BetterAuthHandler.ResolveSessionToken(ctx.Request));
    }

    // ------------------------------------------------------------------------------------------
    // 4. Session cache: role / organization changes must be visible once the entry is evicted
    // ------------------------------------------------------------------------------------------

    [Fact]
    public async Task RoleAndOrganizationChange_BecomeVisible_AfterTheSessionCacheEntryIsEvicted()
    {
        var factory = NewDatabase();
        var cache = NewCache();
        await SeedSessionAsync(factory, "tok-cache", "u-cache", HeimdallRoles.Technician, activeOrganizationId: "org-a", memberOf: new[] { "org-a", "org-b" });

        var first = await AuthenticateAsync(WithSessionCookie("tok-cache"), factory, "Production", cache);
        Assert.Equal(new[] { HeimdallRoles.Technician }, Roles(first));

        // Better-Auth (Nitro) changes the role and the active organization directly in the auth schema.
        await using (var db = await factory.CreateDbContextAsync())
        {
            (await db.AuthUsers.SingleAsync(u => u.Id == "u-cache")).Role = HeimdallRoles.LeadEngineer;
            (await db.AuthSessions.SingleAsync(s => s.Token == "tok-cache")).ActiveOrganizationId = "org-b";
            await db.SaveChangesAsync();
        }

        // Without invalidation the backend keeps serving the cached role and organization.
        var stale = await AuthenticateAsync(WithSessionCookie("tok-cache"), factory, "Production", cache);
        Assert.Equal(new[] { HeimdallRoles.Technician }, Roles(stale));
        Assert.Equal("org-a", stale.Principal!.FindFirstValue(TenantScopeMiddleware.OrgClaimType));

        // The BFF evicts the entry by calling the endpoint with the affected session's token.
        var controller = new AuthController(new BackendFeatureFlags())
        {
            ControllerContext = new ControllerContext { HttpContext = Request(r => r.Headers["Authorization"] = "Bearer tok-cache") }
        };
        Assert.IsType<NoContentResult>(await controller.EvictSessionCache(cache));

        var fresh = await AuthenticateAsync(WithSessionCookie("tok-cache"), factory, "Production", cache);
        Assert.Equal(new[] { HeimdallRoles.LeadEngineer }, Roles(fresh));
        Assert.Equal("org-b", fresh.Principal!.FindFirstValue(TenantScopeMiddleware.OrgClaimType));
    }

    [Fact]
    public async Task BannedUser_IsRefused_EvenWhileTheSessionRowStillExists()
    {
        // Security review r10 B-2: a ban written without deleting the sessions (Identity Studio wrote the flag through
        // the raw adapter) left /api/v1 working, because the session query never read `banned`.
        var factory = NewDatabase();
        var cache = NewCache();
        await SeedSessionAsync(factory, "tok-banned", "u-banned", HeimdallRoles.Engineer);
        Assert.True((await AuthenticateAsync(WithSessionCookie("tok-banned"), factory, "Production", cache)).Succeeded);

        await using (var db = await factory.CreateDbContextAsync())
        {
            (await db.AuthUsers.SingleAsync(u => u.Id == "u-banned")).Banned = true;
            await db.SaveChangesAsync();
        }
        await cache.RemoveAsync(BetterAuthHandler.SessionCacheKey("tok-banned"));

        Assert.False((await AuthenticateAsync(WithSessionCookie("tok-banned"), factory, "Production", cache)).Succeeded);
    }

    [Fact]
    public async Task RevokedSession_StopsAuthenticating_AfterEviction()
    {
        var factory = NewDatabase();
        var cache = NewCache();
        await SeedSessionAsync(factory, "tok-revoked", "u-revoked", HeimdallRoles.Engineer);
        Assert.True((await AuthenticateAsync(WithSessionCookie("tok-revoked"), factory, "Production", cache)).Succeeded);

        await using (var db = await factory.CreateDbContextAsync())
        {
            db.AuthSessions.Remove(await db.AuthSessions.SingleAsync(s => s.Token == "tok-revoked"));
            await db.SaveChangesAsync();
        }
        await cache.RemoveAsync(BetterAuthHandler.SessionCacheKey("tok-revoked"));

        Assert.False((await AuthenticateAsync(WithSessionCookie("tok-revoked"), factory, "Production", cache)).Succeeded);
    }

    [Fact]
    public async Task ACacheEntryTheBackendDidNotSign_IsIgnored()
    {
        // Security review r9 S2: whoever could write Redis wrote better-auth:session:<any string> =
        // { role: system_admin } and was a system administrator with "Authorization: Bearer <that string>".
        var factory = NewDatabase();
        var cache = NewCache();
        await cache.SetAsync(BetterAuthHandler.SessionCacheKey("forged-token"),
            new CachedAuthSession { UserId = "attacker", Email = "a@x", Name = "A", Role = HeimdallRoles.SystemAdmin },
            TimeSpan.FromMinutes(5));
        var forged = await AuthenticateAsync(Request(r => r.Headers["Authorization"] = "Bearer forged-token"), factory, "Production", cache);
        Assert.False(forged.Succeeded);

        // A signed entry of a real session, changed afterwards (role raised): ignored, the database's role is used.
        await SeedSessionAsync(factory, "tok-real", "u-real", HeimdallRoles.Operator);
        Assert.Equal(new[] { HeimdallRoles.Operator }, Roles(await AuthenticateAsync(WithSessionCookie("tok-real"), factory, "Production", cache)));
        var entry = await cache.GetAsync<CachedAuthSession>(BetterAuthHandler.SessionCacheKey("tok-real"));
        Assert.NotNull(entry);
        Assert.NotNull(entry!.Mac);
        var raised = new CachedAuthSession
        {
            UserId = entry.UserId,
            Email = entry.Email,
            Name = entry.Name,
            Role = HeimdallRoles.SystemAdmin,
            Permissions = entry.Permissions,
            OrgId = entry.OrgId,
            CachedUntilUnixMs = entry.CachedUntilUnixMs,
            Mac = entry.Mac
        };
        await cache.SetAsync(BetterAuthHandler.SessionCacheKey("tok-real"), raised, TimeSpan.FromMinutes(5));
        Assert.Equal(new[] { HeimdallRoles.Operator }, Roles(await AuthenticateAsync(WithSessionCookie("tok-real"), factory, "Production", cache)));

        // Redis keys carry no usable session token.
        Assert.DoesNotContain("tok-real", BetterAuthHandler.SessionCacheKey("tok-real"), StringComparison.Ordinal);
    }

    [Fact]
    public void ASignedCacheEntry_VerifiesOnlyForItsToken_AndOnlyWithinItsLifetime()
    {
        var now = DateTimeOffset.Parse("2026-11-26T10:00:00Z", System.Globalization.CultureInfo.InvariantCulture);
        var signer = new SessionCacheSigner("a-backend-key-of-at-least-32-characters!");
        var entry = new CachedAuthSession { UserId = "u", Email = "u@x", Name = "U", Role = HeimdallRoles.Engineer, CachedUntilUnixMs = now.AddSeconds(30).ToUnixTimeMilliseconds() };
        signer.Sign(entry, "tok");
        Assert.True(signer.Verify(entry, "tok", now));
        Assert.False(signer.Verify(entry, "other-token", now));                      // copied to another token's key
        Assert.False(signer.Verify(entry, "tok", now.AddSeconds(31)));               // replayed after its lifetime
        Assert.False(new SessionCacheSigner("another-backend-key-of-32-characters-!!").Verify(entry, "tok", now)); // another key
        Assert.True(BetterAuthHandler.SessionCacheTtl <= TimeSpan.FromSeconds(30));  // r9 P1: the revocation window
    }

    // ------------------------------------------------------------------------------------------
    // 5. Identity endpoints require a signed-in caller and respect tenant boundaries
    // ------------------------------------------------------------------------------------------

    [Theory]
    [InlineData(typeof(AuthController), nameof(AuthController.GetUsers))]
    [InlineData(typeof(AuthController), nameof(AuthController.GetMe))]
    [InlineData(typeof(AuthController), nameof(AuthController.EvictSessionCache))]
    [InlineData(typeof(OrganizationController), nameof(OrganizationController.GetOrganizations))]
    [InlineData(typeof(OrganizationController), nameof(OrganizationController.GetMyOrganizations))]
    [InlineData(typeof(OrganizationController), nameof(OrganizationController.GetOrganization))]
    [InlineData(typeof(OrganizationController), nameof(OrganizationController.GetAllOrganizations))]
    public void IdentityEndpoints_RequireAuthentication(Type controller, string action)
    {
        var method = controller.GetMethod(action)!;
        var authorize = method.GetCustomAttributes<AuthorizeAttribute>(inherit: true)
            .Concat(controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true));

        Assert.NotEmpty(authorize);
        Assert.Empty(method.GetCustomAttributes<AllowAnonymousAttribute>(inherit: true));
    }

    private static IAuthorizationService BuildAuthorization()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(o => o.AddPlantScopePolicies());
        return services.BuildServiceProvider().GetRequiredService<IAuthorizationService>();
    }

    private static async Task<List<string>> VisibleOrganizationsAsync(string userId, string role)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"Orgs_{Guid.NewGuid():N}").Options;
        await using var db = new AppDbContext(options);
        db.AuthUsers.AddRange(
            new AuthUser { Id = "u-a", Name = "A", Email = "a@factory.test", Role = HeimdallRoles.Technician },
            new AuthUser { Id = "u-admin", Name = "Admin", Email = "admin@factory.test", Role = HeimdallRoles.SystemAdmin });
        db.AuthOrganizations.AddRange(
            new AuthOrganization { Id = "org-a", Name = "Line A" },
            new AuthOrganization { Id = "org-b", Name = "Line B" });
        db.AuthMembers.Add(new AuthMember { Id = "m1", OrganizationId = "org-a", UserId = "u-a" });
        await db.SaveChangesAsync();

        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(ClaimTypes.NameIdentifier, userId),
            new Claim(ClaimTypes.Role, role)
        }, "Test"));
        var controller = new OrganizationController(db, BuildAuthorization())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = principal } }
        };

        var ok = Assert.IsType<OkObjectResult>(await controller.GetOrganizations());
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        return json.RootElement.GetProperty("organizations").EnumerateArray()
            .Select(o => o.GetProperty("id").GetString()!)
            .OrderBy(id => id)
            .ToList();
    }

    // ------------------------------------------------------------------------------------------
    // 6. Cached tenant-filtered results are kept apart per tenant scope
    // ------------------------------------------------------------------------------------------

    private static async Task<string> ScopedKeyForAsync(ClaimsPrincipal user, string key)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"Scope_{Guid.NewGuid():N}").Options;
        await using var db = new AppDbContext(options);
        var ctx = new DefaultHttpContext { User = user };
        await new TenantScopeMiddleware(_ => Task.CompletedTask).InvokeAsync(ctx, db, BuildAuthorization());
        return TenantScopeMiddleware.ScopedCacheKey(ctx, key);
    }

    private static ClaimsPrincipal Principal(string role, string? org, string userId = "u")
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, userId), new(ClaimTypes.Role, role) };
        if (org != null) claims.Add(new Claim(TenantScopeMiddleware.OrgClaimType, org));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    [Fact]
    public async Task TenantFilteredCacheKeys_DifferPerOrganization_AndFromThePlatformWideEntry()
    {
        var orgA = await ScopedKeyForAsync(Principal(HeimdallRoles.Technician, "org-a"), "inventory:client_pcs");
        var orgB = await ScopedKeyForAsync(Principal(HeimdallRoles.Technician, "org-b"), "inventory:client_pcs");
        var noOrg = await ScopedKeyForAsync(Principal(HeimdallRoles.Technician, null), "inventory:client_pcs");
        var admin = await ScopedKeyForAsync(Principal(HeimdallRoles.SystemAdmin, "org-a"), "inventory:client_pcs");

        Assert.Equal("inventory:client_pcs:tenant:org-a", orgA);
        Assert.Equal(4, new HashSet<string> { orgA, orgB, noOrg, admin }.Count);
        Assert.Equal("inventory:client_pcs:tenant:all", admin);
        Assert.Equal(admin, TenantScopeMiddleware.ScopedCacheKey(null, "inventory:client_pcs"));
    }

    private static async Task<List<string>> VisibleUsersAsync(string callerId, string role)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"Users_{Guid.NewGuid():N}").Options;
        await using var db = new AppDbContext(options);
        db.AuthUsers.AddRange(
            new AuthUser { Id = "u-a1", Name = "A1", Email = "a1@factory.test", Role = HeimdallRoles.Technician },
            new AuthUser { Id = "u-a2", Name = "A2", Email = "a2@factory.test", Role = HeimdallRoles.Engineer },
            new AuthUser { Id = "u-b1", Name = "B1", Email = "b1@factory.test", Role = HeimdallRoles.Technician },
            new AuthUser { Id = "u-admin", Name = "Admin", Email = "admin@factory.test", Role = HeimdallRoles.EngineeringAdmin });
        db.AuthOrganizations.AddRange(
            new AuthOrganization { Id = "org-a", Name = "Line A" },
            new AuthOrganization { Id = "org-b", Name = "Line B" });
        db.AuthMembers.AddRange(
            new AuthMember { Id = "m1", OrganizationId = "org-a", UserId = "u-a1" },
            new AuthMember { Id = "m2", OrganizationId = "org-a", UserId = "u-a2" },
            new AuthMember { Id = "m3", OrganizationId = "org-b", UserId = "u-b1" });
        await db.SaveChangesAsync();

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(o =>
        {
            o.AddPlantScopePolicies();
            o.AddPolicy(AuthorizationPolicies.ItAdministration, p => p.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.ItAdmin, HeimdallRoles.ItSiteAdmin));
            o.AddPolicy(AuthorizationPolicies.EngineeringAdministration, p => p.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.EngineeringAdmin, HeimdallRoles.PlantEngineeringManager, HeimdallRoles.SeniorEngineeringManager));
        });
        var authorization = services.BuildServiceProvider().GetRequiredService<IAuthorizationService>();

        var controller = new AuthController(new BackendFeatureFlags())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(role, null, callerId) } }
        };
        var ok = Assert.IsType<OkObjectResult>(await controller.GetUsers(db, authorization));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        return json.RootElement.GetProperty("users").EnumerateArray()
            .Select(u => u.GetProperty("id").GetString()!)
            .OrderBy(id => id)
            .ToList();
    }

    [Theory]
    [InlineData("u-a1", HeimdallRoles.Technician)]
    [InlineData("u-b1", HeimdallRoles.Technician)]
    [InlineData("u-loner", HeimdallRoles.User)]
    [InlineData("u-admin", HeimdallRoles.SystemAdmin)]
    [InlineData("u-admin", HeimdallRoles.ItAdmin)]
    [InlineData("u-admin", HeimdallRoles.EngineeringAdmin)]
    [InlineData("u-admin", HeimdallRoles.PlantDirector)]
    public async Task UserDirectory_IsGlobal_ForEverySignedInUser(string callerId, string role)
    {
        // Owner decision: every signed-in user may list all users, across organizations - also a
        // caller who is a member of no organization at all.
        Assert.Equal(new[] { "u-a1", "u-a2", "u-admin", "u-b1" }, await VisibleUsersAsync(callerId, role));
    }

    [Fact]
    public async Task UserDirectory_ListsEachUsersOrganizations()
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"UserOrgs_{Guid.NewGuid():N}").Options;
        await using var db = new AppDbContext(options);
        db.AuthUsers.AddRange(
            new AuthUser { Id = "u-1", Name = "One", Email = "one@factory.test", Role = HeimdallRoles.Technician },
            new AuthUser { Id = "u-2", Name = "Two", Email = "two@factory.test", Role = null });
        db.AuthOrganizations.AddRange(new AuthOrganization { Id = "org-a", Name = "Line A" }, new AuthOrganization { Id = "org-b", Name = "Line B" });
        db.AuthMembers.AddRange(
            new AuthMember { Id = "m1", OrganizationId = "org-a", UserId = "u-1" },
            new AuthMember { Id = "m2", OrganizationId = "org-b", UserId = "u-1" });
        await db.SaveChangesAsync();
        var controller = new AuthController(new BackendFeatureFlags())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = Principal(HeimdallRoles.Operator, null, "u-2") } }
        };

        var ok = Assert.IsType<OkObjectResult>(await controller.GetUsers(db));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(ok.Value));
        var users = json.RootElement.GetProperty("users").EnumerateArray().ToDictionary(u => u.GetProperty("id").GetString()!);

        Assert.Equal("one@factory.test", users["u-1"].GetProperty("email").GetString());
        Assert.Equal(HeimdallRoles.Technician, users["u-1"].GetProperty("role").GetString());
        Assert.Equal(new[] { "Line A", "Line B" }, users["u-1"].GetProperty("organizations").EnumerateArray().Select(o => o.GetProperty("name").GetString()));
        Assert.Empty(users["u-2"].GetProperty("organizations").EnumerateArray());
    }

    [Fact]
    public async Task OrganizationDirectory_ShowsOnlyOwnOrganizations_ToNonAdministrators()
    {
        Assert.Equal(new[] { "org-a" }, await VisibleOrganizationsAsync("u-a", HeimdallRoles.Technician));
    }

    [Theory]
    [InlineData(HeimdallRoles.SystemAdmin)]
    [InlineData(HeimdallRoles.HeimdallAdmin)]
    [InlineData(HeimdallRoles.Admin)]
    [InlineData(HeimdallRoles.PlantDirector)]
    public async Task OrganizationDirectory_ShowsEveryOrganization_ToPlatformAdministrators(string role)
    {
        Assert.Equal(new[] { "org-a", "org-b" }, await VisibleOrganizationsAsync("u-admin", role));
    }

    [Theory]
    [InlineData(HeimdallRoles.EngineeringAdmin)]
    [InlineData(HeimdallRoles.ItAdmin)]
    public async Task OrganizationDirectory_TreatsOtherAdminRolesAsTenantScoped(string role)
    {
        // "admin" in the role name does not make a platform administrator: only the
        // SystemAdministration policy does. A non-member therefore sees no organization.
        Assert.Empty(await VisibleOrganizationsAsync("u-admin", role));
    }
}
