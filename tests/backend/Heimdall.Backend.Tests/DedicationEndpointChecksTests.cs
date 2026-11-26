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
}
