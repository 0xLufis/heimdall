using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Machine;
using Heimdall.Contracts.Personnel;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Organisation-owned catalogues (2026-11 security review, round 2): delegation recipes, component recipes,
/// technician rules and absences belong to the organisation that created them; global rows (no organisation)
/// are read-only for tenants and changed only by platform administrators.
/// </summary>
public class CatalogueOrganizationScopeTests
{
    private static AppDbContext Scoped(TestDbContextFactory factory, string? organizationId)
    {
        var db = factory.CreateDbContext();
        db.CurrentOrganizationId = organizationId;
        return db;
    }

    [Fact]
    public async Task DelegationRecipes_TenantsManageTheirOwn_GlobalOnesOnlyThePlatform()
    {
        var factory = TestSupport.NewFactory("delegation-catalogue");
        Guid global, foreign;
        await using (var platform = Scoped(factory, null))
        {
            var service = new DelegationRecipeService(platform);
            global = (await service.CreateOrUpdateRecipeAsync(new DelegationRecipeDto { Name = "Global" })).Id;
            foreign = (await service.CreateOrUpdateRecipeAsync(new DelegationRecipeDto { Name = "B", OrganizationId = "org-b" })).Id;
        }

        await using var tenant = Scoped(factory, "org-a");
        var tenantService = new DelegationRecipeService(tenant);
        // The body's organisation and id are ignored: a new recipe of org-a.
        var own = await tenantService.CreateOrUpdateRecipeAsync(new DelegationRecipeDto { Id = foreign, Name = "Mine", OrganizationId = "org-b" });
        Assert.NotEqual(foreign, own.Id);
        Assert.Equal(new[] { "Global", "Mine" }, (await tenantService.GetAllRecipesAsync()).Select(r => r.Name).OrderBy(n => n));
        Assert.Equal("org-a", (await tenantService.GetRecipeByIdAsync(own.Id))!.OrganizationId);

        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tenantService.DeleteRecipeAsync(global));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tenantService.CreateOrUpdateRecipeAsync(new DelegationRecipeDto { Id = global, Name = "Hijacked" }));
        Assert.False(await tenantService.DeleteRecipeAsync(foreign));
        Assert.True(await tenantService.DeleteRecipeAsync(own.Id));

        // A recipe cannot point at another organisation's personnel group.
        var foreignGroup = new PersonnelGroup { Id = Guid.NewGuid(), Name = "B crew", OrganizationId = "org-b" };
        await using (var seed = factory.CreateDbContext())
        {
            seed.PersonnelGroups.Add(foreignGroup);
            await seed.SaveChangesAsync();
        }
        await Assert.ThrowsAsync<ArgumentException>(() => tenantService.CreateOrUpdateRecipeAsync(new DelegationRecipeDto { Name = "Steal", PrimaryPersonnelGroupId = foreignGroup.Id }));

        await using var check = factory.CreateDbContext();
        Assert.Equal("Global", (await check.DelegationRecipes.SingleAsync(r => r.Id == global)).Name);
    }

    [Fact]
    public async Task GlobalPersonnelGroups_CannotBeDeletedByTenants()
    {
        var factory = TestSupport.NewFactory("personnel-groups");
        var global = new PersonnelGroup { Id = Guid.NewGuid(), Name = "Plant crew" };
        await using (var seed = factory.CreateDbContext())
        {
            seed.PersonnelGroups.Add(global);
            await seed.SaveChangesAsync();
        }
        await using var tenant = Scoped(factory, "org-a");
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => new DelegationRecipeService(tenant).DeletePersonnelGroupAsync(global.Id));
        await using var platform = Scoped(factory, null);
        Assert.Equal(PersonnelGroupDeleteResult.Deleted, await new DelegationRecipeService(platform).DeletePersonnelGroupAsync(global.Id));
    }

    [Fact]
    public async Task TechnicianRulesAndAbsences_AreOrganisationScoped()
    {
        var factory = TestSupport.NewFactory("technician-catalogue");
        TechnicianRule globalRule;
        ShiftAbsence globalAbsence;
        await using (var platform = Scoped(factory, null))
        {
            var repo = new TechnicianRepository(platform);
            globalRule = await repo.CreateRuleAsync(new TechnicianRule { Name = "Global", TechnicianId = "t-1", TargetId = "Robotics" });
            globalAbsence = await repo.CreateAbsenceAsync(new ShiftAbsence { TechnicianId = "t-1", TechnicianName = "T" });
            await repo.CreateRuleAsync(new TechnicianRule { Name = "B", TechnicianId = "t-2", TargetId = "Laser", OrganizationId = "org-b" });
        }
        Assert.Null(globalRule.OrganizationId);

        await using var tenant = Scoped(factory, "org-a");
        var tenantRepo = new TechnicianRepository(tenant);
        var own = await tenantRepo.CreateRuleAsync(new TechnicianRule { Id = globalRule.Id, Name = "Mine", TechnicianId = "t-3", TargetId = "Welding", OrganizationId = "org-b" });
        Assert.Equal("org-a", own.OrganizationId);
        Assert.NotEqual(globalRule.Id, own.Id);
        Assert.Equal(new[] { "Global", "Mine" }, (await tenantRepo.GetRulesAsync()).Select(r => r.Name).OrderBy(n => n));

        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tenantRepo.UpdateRuleAsync(globalRule.Id, new TechnicianRule { Name = "x", TechnicianId = "t-9" }));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tenantRepo.DeleteRuleAsync(globalRule.Id));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tenantRepo.UpdateAbsenceAsync(globalAbsence.Id, new ShiftAbsence { TechnicianId = "t-9" }));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tenantRepo.DeleteAbsenceAsync(globalAbsence.Id));
        Assert.Equal("org-a", (await tenantRepo.CreateAbsenceAsync(new ShiftAbsence { TechnicianId = "t-3", TechnicianName = "Me" })).OrganizationId);
        Assert.True(await tenantRepo.DeleteRuleAsync(own.Id));

        await using var orphan = Scoped(factory, TenantWriteScope.NoOrganizationScope);
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => new TechnicianRepository(orphan).CreateRuleAsync(new TechnicianRule { Name = "x", TechnicianId = "t" }));
    }

    [Fact]
    public async Task ComponentRecipes_TenantsCreateTheirOwn_CodesAreUniquePerOwner()
    {
        var factory = TestSupport.NewFactory("component-catalogue");
        await using (var platform = Scoped(factory, null))
        {
            var created = await new ComponentController(null!, platform).As(TestSupport.PlatformAdmin()).CreateRecipe(new ComponentRecipeDto { RecipeCode = "DRIVE", Name = "Drive" });
            Assert.Null(Assert.IsType<ComponentRecipeDto>(Assert.IsType<CreatedAtActionResult>(created.Result).Value).OrganizationId);
        }

        await using var tenant = Scoped(factory, "org-a");
        var controller = new ComponentController(null!, tenant).As(TestSupport.Caller("org-a", "u-a", HeimdallRoles.Engineer));
        var own = Assert.IsType<ComponentRecipeDto>(Assert.IsType<CreatedAtActionResult>(
            (await controller.CreateRecipe(new ComponentRecipeDto { RecipeCode = "DRIVE", Name = "Our drive", OrganizationId = "org-b" })).Result).Value);
        Assert.Equal("org-a", own.OrganizationId);
        Assert.IsType<ConflictObjectResult>((await controller.CreateRecipe(new ComponentRecipeDto { RecipeCode = "DRIVE", Name = "Again" })).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.CreateRecipe(new ComponentRecipeDto { RecipeCode = "X", Name = "x", ExtendsRecipeId = Guid.NewGuid() })).Result);

        await using var otherTenant = Scoped(factory, "org-b");
        var other = await new ComponentController(null!, otherTenant).As(TestSupport.Caller("org-b", "u-b", HeimdallRoles.Engineer)).GetRecipes();
        Assert.Equal(new[] { "Drive" }, Assert.IsAssignableFrom<IEnumerable<ComponentRecipeDto>>(Assert.IsType<OkObjectResult>(other.Result).Value).Select(r => r.Name));
    }

    [Fact]
    public void TenantWriteDenied_IsAnswered403()
    {
        var context = new ExceptionContext(new ActionContext(new Microsoft.AspNetCore.Http.DefaultHttpContext(), new RouteData(), new ActionDescriptor()), new List<IFilterMetadata>())
        {
            Exception = new TenantWriteDeniedException("no")
        };
        new TenantWriteDeniedExceptionFilter().OnException(context);
        Assert.True(context.ExceptionHandled);
        Assert.Equal(403, Assert.IsType<ObjectResult>(context.Result).StatusCode);
    }
}
