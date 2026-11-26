using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Owner decision 2026-11-26: controls engineers have telemetry rights by default, telemetry templates included. The
/// templates used to be the platform-wide system setting <c>TelemetryTemplates</c> (SystemAdministration only); they are
/// now kept per organisation, read by every member and replaced under <c>EndpointConfigManagement</c> (the policy of
/// the other telemetry configuration: metrics, bindings, agent telemetry config), which the controls engineer holds.
/// Lua scripts and remote execution stay out of reach.
/// </summary>
public class TelemetryTemplatesTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public TelemetryTemplatesTests(CustomWebApplicationFactory factory) => _factory = factory;

    private sealed class Factory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
        public Task<AppDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(new AppDbContext(options));
    }

    private static Factory NewDb() => new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static TelemetryTemplatesController Controller(IDbContextFactory<AppDbContext> factory, string? orgId) => new(factory, NullLogger<TelemetryTemplatesController>.Instance)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(
                    orgId == null ? [new Claim(ClaimTypes.Name, "ce")] : [new Claim(ClaimTypes.Name, "ce"), new Claim(TenantScopeMiddleware.OrgClaimType, orgId)], "test"))
            }
        }
    };

    private static JsonElement Json(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static string[] RecipeIds(ActionResult<JsonElement> result)
    {
        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var element = Assert.IsType<JsonElement>(ok.Value);
        return element.EnumerateArray().Select(t => t.GetProperty("recipeId").GetString()!).ToArray();
    }

    private static ClaimsPrincipal ControlsEngineer() => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, "u-ce"), new Claim(ClaimTypes.Role, HeimdallRoles.ControlsEngineer)], "Test"));

    private async Task<bool> ControlsEngineerHoldsAsync(string policy) =>
        (await _factory.Services.GetRequiredService<IAuthorizationService>().AuthorizeAsync(ControlsEngineer(), policy)).Succeeded;

    [Fact]
    public void Reads_NeedASession_WritesEndpointConfigManagement()
    {
        Assert.Null(typeof(TelemetryTemplatesController).GetMethod(nameof(TelemetryTemplatesController.Get))!.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.Equal(AuthorizationPolicies.EndpointConfigManagement,
            typeof(TelemetryTemplatesController).GetMethod(nameof(TelemetryTemplatesController.Put))!.GetCustomAttribute<AuthorizeAttribute>()!.Policy);
        Assert.NotNull(typeof(TelemetryTemplatesController).GetMethod(nameof(TelemetryTemplatesController.Put))!.GetCustomAttribute<RequestSizeLimitAttribute>());
    }

    /// <summary>The controls engineer's default rights: telemetry configuration yes, Lua and remote execution no.</summary>
    [Fact]
    public async Task ControlsEngineer_HoldsTelemetryConfiguration_ButNotLuaOrRemoteExecution()
    {
        Assert.True(await ControlsEngineerHoldsAsync(AuthorizationPolicies.EndpointConfigManagement));
        Assert.False(await ControlsEngineerHoldsAsync(AuthorizationPolicies.RemoteExecution));
        Assert.False(await ControlsEngineerHoldsAsync(AuthorizationPolicies.EngineeringAdministration));
        Assert.False(await ControlsEngineerHoldsAsync(AuthorizationPolicies.SystemAdministration));
    }

    [Fact]
    public async Task Templates_AreStoredPerOrganisation()
    {
        var db = NewDb();
        Assert.IsType<OkObjectResult>((await Controller(db, "org-a").Put(Json("""[{"recipeId":"custom-tpl-1","name":"Spindle"}]"""), CancellationToken.None)).Result);

        Assert.Equal(["custom-tpl-1"], RecipeIds(await Controller(db, "org-a").Get(CancellationToken.None)));
        Assert.Empty(RecipeIds(await Controller(db, "org-b").Get(CancellationToken.None)));
        Assert.Empty(RecipeIds(await Controller(db, null).Get(CancellationToken.None)));
        await using var check = db.CreateDbContext();
        Assert.Equal(TelemetryTemplatesController.SettingKeyPrefix + "org-a", Assert.Single(await check.SystemSettings.ToListAsync()).Key);
    }

    /// <summary>
    /// Templates saved before, in the platform-wide setting, are offered to an organisation that has none of its own yet,
    /// so they are not lost; its first save copies them into the organisation.
    /// </summary>
    [Fact]
    public async Task AnOrganisationWithoutTemplates_ReadsTheFormerPlatformWideOnes()
    {
        var db = NewDb();
        await using (var seed = db.CreateDbContext())
        {
            seed.SystemSettings.Add(new SystemSetting { Key = TelemetryTemplatesController.LegacySettingKey, Category = TelemetryTemplatesController.LegacySettingKey, ValueJson = """[{"recipeId":"legacy-1"}]""", UpdatedBy = "admin", UpdatedAt = DateTimeOffset.UtcNow });
            await seed.SaveChangesAsync();
        }

        Assert.Equal(["legacy-1"], RecipeIds(await Controller(db, "org-a").Get(CancellationToken.None)));
        Assert.IsType<OkObjectResult>((await Controller(db, "org-a").Put(Json("""[{"recipeId":"own-1"}]"""), CancellationToken.None)).Result);
        Assert.Equal(["own-1"], RecipeIds(await Controller(db, "org-a").Get(CancellationToken.None)));
        Assert.Equal(["legacy-1"], RecipeIds(await Controller(db, "org-b").Get(CancellationToken.None)));
    }

    [Fact]
    public async Task Put_RefusesInvalidLists_AndCallersWithoutOrganisation()
    {
        var db = NewDb();
        Assert.IsType<BadRequestObjectResult>((await Controller(db, null).Put(Json("""[{"recipeId":"a"}]"""), CancellationToken.None)).Result);
        foreach (var bad in new[]
        {
            """{"recipeId":"a"}""",
            """["a"]""",
            """[{"name":"no id"}]""",
            """[{"recipeId":""}]""",
            """[{"recipeId":"a"},{"recipeId":"a"}]""",
            $$"""[{"recipeId":"{{new string('x', 129)}}"}]""",
            "[" + string.Join(',', Enumerable.Range(0, TelemetryTemplatesController.MaxTemplates + 1).Select(i => $$"""{"recipeId":"t-{{i}}"}""")) + "]",
        })
        {
            Assert.IsType<BadRequestObjectResult>((await Controller(db, "org-a").Put(Json(bad), CancellationToken.None)).Result);
        }
    }
}
