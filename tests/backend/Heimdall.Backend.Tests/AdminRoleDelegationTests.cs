using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The admin role delegation setting reads as off when it was never saved, in the settings
/// endpoint, the effective read and the claims transformer alike.
/// </summary>
public class AdminRoleDelegationTests
{
    private static AdminRoleDelegationController Controller(TestDbContextFactory factory, IMemoryCache? cache = null) =>
        new(factory, NullLogger<AdminRoleDelegationController>.Instance, cache);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{\"heimdallAdminIsPseudoItAdmin\":\"true\"}")]
    public void Parse_MissingOrMalformed_IsOff(string? json)
    {
        var settings = AdminRoleDelegationSettings.Parse(json);
        Assert.False(settings.HeimdallAdminIsPseudoItAdmin);
        Assert.False(settings.AllowEngineeringAdminUserCreation);
    }

    [Fact]
    public void Parse_AcceptsCamelAndPascalCase()
    {
        Assert.True(AdminRoleDelegationSettings.Parse("{\"heimdallAdminIsPseudoItAdmin\":true}").HeimdallAdminIsPseudoItAdmin);
        Assert.True(AdminRoleDelegationSettings.Parse("{\"AllowEngineeringAdminUserCreation\":true}").AllowEngineeringAdminUserCreation);
    }

    [Fact]
    public async Task Get_WithoutRow_ReturnsBothOff()
    {
        var result = await Controller(TestSupport.NewFactory()).As(TestSupport.PlatformAdmin()).Get(default);
        var settings = Assert.IsType<AdminRoleDelegationSettings>(Assert.IsType<OkObjectResult>(result.Result).Value);
        Assert.Equal(AdminRoleDelegationSettings.Disabled, settings);
    }

    [Fact]
    public async Task Update_ThenEffective_ReportsApplicabilityPerCaller()
    {
        var factory = TestSupport.NewFactory();
        var cache = new MemoryCache(new MemoryCacheOptions());
        await Controller(factory, cache).As(TestSupport.PlatformAdmin())
            .Update(new AdminRoleDelegationSettings { HeimdallAdminIsPseudoItAdmin = true, AllowEngineeringAdminUserCreation = true }, default);

        var engineeringAdmin = await EffectiveAsync(factory, HeimdallRoles.EngineeringAdmin);
        Assert.True(engineeringAdmin.UserCreationAppliesToCaller);
        Assert.False(engineeringAdmin.PseudoItAdminAppliesToCaller);

        var heimdallAdmin = await EffectiveAsync(factory, HeimdallRoles.HeimdallAdmin);
        Assert.True(heimdallAdmin.PseudoItAdminAppliesToCaller);
        Assert.False(heimdallAdmin.UserCreationAppliesToCaller);

        var engineer = await EffectiveAsync(factory, HeimdallRoles.Engineer);
        Assert.True(engineer.HeimdallAdminIsPseudoItAdmin);
        Assert.False(engineer.PseudoItAdminAppliesToCaller || engineer.UserCreationAppliesToCaller);
    }

    [Fact]
    public async Task Effective_WithoutRow_NothingApplies()
    {
        var effective = await EffectiveAsync(TestSupport.NewFactory(), HeimdallRoles.EngineeringAdmin);
        Assert.False(effective.AllowEngineeringAdminUserCreation);
        Assert.False(effective.UserCreationAppliesToCaller);
    }

    [Fact]
    public async Task ClaimsTransformer_WithoutRow_AddsNoItAdminRole()
    {
        var factory = TestSupport.NewFactory();
        var transformer = new DynamicSecurityGroupClaimsTransformer(factory, new MemoryCache(new MemoryCacheOptions()),
            NullLogger<DynamicSecurityGroupClaimsTransformer>.Instance);
        var principal = await transformer.TransformAsync(TestSupport.Caller(null, "u-ha", HeimdallRoles.HeimdallAdmin));
        Assert.False(principal.IsInRole(HeimdallRoles.ItAdmin));

        await using (var db = factory.CreateDbContext())
        {
            db.SystemSettings.Add(new SystemSetting
            {
                Key = AdminRoleDelegationSettings.SettingKey,
                Category = AdminRoleDelegationSettings.SettingKey,
                ValueJson = new AdminRoleDelegationSettings { HeimdallAdminIsPseudoItAdmin = true }.ToJson()
            });
            await db.SaveChangesAsync();
        }
        var enabledTransformer = new DynamicSecurityGroupClaimsTransformer(factory, new MemoryCache(new MemoryCacheOptions()),
            NullLogger<DynamicSecurityGroupClaimsTransformer>.Instance);
        var elevated = await enabledTransformer.TransformAsync(TestSupport.Caller(null, "u-ha", HeimdallRoles.HeimdallAdmin));
        Assert.True(elevated.IsInRole(HeimdallRoles.ItAdmin));
    }

    private static async Task<EffectiveAdminRoleDelegationDto> EffectiveAsync(TestDbContextFactory factory, string role)
    {
        var result = await Controller(factory).As(TestSupport.Caller("org-a", "u-" + role, role)).GetEffective(default);
        return Assert.IsType<EffectiveAdminRoleDelegationDto>(Assert.IsType<OkObjectResult>(result.Result).Value);
    }
}
