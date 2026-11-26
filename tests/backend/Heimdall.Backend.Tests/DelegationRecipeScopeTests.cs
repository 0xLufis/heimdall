using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Personnel;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Review r9 C-7: delegation recipes name users of their organisation, and recipe bindings of a global machine are
/// the platform's (bindings carry no organisation of their own).
/// </summary>
public class DelegationRecipeScopeTests
{
    [Fact]
    public async Task Recipes_NameOwnUsers_AndGlobalMachineBindingsArePlatformOnly()
    {
        var factory = TestSupport.NewFactory("recipe-scope");
        var global = new Machine { Id = Guid.NewGuid(), Name = "Shared press", OrganizationId = null };
        var own = new Machine { Id = Guid.NewGuid(), Name = "Press A", OrganizationId = "org-a" };
        var globalRecipe = new DelegationRecipe { Id = Guid.NewGuid(), Name = "Shared crew", OrganizationId = null };
        var binding = new MachineDelegationBinding { Id = Guid.NewGuid(), MachineId = global.Id, DelegationRecipeId = globalRecipe.Id, IsActive = true };
        await using (var seed = factory.CreateDbContext())
        {
            seed.InventoryItems.AddRange(global, own);
            seed.DelegationRecipes.Add(globalRecipe);
            seed.MachineDelegationBindings.Add(binding);
            seed.AuthUsers.AddRange(new AuthUser { Id = "u-a", Name = "Ann" }, new AuthUser { Id = "u-b", Name = "Bob" });
            seed.AuthMembers.AddRange(new AuthMember { Id = "m-a", OrganizationId = "org-a", UserId = "u-a" }, new AuthMember { Id = "m-b", OrganizationId = "org-b", UserId = "u-b" });
            await seed.SaveChangesAsync();
        }
        await using var tenant = factory.CreateDbContext();
        tenant.CurrentOrganizationId = "org-a";
        var service = new DelegationRecipeService(tenant);

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateOrUpdateRecipeAsync(new DelegationRecipeDto { Name = "Crew", PrimaryUserId = "u-b" }));
        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateOrUpdateRecipeAsync(new DelegationRecipeDto { Name = "Crew", PrimaryUserId = "u-a", OnCallFallbackUserId = "u-nobody" }));
        var created = await service.CreateOrUpdateRecipeAsync(new DelegationRecipeDto { Name = "Crew", PrimaryUserId = "u-a" });

        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => service.BindRecipeToMachineAsync(global.Id, created.Id, DelegationDiscipline.General));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => service.UnbindRecipeFromMachineAsync(binding.Id));
        Assert.Equal(own.Id, (await service.BindRecipeToMachineAsync(own.Id, globalRecipe.Id, DelegationDiscipline.General)).MachineId);

        await using var check = factory.CreateDbContext();
        Assert.True(await check.MachineDelegationBindings.AnyAsync(b => b.Id == binding.Id));
        Assert.False(await check.MachineDelegationBindings.AnyAsync(b => b.MachineId == global.Id && b.DelegationRecipeId == created.Id));
    }
}
