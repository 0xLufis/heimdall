using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Database-backed outside IT automation keys: hashed storage, scopes, organization binding, revocation
/// and the <see cref="AutomationApiKeyDefaults.Scheme"/> authentication scheme on the automation routes.
/// </summary>
public class AutomationApiKeyTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public AutomationApiKeyTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static AutomationApiKeyCreateRequest Request(string? org = "org-a", params string[] scopes) =>
        new("ServiceNow", null, "ServiceNow", scopes, org, null, "u-it");

    [Fact]
    public async Task Create_StoresOnlyTheHash_AndValidateFindsTheKey()
    {
        var factory = TestSupport.NewFactory("keys");
        var service = new AutomationApiKeyService(factory);
        var created = await service.CreateAsync(Request("org-a", AutomationApiScopes.SecurityGroupsRead));

        Assert.StartsWith(AutomationApiKeyDefaults.KeyPrefix, created.RawKey);
        await using (var db = factory.CreateDbContext())
        {
            var stored = await db.AutomationApiKeys.SingleAsync();
            Assert.Equal(AutomationApiKeyService.HashKey(created.RawKey), stored.KeyHash);
            Assert.DoesNotContain(created.RawKey, stored.KeyHash + stored.KeyPrefix);
        }

        var validated = await service.ValidateAsync(created.RawKey);
        Assert.NotNull(validated);
        Assert.NotNull(validated!.LastUsedAt);
        Assert.Null(await service.ValidateAsync(created.RawKey + "x"));
        Assert.Null(await service.ValidateAsync("hmd_other"));
    }

    [Fact]
    public async Task Create_WithoutScopes_GrantsReadAndEvaluateOnly_AndRejectsUnknownScopes()
    {
        var service = new AutomationApiKeyService(TestSupport.NewFactory("keys"));
        var created = await service.CreateAsync(Request("org-a"));
        Assert.Equal(AutomationApiScopes.Default, AutomationApiKeyService.ParseScopes(created.Key.Scopes));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(Request("org-a", "admin")));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(Request("org-a", "*")));
    }

    [Fact]
    public async Task RevokedAndExpiredKeys_AreRejected()
    {
        var clock = new ManualClock(DateTimeOffset.Parse("2026-11-13T00:00:00Z"));
        var factory = TestSupport.NewFactory("keys");
        var service = new AutomationApiKeyService(factory, clock);

        var revoked = await service.CreateAsync(Request("org-a", AutomationApiScopes.SecurityGroupsRead));
        Assert.False(await service.RevokeAsync(revoked.Key.Id, "u-b", "org-b"));
        Assert.True(await service.RevokeAsync(revoked.Key.Id, "u-a", "org-a"));
        Assert.Null(await service.ValidateAsync(revoked.RawKey));

        var expiring = await service.CreateAsync(Request("org-a", AutomationApiScopes.SecurityGroupsRead) with { ExpiresAt = clock.GetUtcNow().AddDays(1) });
        Assert.NotNull(await service.ValidateAsync(expiring.RawKey));
        clock.Advance(TimeSpan.FromDays(2));
        Assert.Null(await service.ValidateAsync(expiring.RawKey));
    }

    [Fact]
    public async Task Controller_BindsKeysToTheCallersOrganization()
    {
        var factory = TestSupport.NewFactory("keys");
        var authorization = MachineGroupWriteScopeTests.BuildAuthorization();
        AutomationApiKeyController Controller(System.Security.Claims.ClaimsPrincipal user) =>
            new AutomationApiKeyController(new AutomationApiKeyService(factory), authorization, NullLogger<AutomationApiKeyController>.Instance).As(user);

        var itAdminA = TestSupport.Caller("org-a", "u-it-a", HeimdallRoles.ItAdmin);
        var forbidden = await Controller(itAdminA).Create(new CreateAutomationApiKeyDto { Name = "Jira", OrganizationId = "org-b" }, default);
        Assert.Equal(403, Assert.IsType<ObjectResult>(forbidden.Result).StatusCode);

        var created = await Controller(itAdminA).Create(new CreateAutomationApiKeyDto { Name = "Jira" }, default);
        var body = Assert.IsType<CreatedAutomationApiKeyDto>(Assert.IsType<ObjectResult>(created.Result).Value);
        Assert.Equal("org-a", body.ApiKey.OrganizationId);
        Assert.False(string.IsNullOrEmpty(body.RawKey));

        var noOrg = await Controller(TestSupport.Caller(null, "u-it", HeimdallRoles.ItAdmin)).Create(new CreateAutomationApiKeyDto { Name = "x" }, default);
        Assert.Equal(403, Assert.IsType<ObjectResult>(noOrg.Result).StatusCode);

        var global = await Controller(TestSupport.PlatformAdmin()).Create(new CreateAutomationApiKeyDto { Name = "Fleet" }, default);
        Assert.Null(Assert.IsType<CreatedAutomationApiKeyDto>(Assert.IsType<ObjectResult>(global.Result).Value).ApiKey.OrganizationId);

        var listB = await Controller(TestSupport.Caller("org-b", "u-it-b", HeimdallRoles.ItAdmin)).List(default);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<AutomationApiKeyDto>>(Assert.IsType<OkObjectResult>(listB.Result).Value));
        var listAll = await Controller(TestSupport.PlatformAdmin()).List(default);
        Assert.Equal(2, Assert.IsAssignableFrom<IReadOnlyList<AutomationApiKeyDto>>(Assert.IsType<OkObjectResult>(listAll.Result).Value).Count);

        Assert.IsType<NotFoundResult>(await Controller(TestSupport.Caller("org-b", "u-it-b", HeimdallRoles.ItAdmin)).Revoke(body.ApiKey.Id, default));
        Assert.IsType<NoContentResult>(await Controller(itAdminA).Revoke(body.ApiKey.Id, default));
    }

    private async Task<string> SeedKeyAsync(string? organizationId, params string[] scopes)
    {
        using var scope = _factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IAutomationApiKeyService>();
        return (await service.CreateAsync(Request(organizationId, scopes))).RawKey;
    }

    private async Task SeedMappingsAsync()
    {
        using var scope = _factory.Services.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        if (await db.SecurityGroupMappings.AnyAsync(m => m.DisplayName == "auth-test")) return;
        db.SecurityGroupMappings.AddRange(
            new SecurityGroupMapping { GroupIdentifier = "grp-a", DisplayName = "auth-test", MappedRole = HeimdallRoles.Engineer, OrganizationId = "org-auth-a" },
            new SecurityGroupMapping { GroupIdentifier = "grp-b", DisplayName = "auth-test", MappedRole = HeimdallRoles.Technician, OrganizationId = "org-auth-b" });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task AutomationRoutes_RequireAValidKeyWithTheScope()
    {
        await SeedMappingsAsync();
        var client = _factory.CreateClient();
        const string route = "/api/v1/automation/security-groups/mappings?organizationId=";

        // No key: the dev administrator fallback of the session scheme does not apply here.
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync(route)).StatusCode);

        var readKey = await SeedKeyAsync("org-auth-a", AutomationApiScopes.SecurityGroupsRead);
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/automation/security-groups/mappings");
        request.Headers.Add(AutomationApiKeyDefaults.HeaderName, readKey);
        var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var list = await response.Content.ReadFromJsonAsync<AutomationMappingListDto>();
        Assert.All(list!.Data, m => Assert.Equal("org-auth-a", m.OrganizationId));
        Assert.Contains(list.Data, m => m.GroupIdentifier == "grp-a");

        // Bearer form is accepted as well.
        var bearer = new HttpRequestMessage(HttpMethod.Get, "/api/v1/automation/security-groups/mappings");
        bearer.Headers.Authorization = new AuthenticationHeaderValue("Bearer", readKey);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(bearer)).StatusCode);

        // Missing scope: 403.
        var evaluate = new HttpRequestMessage(HttpMethod.Post, "/api/v1/automation/security-groups/evaluate")
        {
            Content = JsonContent.Create(new { groupIdentifiers = new[] { "grp-a" } })
        };
        evaluate.Headers.Add(AutomationApiKeyDefaults.HeaderName, readKey);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(evaluate)).StatusCode);

        // Unknown key: 401.
        var unknown = new HttpRequestMessage(HttpMethod.Get, "/api/v1/automation/security-groups/mappings");
        unknown.Headers.Add(AutomationApiKeyDefaults.HeaderName, AutomationApiKeyDefaults.KeyPrefix + "0000");
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(unknown)).StatusCode);
    }

    [Fact]
    public async Task AutomationKey_IsNotAcceptedOnSessionEndpoints()
    {
        var key = await SeedKeyAsync(null, AutomationApiScopes.SecurityGroupsRead);
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/v1/automation-api-keys");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        // Without the key the Test host would run the request as the dev administrator (200).
        Assert.Equal(HttpStatusCode.Unauthorized, (await _factory.CreateClient().SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task Evaluate_ResolvesOnlyMappingsVisibleToTheKey()
    {
        await SeedMappingsAsync();
        var key = await SeedKeyAsync("org-auth-b", AutomationApiScopes.SecurityGroupsEvaluate);
        var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/automation/security-groups/evaluate")
        {
            Content = JsonContent.Create(new { groupIdentifiers = new[] { "grp-a", "grp-b" } })
        };
        request.Headers.Add(AutomationApiKeyDefaults.HeaderName, key);
        var response = await _factory.CreateClient().SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var json = await response.Content.ReadAsStringAsync();
        Assert.Contains(HeimdallRoles.Technician, json);
        Assert.DoesNotContain("\"" + HeimdallRoles.Engineer + "\"", json);
    }

    [Fact]
    public async Task Sync_EnrollsTheUserInTheKeysMappedOrganizations_Additively_AndNeedsTheWriteScope()
    {
        var userId = "u-sync-" + Guid.NewGuid().ToString("N")[..6];
        string Org(string suffix) => $"org-sync-{suffix}-{userId}";
        using (var scope = _factory.Services.CreateScope())
        {
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
            db.AuthUsers.Add(new AuthUser { Id = userId, Email = $"{userId}@factory.corp", Name = "Sync User" });
            db.AuthOrganizations.AddRange(new AuthOrganization { Id = Org("a"), Name = "Line A" }, new AuthOrganization { Id = Org("b"), Name = "Line B" });
            db.AuthMembers.Add(new AuthMember { Id = Guid.NewGuid().ToString("N"), OrganizationId = Org("b"), UserId = userId, Role = "owner" });
            db.SecurityGroupMappings.AddRange(
                new SecurityGroupMapping { GroupIdentifier = $"grp-a-{userId}", DisplayName = "sync", MappedRole = HeimdallRoles.Engineer, OrganizationId = Org("a") },
                new SecurityGroupMapping { GroupIdentifier = $"grp-b-{userId}", DisplayName = "sync", MappedRole = HeimdallRoles.Technician, OrganizationId = Org("b") },
                new SecurityGroupMapping { GroupIdentifier = $"grp-admin-{userId}", DisplayName = "sync", MappedRole = HeimdallRoles.SystemAdmin, OrganizationId = Org("admin") },
                new SecurityGroupMapping { GroupIdentifier = $"grp-gone-{userId}", DisplayName = "sync", MappedRole = HeimdallRoles.Engineer, OrganizationId = Org("gone") });
            await db.SaveChangesAsync();
        }

        HttpRequestMessage Sync(string key, object body)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/automation/security-groups/sync") { Content = JsonContent.Create(body) };
            request.Headers.Add(AutomationApiKeyDefaults.HeaderName, key);
            return request;
        }
        var groups = new[] { $"grp-a-{userId}", $"grp-b-{userId}", $"grp-admin-{userId}", $"grp-gone-{userId}", "grp-unmapped" };
        var client = _factory.CreateClient();

        var readOnly = await SeedKeyAsync(null, AutomationApiScopes.SecurityGroupsRead, AutomationApiScopes.SecurityGroupsEvaluate);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Sync(readOnly, new { userId, groupIdentifiers = groups }))).StatusCode);

        var writer = await SeedKeyAsync(null, AutomationApiScopes.SecurityGroupsWrite);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Sync(writer, new { userId = "nobody", groupIdentifiers = groups }))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(Sync(writer, new { userId, groupIdentifiers = Array.Empty<string>() }))).StatusCode);

        var response = await client.SendAsync(Sync(writer, new { email = $"{userId.ToUpperInvariant()}@FACTORY.CORP", groupIdentifiers = groups, ticketId = "RITM0042" }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = (await response.Content.ReadFromJsonAsync<AutomationMembershipSyncResponseDto>())!;
        Assert.Equal("RITM0042", result.TicketReference);
        var enrolled = result.SyncResult.EnrolledOrganizations.ToDictionary(o => o.OrganizationId);
        Assert.Equal(("member", true), (enrolled[Org("a")].Role, enrolled[Org("a")].IsNew));
        // An existing membership keeps its role; platform administration and unknown organizations are skipped.
        Assert.Equal(("owner", false), (enrolled[Org("b")].Role, enrolled[Org("b")].IsNew));
        Assert.Equal(2, enrolled.Count);
        Assert.Equal(2, result.SyncResult.Skipped.Count);

        // A key bound to an organization only acts on that organization's mappings.
        var boundKey = await SeedKeyAsync(Org("b"), AutomationApiScopes.SecurityGroupsWrite);
        var bound = (await (await client.SendAsync(Sync(boundKey, new { userId, groupIdentifiers = groups }))).Content.ReadFromJsonAsync<AutomationMembershipSyncResponseDto>())!;
        Assert.Equal(new[] { Org("b") }, bound.SyncResult.EnrolledOrganizations.Select(o => o.OrganizationId));

        // Review r9 C-10: another organisation's key neither enrols a member of other organisations nor learns of the
        // account (the 404 of an unknown user).
        var foreignKey = await SeedKeyAsync(Org("c"), AutomationApiScopes.SecurityGroupsWrite);
        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Sync(foreignKey, new { userId, groupIdentifiers = groups }))).StatusCode);

        using var check = _factory.Services.CreateScope();
        await using var verify = await check.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        Assert.Equal(2, await verify.AuthMembers.CountAsync(m => m.UserId == userId));
        Assert.True(await verify.AuditLogs.AnyAsync(a => a.Action == "AUTOMATION_MEMBERSHIP_SYNC" && a.EntityId == userId));
    }

    [PostgresFact]
    public async Task Sync_InsertsBetterAuthMemberRows_OnPostgres()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_membership_sync");
        await using (var db = ScratchPostgresDatabase.Context(database.ConnectionString))
        {
            // The BFF's Better-Auth DDL (Drizzle): role NOT NULL without a default, created_at defaulting to now().
            await db.Database.ExecuteSqlRawAsync("""
                DROP TABLE IF EXISTS auth.member, auth.session, auth."user", auth.organization CASCADE;
                CREATE TABLE auth."user" (id text PRIMARY KEY, name text NOT NULL, email text NOT NULL UNIQUE, role text, permissions text, banned boolean,
                    created_at timestamp NOT NULL DEFAULT now());
                CREATE TABLE auth.organization (id text PRIMARY KEY, name text NOT NULL, slug text UNIQUE, created_at timestamp NOT NULL DEFAULT now());
                CREATE TABLE auth.member (id text PRIMARY KEY, organization_id text NOT NULL REFERENCES auth.organization(id) ON DELETE CASCADE,
                    user_id text NOT NULL REFERENCES auth."user"(id) ON DELETE CASCADE, role text NOT NULL, created_at timestamp NOT NULL DEFAULT now());
                INSERT INTO auth."user" (id, name, email) VALUES ('u1', 'Jane', 'jane@factory.corp');
                INSERT INTO auth.organization (id, name) VALUES ('org-a', 'Line A');
                """);
            db.SecurityGroupMappings.Add(new SecurityGroupMapping { GroupIdentifier = "grp-a", DisplayName = "pg", MappedRole = HeimdallRoles.Engineer, OrganizationId = "org-a" });
            await db.SaveChangesAsync();
        }

        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(database.ConnectionString).UseSnakeCaseNamingConvention().Options);
        var controller = new AutomationSecurityGroupController(factory, new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions()),
            NullLogger<AutomationSecurityGroupController>.Instance).As(new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity("Test")));
        var result = Assert.IsType<OkObjectResult>((await controller.SyncMemberships(
            new AutomationMembershipSyncRequest { UserId = "u1", GroupIdentifiers = { "grp-a" } }, default)).Result);
        Assert.True(((AutomationMembershipSyncResponseDto)result.Value!).SyncResult.EnrolledOrganizations.Single().IsNew);

        await using var check = ScratchPostgresDatabase.Context(database.ConnectionString);
        var member = await check.AuthMembers.SingleAsync();
        Assert.Equal(("org-a", "u1", "member"), (member.OrganizationId, member.UserId, member.Role));
    }
}
