using System.Net;
using System.Net.Http.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Security group mappings carry their provenance (ticket, source system, requester, approver,
/// reason); automation keys write them for their organization only and never grant platform administration.
/// </summary>
public class SecurityGroupMappingProvenanceTests : IClassFixture<CustomWebApplicationFactory>
{
    private readonly CustomWebApplicationFactory _factory;

    public SecurityGroupMappingProvenanceTests(CustomWebApplicationFactory factory) => _factory = factory;

    private async Task<string> KeyAsync(string? organizationId, params string[] scopes)
    {
        using var scope = _factory.Services.CreateScope();
        var service = scope.ServiceProvider.GetRequiredService<IAutomationApiKeyService>();
        return (await service.CreateAsync(new AutomationApiKeyCreateRequest("Jira", null, "Jira", scopes, organizationId, null, "u-it"))).RawKey;
    }

    private HttpRequestMessage Send(HttpMethod method, string path, string key, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        request.Headers.Add(AutomationApiKeyDefaults.HeaderName, key);
        if (body != null) request.Content = JsonContent.Create(body);
        return request;
    }

    private async Task<AppDbContext> DbAsync() =>
        await _factory.Services.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();

    [Fact]
    public async Task AutomationUpsert_StoresProvenance_ForcesKeyOrganization_AndAudits()
    {
        // A platform key creates the first mapping of a group for an organisation (security review r10 A3-7).
        var key = await KeyAsync(null, AutomationApiScopes.SecurityGroupsWrite);
        var client = _factory.CreateClient();
        var body = new
        {
            organizationId = "org-prov",
            identityProvider = "EntraID",
            groupIdentifier = "grp-prov-1",
            displayName = "Battery Line Engineers",
            mappedRole = HeimdallRoles.ControlsEngineer,
            ticketId = "JIRA-4819",
            requestedBy = "sally@plant.test",
            approvedBy = "lead.it@plant.test",
            reason = "Line commissioning"
        };

        var created = await client.SendAsync(Send(HttpMethod.Post, "/api/v1/automation/security-groups/mappings", key, body));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var updated = await client.SendAsync(Send(HttpMethod.Post, "/api/v1/automation/security-groups/mappings", key, body with { }));
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);

        await using var db = await DbAsync();
        var mapping = await db.SecurityGroupMappings.SingleAsync(m => m.GroupIdentifier == "grp-prov-1");
        Assert.Equal("org-prov", mapping.OrganizationId);
        Assert.Equal("JIRA-4819", mapping.SourceTicketId);
        Assert.Equal("Jira", mapping.SourceSystem);
        Assert.Equal("sally@plant.test", mapping.RequestedBy);
        Assert.Equal("lead.it@plant.test", mapping.ApprovedBy);
        Assert.Equal("Line commissioning", mapping.Reason);
        var audits = await db.AuditLogs.Where(a => a.EntityId == mapping.Id.ToString()).ToListAsync();
        Assert.Contains(audits, a => a.Action == "AUTOMATION_CREATE" && a.UserId.StartsWith("automation-key:"));
        Assert.Contains(audits, a => a.Action == "AUTOMATION_UPDATE");
    }

    [Fact]
    public async Task AutomationWrites_RefusePlatformRolesAndOtherOrganizations()
    {
        var key = await KeyAsync("org-prov-2", AutomationApiScopes.SecurityGroupsWrite);
        var client = _factory.CreateClient();

        var escalation = await client.SendAsync(Send(HttpMethod.Post, "/api/v1/automation/security-groups/mappings", key,
            new { groupIdentifier = "grp-esc", displayName = "x", mappedRole = HeimdallRoles.SystemAdmin }));
        Assert.Equal(HttpStatusCode.BadRequest, escalation.StatusCode);

        var unknownRole = await client.SendAsync(Send(HttpMethod.Post, "/api/v1/automation/security-groups/mappings", key,
            new { groupIdentifier = "grp-esc", displayName = "x", mappedRole = "root" }));
        Assert.Equal(HttpStatusCode.BadRequest, unknownRole.StatusCode);

        var otherOrg = await client.SendAsync(Send(HttpMethod.Post, "/api/v1/automation/security-groups/mappings", key,
            new { groupIdentifier = "grp-esc", displayName = "x", mappedRole = HeimdallRoles.Engineer, organizationId = "org-other" }));
        Assert.Equal(HttpStatusCode.Forbidden, otherOrg.StatusCode);

        Guid foreignId;
        Guid adminId;
        await using (var db = await DbAsync())
        {
            var foreign = new SecurityGroupMapping { GroupIdentifier = "grp-foreign", DisplayName = "f", MappedRole = HeimdallRoles.Engineer, OrganizationId = "org-other" };
            var admin = new SecurityGroupMapping { GroupIdentifier = "grp-admins", DisplayName = "a", MappedRole = HeimdallRoles.Admin, OrganizationId = "org-prov-2" };
            db.SecurityGroupMappings.AddRange(foreign, admin);
            await db.SaveChangesAsync();
            foreignId = foreign.Id;
            adminId = admin.Id;
        }

        Assert.Equal(HttpStatusCode.NotFound, (await client.SendAsync(Send(HttpMethod.Delete, $"/api/v1/automation/security-groups/mappings/{foreignId}", key))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Send(HttpMethod.Delete, $"/api/v1/automation/security-groups/mappings/{adminId}", key))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(Send(HttpMethod.Patch, $"/api/v1/automation/security-groups/mappings/{adminId}", key, new { isEnabled = false }))).StatusCode);
    }

    [Fact]
    public async Task AutomationPatch_UpdatesProvenance()
    {
        var key = await KeyAsync("org-prov-3", AutomationApiScopes.SecurityGroupsWrite);
        Guid id;
        await using (var db = await DbAsync())
        {
            var mapping = new SecurityGroupMapping { GroupIdentifier = "grp-p", DisplayName = "p", MappedRole = HeimdallRoles.Engineer, OrganizationId = "org-prov-3" };
            db.SecurityGroupMappings.Add(mapping);
            await db.SaveChangesAsync();
            id = mapping.Id;
        }
        var response = await _factory.CreateClient().SendAsync(Send(HttpMethod.Patch, $"/api/v1/automation/security-groups/mappings/{id}", key,
            new { isEnabled = false, ticketId = "CHG-1", approvedBy = "boss" }));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var check = await DbAsync();
        var stored = await check.SecurityGroupMappings.SingleAsync(m => m.Id == id);
        Assert.False(stored.IsEnabled);
        Assert.Equal("CHG-1", stored.SourceTicketId);
        Assert.Equal("boss", stored.ApprovedBy);
    }

    [Fact]
    public async Task SessionCreate_OnlyPlatformAdminsMapPlatformRoles_AndRecordsProvenance()
    {
        var factory = TestSupport.NewFactory("sgm");
        SecurityGroupMappingController Controller(System.Security.Claims.ClaimsPrincipal user) =>
            new SecurityGroupMappingController(factory, new MemoryCache(new MemoryCacheOptions()),
                NullLogger<SecurityGroupMappingController>.Instance, MachineGroupWriteScopeTests.BuildAuthorization()).As(user);

        var dto = new SecurityGroupMappingWriteDto { GroupIdentifier = "grp-1", DisplayName = "Admins", MappedRole = HeimdallRoles.HeimdallAdmin, SourceTicketId = "CHG-9" };
        var itAdmin = TestSupport.Caller("org-a", "u-it", HeimdallRoles.ItAdmin);
        Assert.IsType<BadRequestObjectResult>(await Controller(itAdmin).Create(dto));

        Assert.IsType<CreatedAtActionResult>(await Controller(TestSupport.PlatformAdmin()).Create(dto));
        await using var db = factory.CreateDbContext();
        var stored = await db.SecurityGroupMappings.SingleAsync();
        Assert.Equal("CHG-9", stored.SourceTicketId);
        Assert.Equal(SecurityGroupMappingController.ManualSourceSystem, stored.SourceSystem);
        Assert.Single(db.AuditLogs.Where(a => a.Action == "CREATE"));

        var downgrade = new SecurityGroupMappingWriteDto { GroupIdentifier = "grp-1", DisplayName = "Admins", MappedRole = HeimdallRoles.Engineer };
        // A mapping outside the tenant IT administrator's organization is not even visible.
        Assert.IsType<NotFoundResult>(await Controller(itAdmin).Update(stored.Id, downgrade));
        var platformMapping = await Controller(TestSupport.PlatformAdmin()).Create(new SecurityGroupMappingWriteDto
        { GroupIdentifier = "grp-2", DisplayName = "Org admins", MappedRole = HeimdallRoles.HeimdallAdmin, OrganizationId = "org-a" });
        var orgMappingId = ((SecurityGroupMapping)((CreatedAtActionResult)platformMapping).Value!).Id;
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Controller(itAdmin).Update(orgMappingId, downgrade)).StatusCode);
    }

    /// <summary>
    /// Review r9 C-1: a tenant IT administrator maps directory groups only to roles below IT and engineering
    /// administration (it could otherwise hand out roles user administration would not let it grant).
    /// </summary>
    [Theory]
    [InlineData(HeimdallRoles.EngineeringAdmin)]
    [InlineData(HeimdallRoles.ItAdmin)]
    [InlineData(HeimdallRoles.ItSiteAdmin)]
    [InlineData(HeimdallRoles.PlantEngineeringManager)]
    [InlineData(HeimdallRoles.SeniorEngineeringManager)]
    public async Task TenantItAdmin_CannotMapAGroupToAnAdministrativeRole(string role)
    {
        var factory = TestSupport.NewFactory("sgm-ceiling");
        SecurityGroupMappingController Controller(System.Security.Claims.ClaimsPrincipal user) =>
            new SecurityGroupMappingController(factory, new MemoryCache(new MemoryCacheOptions()),
                NullLogger<SecurityGroupMappingController>.Instance, MachineGroupWriteScopeTests.BuildAuthorization()).As(user);
        var itAdmin = TestSupport.Caller("org-a", "u-it", HeimdallRoles.ItAdmin);
        var elevated = new SecurityGroupMappingWriteDto { GroupIdentifier = "grp-all-staff", DisplayName = "All staff", MappedRole = role };

        Assert.IsType<BadRequestObjectResult>(await Controller(itAdmin).Create(elevated));
        await using (var db = factory.CreateDbContext()) Assert.Empty(await db.SecurityGroupMappings.ToListAsync());

        // Below the ceiling: fine (the platform administrator maps a group for the organisation first, security review
        // r10 A3-7); and the platform administrator may map the administrative role.
        var own = (SecurityGroupMapping)Assert.IsType<CreatedAtActionResult>(await Controller(TestSupport.PlatformAdmin()).Create(
            new SecurityGroupMappingWriteDto { GroupIdentifier = "grp-all-staff", DisplayName = "All staff", MappedRole = HeimdallRoles.Manager, OrganizationId = "org-a" })).Value!;
        Assert.IsType<OkObjectResult>(await Controller(itAdmin).Update(own.Id,
            new SecurityGroupMappingWriteDto { GroupIdentifier = "grp-all-staff", DisplayName = "All staff", MappedRole = HeimdallRoles.Technician }));
        Assert.IsType<BadRequestObjectResult>(await Controller(itAdmin).Update(own.Id, elevated));
        Assert.IsType<CreatedAtActionResult>(await Controller(TestSupport.PlatformAdmin()).Create(
            new SecurityGroupMappingWriteDto { GroupIdentifier = "grp-admins", DisplayName = "Admins", MappedRole = role, OrganizationId = "org-a" }));
    }

    [Fact]
    public async Task AnOrganisation_ManagesOnlyItsOwnExistingGroupMappings_NeverIntroducesAGroup()
    {
        // Security review r10 A3-7: directory groups cannot be attributed to an organisation (one Entra tenant for the
        // platform), so tenant A could map tenant B's group: B's new sign-ins became members of A and A's role vetoed B's.
        var factory = TestSupport.NewFactory("sgm-own-groups");
        SecurityGroupMappingController Controller(System.Security.Claims.ClaimsPrincipal user) =>
            new SecurityGroupMappingController(factory, new MemoryCache(new MemoryCacheOptions()),
                NullLogger<SecurityGroupMappingController>.Instance, MachineGroupWriteScopeTests.BuildAuthorization()).As(user);
        var itAdminA = TestSupport.Caller("org-a", "u-it-a", HeimdallRoles.ItAdmin);

        // B's group, mapped for B by the platform: A cannot map it, nor any group A does not map yet.
        Assert.IsType<CreatedAtActionResult>(await Controller(TestSupport.PlatformAdmin()).Create(
            new SecurityGroupMappingWriteDto { GroupIdentifier = "grp-b-staff", DisplayName = "B staff", MappedRole = HeimdallRoles.Engineer, OrganizationId = "org-b" }));
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Controller(itAdminA).Create(
            new SecurityGroupMappingWriteDto { GroupIdentifier = "grp-b-staff", DisplayName = "x", MappedRole = HeimdallRoles.User })).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Controller(itAdminA).Create(
            new SecurityGroupMappingWriteDto { GroupIdentifier = "grp-new", DisplayName = "x", MappedRole = HeimdallRoles.User })).StatusCode);

        // A's own group (mapped for A by the platform): A changes the role, adds a second role mapping, but cannot move the
        // mapping to another group.
        var own = (SecurityGroupMapping)Assert.IsType<CreatedAtActionResult>(await Controller(TestSupport.PlatformAdmin()).Create(
            new SecurityGroupMappingWriteDto { GroupIdentifier = "grp-a-staff", DisplayName = "A staff", MappedRole = HeimdallRoles.Engineer, OrganizationId = "org-a" })).Value!;
        Assert.IsType<OkObjectResult>(await Controller(itAdminA).Update(own.Id,
            new SecurityGroupMappingWriteDto { GroupIdentifier = "grp-a-staff", DisplayName = "A staff", MappedRole = HeimdallRoles.Technician }));
        Assert.IsType<CreatedAtActionResult>(await Controller(itAdminA).Create(
            new SecurityGroupMappingWriteDto { GroupIdentifier = "GRP-A-STAFF", DisplayName = "A staff (ops)", MappedRole = HeimdallRoles.Operator }));
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Controller(itAdminA).Update(own.Id,
            new SecurityGroupMappingWriteDto { GroupIdentifier = "grp-b-staff", DisplayName = "A staff", MappedRole = HeimdallRoles.Technician })).StatusCode);

        await using var db = factory.CreateDbContext();
        Assert.DoesNotContain(await db.SecurityGroupMappings.ToListAsync(), m => m.OrganizationId == "org-a" && m.GroupIdentifier != "grp-a-staff" && m.GroupIdentifier != "GRP-A-STAFF");
    }

    [Fact]
    public async Task AnOrganisationsAutomationKey_DoesNotIntroduceAGroup()
    {
        var key = await KeyAsync("org-prov-7", AutomationApiScopes.SecurityGroupsWrite);
        var created = await _factory.CreateClient().SendAsync(Send(HttpMethod.Post, "/api/v1/automation/security-groups/mappings", key,
            new { groupIdentifier = "grp-someone-elses", displayName = "x", mappedRole = HeimdallRoles.Engineer }));
        Assert.Equal(HttpStatusCode.Forbidden, created.StatusCode);
    }

    [Fact]
    public void AutomationKeys_OfAnOrganisation_StayBelowAdministration_PlatformKeysBelowPlatformAdministration()
    {
        var engineeringAdmin = new SecurityGroupMapping { GroupIdentifier = "g", DisplayName = "g", MappedRole = HeimdallRoles.EngineeringAdmin };
        Assert.NotNull(SecurityGroupMappingRules.Validate(engineeringAdmin, mayGrantPlatformAdministration: false, mayGrantAdministration: false));
        Assert.Null(SecurityGroupMappingRules.Validate(engineeringAdmin, mayGrantPlatformAdministration: false, mayGrantAdministration: true));
        var platform = new SecurityGroupMapping { GroupIdentifier = "g", DisplayName = "g", MappedRole = HeimdallRoles.SystemAdmin };
        Assert.NotNull(SecurityGroupMappingRules.Validate(platform, mayGrantPlatformAdministration: false, mayGrantAdministration: true));
    }

    [Fact]
    public async Task SessionMappings_AreScopedToTheTenantItAdministratorsOrganization()
    {
        var factory = TestSupport.NewFactory("sgm-tenant");
        SecurityGroupMappingController Controller(System.Security.Claims.ClaimsPrincipal user) =>
            new SecurityGroupMappingController(factory, new MemoryCache(new MemoryCacheOptions()),
                NullLogger<SecurityGroupMappingController>.Instance, MachineGroupWriteScopeTests.BuildAuthorization()).As(user);
        Guid foreignId;
        await using (var db = factory.CreateDbContext())
        {
            var foreign = new SecurityGroupMapping { GroupIdentifier = "grp-b", DisplayName = "b", MappedRole = HeimdallRoles.Engineer, OrganizationId = "org-b" };
            db.SecurityGroupMappings.Add(foreign);
            // org-a's group, first mapped in the platform scope (security review r10 A3-7: an organisation does not introduce groups).
            db.SecurityGroupMappings.Add(new SecurityGroupMapping { GroupIdentifier = "grp-a", DisplayName = "a (operators)", MappedRole = HeimdallRoles.Operator, OrganizationId = "org-a" });
            await db.SaveChangesAsync();
            foreignId = foreign.Id;
        }
        var itAdmin = TestSupport.Caller("org-a", "u-it", HeimdallRoles.ItAdmin);

        // Writing another organization's mapping would hand its OrgId to the group's members.
        var intoForeign = new SecurityGroupMappingWriteDto { GroupIdentifier = "grp-x", DisplayName = "x", MappedRole = HeimdallRoles.ItAdmin, OrganizationId = "org-b" };
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Controller(itAdmin).Create(intoForeign)).StatusCode);

        var own = new SecurityGroupMappingWriteDto { GroupIdentifier = "grp-a", DisplayName = "a", MappedRole = HeimdallRoles.Engineer };
        var created = (SecurityGroupMapping)Assert.IsType<CreatedAtActionResult>(await Controller(itAdmin).Create(own)).Value!;
        Assert.Equal("org-a", created.OrganizationId);

        var listed = (IEnumerable<SecurityGroupMapping>)Assert.IsType<OkObjectResult>(await Controller(itAdmin).GetAll()).Value!;
        Assert.Contains(created.Id, listed.Select(m => m.Id));
        Assert.All(listed, m => Assert.Equal("org-a", m.OrganizationId));
        Assert.IsType<NotFoundResult>(await Controller(itAdmin).Delete(foreignId));
        Assert.IsType<NotFoundResult>(await Controller(itAdmin).Update(foreignId, own));
        Assert.Equal(3, ((IEnumerable<SecurityGroupMapping>)Assert.IsType<OkObjectResult>(await Controller(TestSupport.PlatformAdmin()).GetAll()).Value!).Count());

        var noOrganization = TestSupport.Caller(null, "u-it2", HeimdallRoles.ItAdmin);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await Controller(noOrganization).Create(own)).StatusCode);
    }

    /// <summary>
    /// The session controller records the signed-in administrator as requester and approver, whatever the body
    /// says (the BFF used to force this; the browser now calls the backend directly). An update keeps the stored
    /// requester and records the caller as approver.
    /// </summary>
    [Fact]
    public async Task SessionWrites_RecordTheCallerAsRequesterAndApprover_NotTheBody()
    {
        var factory = TestSupport.NewFactory("sgm-provenance");
        SecurityGroupMappingController Controller(System.Security.Claims.ClaimsPrincipal user) =>
            new SecurityGroupMappingController(factory, new MemoryCache(new MemoryCacheOptions()),
                NullLogger<SecurityGroupMappingController>.Instance, MachineGroupWriteScopeTests.BuildAuthorization()).As(user);
        var creator = TestSupport.Caller("org-a", "u-it", HeimdallRoles.ItAdmin);
        ((System.Security.Claims.ClaimsIdentity)creator.Identity!).AddClaim(new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Email, "it@plant.test"));
        // org-a's group, first mapped in the platform scope (security review r10 A3-7).
        await using (var seed = factory.CreateDbContext())
        {
            seed.SecurityGroupMappings.Add(new SecurityGroupMapping { GroupIdentifier = "grp-p", DisplayName = "p (operators)", MappedRole = HeimdallRoles.Operator, OrganizationId = "org-a" });
            await seed.SaveChangesAsync();
        }

        var created = (SecurityGroupMapping)Assert.IsType<CreatedAtActionResult>(await Controller(creator).Create(new SecurityGroupMappingWriteDto
        {
            GroupIdentifier = "grp-p",
            DisplayName = "p",
            MappedRole = HeimdallRoles.Engineer,
            RequestedBy = "the.ceo@plant.test",
            ApprovedBy = "the.ciso@plant.test"
        })).Value!;
        Assert.Equal(("it@plant.test", "it@plant.test", SecurityGroupMappingController.ManualSourceSystem),
            (created.RequestedBy, created.ApprovedBy, created.SourceSystem));

        // Without an e-mail claim the caller's name (here its id) is recorded; the requester and a given source system stay.
        var approver = TestSupport.Caller("org-a", "u-it2", HeimdallRoles.ItAdmin);
        Assert.IsType<OkObjectResult>(await Controller(approver).Update(created.Id, new SecurityGroupMappingWriteDto
        {
            GroupIdentifier = "grp-p",
            DisplayName = "p",
            MappedRole = HeimdallRoles.Engineer,
            IsEnabled = false,
            SourceSystem = "ServiceNow",
            RequestedBy = "someone@plant.test",
            ApprovedBy = "someone@plant.test"
        }));
        await using var db = factory.CreateDbContext();
        var stored = await db.SecurityGroupMappings.SingleAsync(m => m.Id == created.Id);
        Assert.Equal(("it@plant.test", "u-it2", "ServiceNow", false), (stored.RequestedBy, stored.ApprovedBy, stored.SourceSystem, stored.IsEnabled));
    }
}
