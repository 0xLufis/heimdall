using System.Security.Claims;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Personnel;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Review r9 C-2: the delegation API's machine dedications run the checks of the technician rules (user exists, is a
/// member of the organisation, dedication governance) and leave global machines to the platform scope.
/// </summary>
public class DedicationEndpointChecksTests
{
    private sealed record Seed(Guid OwnMachine, Guid GlobalMachine);

    private static async Task<(DelegationController Controller, AppDbContext Db, Seed Seed)> HostAsync(string role = HeimdallRoles.GroupLeader)
    {
        var name = "dedication-checks-" + Guid.NewGuid().ToString("N");
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options;
        Seed seed;
        await using (var setup = new AppDbContext(options))
        {
            var own = new Machine { Name = "Press A", OrganizationId = "org-a" };
            var global = new Machine { Name = "Shared press", OrganizationId = null, PreferredTechnicianId = "u-keep", PreferredTechnicianName = "Keep" };
            setup.InventoryItems.AddRange(own, global);
            setup.AuthUsers.AddRange(
                new AuthUser { Id = "u-director", Name = "Director", Role = HeimdallRoles.PlantDirector },
                new AuthUser { Id = "u-tech-a", Name = "Tech A", Role = HeimdallRoles.Technician },
                new AuthUser { Id = "u-tech-b", Name = "Tech B", Role = HeimdallRoles.Technician });
            setup.AuthMembers.AddRange(
                new AuthMember { Id = "m-1", OrganizationId = "org-a", UserId = "u-director" },
                new AuthMember { Id = "m-2", OrganizationId = "org-a", UserId = "u-tech-a" },
                new AuthMember { Id = "m-3", OrganizationId = "org-b", UserId = "u-tech-b" });
            setup.TechnicianRules.Add(new TechnicianRule
            {
                Name = "director",
                ScopeType = "machine",
                TargetId = own.Id.ToString(),
                TechnicianId = "u-director",
                TechnicianName = "Director",
                OrganizationId = "org-a",
                AssignedByRole = "person",
                CategoryFilter = "General"
            });
            await setup.SaveChangesAsync();
            seed = new Seed(own.Id, global.Id);
        }

        var db = new AppDbContext(options) { CurrentOrganizationId = "org-a" };
        var http = new DefaultHttpContext { User = TestSupport.Caller("org-a", "u-leader", role) };
        http.Items[TenantScopeMiddleware.ScopeItemKey] = "org-a";
        var controller = new DelegationController(new DelegationRecipeService(db), db) { ControllerContext = new ControllerContext { HttpContext = http } };
        return (controller, db, seed);
    }

    private static DedicationAssignmentRequest Person(string id) => new() { TargetType = "person", TargetId = id, TargetName = id };

    [Fact]
    public async Task GroupLeader_CannotDedicatePlantManagement_OrAnotherOrganisationsUser()
    {
        var (controller, db, seed) = await HostAsync();

        var governance = Assert.IsType<ObjectResult>((await controller.DedicateToMachine(seed.OwnMachine.ToString(), Person("u-director"))).Result);
        Assert.Equal(StatusCodes.Status403Forbidden, governance.StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsAssignableFrom<ObjectResult>(await controller.DedicateUserToMachine("u-director", seed.OwnMachine.ToString())).StatusCode);
        Assert.IsType<BadRequestObjectResult>((await controller.DedicateToMachine(seed.OwnMachine.ToString(), Person("u-tech-b"))).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.DedicateToMachine(seed.OwnMachine.ToString(), Person("u-nobody"))).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.DedicateToMachine(seed.OwnMachine.ToString(),
            new DedicationAssignmentRequest { TargetType = "group", TargetId = Guid.NewGuid().ToString(), TargetName = "x" })).Result);
        // Nor remove the plant director's dedication.
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsAssignableFrom<ObjectResult>(await controller.RemoveMachineDedication(seed.OwnMachine.ToString())).StatusCode);
        Assert.Single(await db.TechnicianRules.AsNoTracking().ToListAsync());

        // An own technician on an own machine is fine.
        Assert.IsType<OkObjectResult>((await controller.DedicateToMachine(seed.OwnMachine.ToString(), Person("u-tech-a"))).Result);
    }

    [Fact]
    public async Task Tenant_CannotDedicateOrClear_AGlobalMachine()
    {
        var (controller, db, seed) = await HostAsync(HeimdallRoles.Manager);

        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.DedicateToMachine(seed.GlobalMachine.ToString(), Person("u-tech-a")));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.RemoveMachineDedication(seed.GlobalMachine.ToString()));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.DedicateUserToMachine("u-tech-a", seed.GlobalMachine.ToString()));

        var global = await db.InventoryItems.OfType<Machine>().AsNoTracking().IgnoreQueryFilters().SingleAsync(m => m.Id == seed.GlobalMachine);
        Assert.Equal("u-keep", global.PreferredTechnicianId);
    }

    [Fact]
    public async Task RecipeBasedDedications_RunTheDedicationGovernance()
    {
        // Security review r10 A3-8: dedications through a machine group, a recipe's primary user and personnel-group
        // membership checked membership only, so a group leader dedicated the plant director, which the machine routes refuse.
        var (controller, db, _) = await HostAsync();
        var line = new MachineGroup { Id = Guid.NewGuid(), Name = "Line A", GroupType = Heimdall.Contracts.Enums.MachineGroupType.Line, OrganizationId = "org-a", MachineIdsJson = "[]" };
        var team = new PersonnelGroup { Id = Guid.NewGuid(), Name = "Team A", OrganizationId = "org-a" };
        db.MachineGroups.Add(line);
        db.PersonnelGroups.Add(team);
        await db.SaveChangesAsync();

        var viaGroup = await controller.DedicateToMachineGroup(new MachineGroupDedicationRequest { MachineGroupId = line.Id, TargetType = "person", TargetId = "u-director" });
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(viaGroup.Result).StatusCode);
        var viaRecipe = await controller.CreateOrUpdateRecipe(new DelegationRecipeDto { Name = "r", PrimaryUserId = "u-director", MachineGroupIds = { line.Id } });
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(viaRecipe.Result).StatusCode);
        var foreignFallback = await controller.CreateOrUpdateRecipe(new DelegationRecipeDto { Name = "r2", OnCallFallbackUserId = "u-tech-b", MachineGroupIds = { line.Id } });
        Assert.IsType<BadRequestObjectResult>(foreignFallback.Result);
        var viaTeam = await controller.AddPersonnelGroupMember(team.Id, new PersonnelGroupMemberRequest { UserId = "u-director" });
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(viaTeam.Result).StatusCode);
        Assert.Empty(await db.DelegationRecipes.AsNoTracking().ToListAsync());
        Assert.Empty(await db.PersonnelGroupMembers.AsNoTracking().ToListAsync());

        // An own technician is fine on every path.
        Assert.IsType<OkObjectResult>((await controller.DedicateToMachineGroup(new MachineGroupDedicationRequest { MachineGroupId = line.Id, TargetType = "person", TargetId = "u-tech-a" })).Result);
        Assert.IsType<OkObjectResult>((await controller.AddPersonnelGroupMember(team.Id, new PersonnelGroupMemberRequest { UserId = "u-tech-a" })).Result);
    }
}
