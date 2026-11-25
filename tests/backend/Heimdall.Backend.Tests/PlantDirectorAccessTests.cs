using System.Reflection;
using System.Security.Claims;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Owner decision 2026-11-16: the plant director reads and writes plant data in every organisation
/// (<see cref="AuthorizationPolicies.PlantWideAccess"/>) but holds no system administration
/// (<see cref="AuthorizationPolicies.SystemAdministration"/>). Checked against the policies Program.cs registers.
/// </summary>
public class PlantDirectorAccessTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public PlantDirectorAccessTests(CustomWebApplicationFactory factory) => _factory = factory;

    private static ClaimsPrincipal PlantDirector(string? organizationId = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.NameIdentifier, "u-director"), new(ClaimTypes.Role, HeimdallRoles.PlantDirector) };
        if (organizationId != null) claims.Add(new Claim(TenantScopeMiddleware.OrgClaimType, organizationId));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Test"));
    }

    private IAuthorizationService Authorization => _factory.Services.GetRequiredService<IAuthorizationService>();

    private async Task<bool> HoldsAsync(string policy) => (await Authorization.AuthorizeAsync(PlantDirector(), policy)).Succeeded;

    [Theory]
    [InlineData(AuthorizationPolicies.PlantWideAccess)]
    [InlineData(AuthorizationPolicies.MaintenanceOperations)]        // tickets, tasks
    [InlineData(AuthorizationPolicies.EndpointConfigManagement)]     // machines, machine groups, alert rules, templates, inventory, telemetry configuration
    [InlineData(AuthorizationPolicies.EngineeringAdministration)]    // Lua scripts and schedules, platform-managed machine groups
    [InlineData(AuthorizationPolicies.RemoteExecution)]              // running Lua scripts
    [InlineData(AuthorizationPolicies.FunctionalSettingsManagement)] // ticket templates, task tracker connections
    [InlineData(AuthorizationPolicies.DelegationManagement)]
    [InlineData(AuthorizationPolicies.SkillsManagement)]
    [InlineData(AuthorizationPolicies.ComponentManagement)]          // inventory, parts catalogue
    [InlineData(AuthorizationPolicies.EscalationMatrixManagement)]
    [InlineData(AuthorizationPolicies.OrganizationManagement)]
    [InlineData(AuthorizationPolicies.LineStopRequest)]
    public async Task PlantDirector_HoldsEveryPlantDataPolicy(string policy) => Assert.True(await HoldsAsync(policy));

    [Theory]
    [InlineData(AuthorizationPolicies.SystemAdministration)]
    [InlineData(AuthorizationPolicies.ItAdministration)]
    [InlineData(AuthorizationPolicies.PluginManagement)]
    [InlineData(AuthorizationPolicies.AutomationSecurityGroupsRead)]
    [InlineData(AuthorizationPolicies.AutomationSecurityGroupsWrite)]
    [InlineData(AuthorizationPolicies.AutomationSecurityGroupsEvaluate)]
    public async Task PlantDirector_HoldsNoSystemAdministrationPolicy(string policy) => Assert.False(await HoldsAsync(policy));

    [Fact]
    public void RoleSets_SeparatePlantWideAccessFromSystemAdministration()
    {
        Assert.DoesNotContain(HeimdallRoles.PlantDirector, HeimdallRoles.PlatformAdministration);
        Assert.Contains(HeimdallRoles.PlantDirector, HeimdallRoles.PlantWideAccess);
        Assert.All(HeimdallRoles.PlatformAdministration, r => Assert.Contains(r, HeimdallRoles.PlantWideAccess));
    }

    /// <summary>
    /// Every action of the system administration controllers is refused: system settings, authentication /
    /// delegation settings, PKI and trust store, automation API keys, security group mappings, directory
    /// integration, logging and ingestion administration, plugin registration (countersigning) and push.
    /// </summary>
    [Theory]
    [InlineData(typeof(SystemSettingsController))]
    [InlineData(typeof(CertificateManagementController))]
    [InlineData(typeof(AutomationApiKeyController))]
    [InlineData(typeof(SecurityGroupMappingController))]
    [InlineData(typeof(ActiveDirectoryController))]
    [InlineData(typeof(LoggingAdminController))]
    [InlineData(typeof(MqttIngestionAdminController))]
    [InlineData(typeof(PluginController))]
    [InlineData(typeof(AdminRoleDelegationController))]
    public async Task PlantDirector_IsRefused_OnEverySystemAdministrationAction(Type controller)
    {
        var classPolicies = controller.GetCustomAttributes<AuthorizeAttribute>(inherit: true).Select(a => a.Policy).ToList();
        var actions = controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly)
            .Where(m => m.GetCustomAttributes<HttpMethodAttribute>(inherit: true).Any())
            .ToList();
        Assert.NotEmpty(actions);

        var open = new List<string>();
        foreach (var action in actions)
        {
            if (action.GetCustomAttribute<AllowAnonymousAttribute>() != null)
            {
                // Public by design (CRL / OCSP, kiosk enrolment, ...): not an administration surface.
                continue;
            }
            var policies = classPolicies.Concat(action.GetCustomAttributes<AuthorizeAttribute>(inherit: true).Select(a => a.Policy))
                .Where(p => !string.IsNullOrEmpty(p)).Select(p => p!).ToList();
            var refused = false;
            foreach (var policy in policies)
            {
                if (!await HoldsAsync(policy)) { refused = true; break; }
            }
            if (!refused) open.Add($"{controller.Name}.{action.Name}");
        }

        // What the delegation switches mean for the caller: two booleans, open to every signed-in user by design.
        open.Remove($"{nameof(AdminRoleDelegationController)}.{nameof(AdminRoleDelegationController.GetEffective)}");
        Assert.True(open.Count == 0, "Open to the plant director: " + string.Join(", ", open));
    }

    [Fact]
    public async Task PlantDirector_IsNotTenantScoped()
    {
        // Member of no organisation, or with an active one: the scope stays "every organisation".
        Assert.Null(await TenantScopeMiddleware.ResolveScopeAsync(PlantDirector(), Authorization));
        Assert.Null(await TenantScopeMiddleware.ResolveScopeAsync(PlantDirector("org-a"), Authorization));
    }

    [Fact]
    public async Task PlantDirector_WritesMachineGroupsOfEveryOrganisation_WithoutBeingAMember()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"Director_{Guid.NewGuid():N}").Options);
        var lineA = Guid.NewGuid();
        var lineB = Guid.NewGuid();
        var fleet = Guid.NewGuid();
        db.AuthOrganizations.AddRange(new AuthOrganization { Id = "org-a", Name = "Line A" }, new AuthOrganization { Id = "org-b", Name = "Line B" });
        db.MachineGroups.AddRange(
            new MachineGroup { Id = lineA, Name = "Line A", GroupType = MachineGroupType.Line, OrganizationId = "org-a", MachineIdsJson = "[]" },
            new MachineGroup { Id = lineB, Name = "Line B", GroupType = MachineGroupType.Line, OrganizationId = "org-b", MachineIdsJson = "[]" },
            new MachineGroup { Id = fleet, Name = "Fleet", GroupType = MachineGroupType.Technological, OrganizationId = null, MachineIdsJson = "[]" });
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();

        var controller = new MachineGroupController(new MachineGroupRepository(db), Authorization)
        {
            ControllerContext = new ControllerContext { HttpContext = new Microsoft.AspNetCore.Http.DefaultHttpContext { User = PlantDirector() } }
        };

        foreach (var (id, name) in new[] { (lineA, "A renamed"), (lineB, "B renamed"), (fleet, "Fleet renamed") })
        {
            var existing = await db.MachineGroups.AsNoTracking().FirstAsync(g => g.Id == id);
            var result = await controller.Update(id, new MachineGroupWriteDto { Name = name, GroupType = existing.GroupType, OrganizationId = existing.OrganizationId, MachineIdsJson = "[]" }, CancellationToken.None);
            Assert.IsType<OkObjectResult>(result.Result);
            db.ChangeTracker.Clear();
            Assert.Equal(name, (await db.MachineGroups.AsNoTracking().FirstAsync(g => g.Id == id)).Name);
        }

        var created = await controller.Create(new MachineGroupWriteDto { Name = "New in B", GroupType = MachineGroupType.Line, OrganizationId = "org-b", MachineIdsJson = "[]" }, CancellationToken.None);
        var dto = Assert.IsType<MachineGroupDto>(Assert.IsType<CreatedAtActionResult>(created.Result).Value);
        Assert.Equal("org-b", dto.OrganizationId);
    }

    [Fact]
    public void PlantDirector_CannotBeMappedFromADirectoryGroup_ByTenantItOrAutomation()
    {
        var mapping = new SecurityGroupMapping { GroupIdentifier = "CN=Directors", DisplayName = "Directors", MappedRole = HeimdallRoles.PlantDirector };
        Assert.NotNull(SecurityGroupMappingRules.Validate(mapping, mayGrantPlatformAdministration: false));
    }
}
