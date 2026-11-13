using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using App.Backend.Api.Controllers.V1;
using App.Backend.Api.Dtos;
using App.Backend.Api.Security;
using App.Contracts.Security;
using App.Infrastructure.Security;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace App.Backend.Tests;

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
}
