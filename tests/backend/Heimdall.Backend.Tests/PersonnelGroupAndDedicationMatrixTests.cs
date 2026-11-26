using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Security.Claims;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Personnel;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Grouping views: personnel group detail / edit / membership and the dedications board (machine groups x
/// teams / technicians, direct and inherited), all tenant-scoped like the rest of the delegation API.
/// </summary>
public class PersonnelGroupAndDedicationMatrixTests
{
    private static AppDbContext NewDb(string? scope)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase("grouping-views-" + Guid.NewGuid().ToString("N")).Options);
        db.CurrentOrganizationId = scope;
        return db;
    }

    private static DelegationController Controller(AppDbContext db) => new(new DelegationRecipeService(db), db)
    {
        ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext
            {
                User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, "u-admin"),
                // A DelegationManagement role: adding a member is a dedication, under the governance (security review r10 A3-8).
                new Claim(ClaimTypes.Role, Heimdall.Contracts.Security.HeimdallRoles.GroupLeader) }, "Test"))
            }
        }
    };

    private sealed record Plant(PersonnelGroup Team, PersonnelGroup OtherOrgTeam, PersonnelGroup GlobalTeam, MachineGroup Line, MachineGroup SubLine, MachineGroup OtherOrgLine);

    /// <summary>Seeds two organisations' teams, a global team, a line with a sub-line, users and memberships (unscoped).</summary>
    private static async Task<Plant> SeedAsync(AppDbContext db)
    {
        var scope = db.CurrentOrganizationId;
        db.CurrentOrganizationId = null;
        db.AuthOrganizations.AddRange(new AuthOrganization { Id = "org-a", Name = "A" }, new AuthOrganization { Id = "org-b", Name = "B" });
        db.AuthUsers.AddRange(
            new AuthUser { Id = "u-anna", Name = "Anna Kiss", Email = "anna@a.test", Role = "technician" },
            new AuthUser { Id = "u-bela", Name = "Béla Nagy", Email = "bela@a.test", Role = "technician" },
            new AuthUser { Id = "u-zoe", Name = "Zoe B", Email = "zoe@b.test", Role = "technician" });
        db.AuthMembers.AddRange(
            new AuthMember { Id = "m-1", OrganizationId = "org-a", UserId = "u-anna" },
            new AuthMember { Id = "m-2", OrganizationId = "org-a", UserId = "u-bela" },
            new AuthMember { Id = "m-3", OrganizationId = "org-b", UserId = "u-zoe" });

        var team = new PersonnelGroup { Name = "Controls Shift A", Discipline = DelegationDiscipline.Controls, ShiftPattern = "Shift 1", OrganizationId = "org-a" };
        team.Members.Add(new PersonnelGroupMember { PersonnelGroupId = team.Id, UserId = "u-anna" });
        var otherTeam = new PersonnelGroup { Name = "B Mechanics", OrganizationId = "org-b" };
        var globalTeam = new PersonnelGroup { Name = "Platform Robotics", OrganizationId = null };
        db.PersonnelGroups.AddRange(team, otherTeam, globalTeam);

        var line = new MachineGroup { Name = "Line 06", GroupType = MachineGroupType.Line, OrganizationId = "org-a" };
        var subLine = new MachineGroup { Name = "Line 06 / Cell 2", GroupType = MachineGroupType.SubLine, ParentId = line.Id, OrganizationId = "org-a" };
        var otherLine = new MachineGroup { Name = "B Line", GroupType = MachineGroupType.Line, OrganizationId = "org-b" };
        db.MachineGroups.AddRange(line, subLine, otherLine);
        await db.SaveChangesAsync();
        db.ChangeTracker.Clear();
        db.CurrentOrganizationId = scope;
        return new Plant(team, otherTeam, globalTeam, line, subLine, otherLine);
    }

    [Fact]
    public async Task GroupList_CarriesMemberNames()
    {
        var db = NewDb("org-a");
        await SeedAsync(db);
        var groups = Assert.IsType<List<PersonnelGroupDto>>(Assert.IsType<OkObjectResult>((await Controller(db).GetPersonnelGroups()).Result).Value);
        Assert.DoesNotContain(groups, g => g.Name == "B Mechanics");
        var team = Assert.Single(groups, g => g.Name == "Controls Shift A");
        Assert.Equal("Anna Kiss", Assert.Single(team.Members).UserName);
    }

    [Fact]
    public async Task Detail_IsTenantScoped_AndListsRecipeDedications()
    {
        var db = NewDb("org-a");
        var plant = await SeedAsync(db);
        var service = new DelegationRecipeService(db);
        await service.DedicateToMachineGroupAsync(new MachineGroupDedicationRequest { MachineGroupId = plant.Line.Id, TargetType = "group", TargetId = plant.Team.Id.ToString() });

        var detail = Assert.IsType<PersonnelGroupDetailDto>(Assert.IsType<OkObjectResult>((await Controller(db).GetPersonnelGroup(plant.Team.Id)).Result).Value);
        var dedication = Assert.Single(detail.RecipeDedications);
        Assert.Equal("primary", dedication.Role);
        Assert.Equal("Line 06", Assert.Single(dedication.MachineGroups).Name);

        Assert.IsType<NotFoundResult>((await Controller(db).GetPersonnelGroup(plant.OtherOrgTeam.Id)).Result);
    }

    [Fact]
    public async Task Update_ChangesOwnGroup_RefusesGlobalAndHidesOtherOrganisations()
    {
        var db = NewDb("org-a");
        var plant = await SeedAsync(db);
        var controller = Controller(db);
        var request = new PersonnelGroupUpdateRequest { Name = "Controls Shift B", Discipline = DelegationDiscipline.Electrical, ShiftPattern = "Shift 2" };

        var updated = Assert.IsType<PersonnelGroupDto>(Assert.IsType<OkObjectResult>((await controller.UpdatePersonnelGroup(plant.Team.Id, request)).Result).Value);
        Assert.Equal("Controls Shift B", updated.Name);
        Assert.Equal(DelegationDiscipline.Electrical, (await db.PersonnelGroups.SingleAsync(g => g.Id == plant.Team.Id)).Discipline);

        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.UpdatePersonnelGroup(plant.GlobalTeam.Id, request));
        Assert.IsType<NotFoundResult>((await controller.UpdatePersonnelGroup(plant.OtherOrgTeam.Id, request)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.UpdatePersonnelGroup(plant.Team.Id, new PersonnelGroupUpdateRequest { Name = " " })).Result);
    }

    [Fact]
    public async Task Members_AreAddedOnlyFromTheGroupsOrganisation_AndRemoved()
    {
        var db = NewDb("org-a");
        var plant = await SeedAsync(db);
        var controller = Controller(db);

        var added = Assert.IsType<PersonnelGroupDetailDto>(Assert.IsType<OkObjectResult>(
            (await controller.AddPersonnelGroupMember(plant.Team.Id, new PersonnelGroupMemberRequest { UserId = "u-bela" })).Result).Value);
        Assert.Equal(new[] { "Anna Kiss", "Béla Nagy" }, added.Members.Select(m => m.UserName));

        // Idempotent.
        Assert.IsType<OkObjectResult>((await controller.AddPersonnelGroupMember(plant.Team.Id, new PersonnelGroupMemberRequest { UserId = "u-bela" })).Result);
        Assert.Equal(2, await db.PersonnelGroupMembers.CountAsync(m => m.PersonnelGroupId == plant.Team.Id));

        // Another organisation's user, an unknown user, another organisation's group.
        Assert.IsType<BadRequestObjectResult>((await controller.AddPersonnelGroupMember(plant.Team.Id, new PersonnelGroupMemberRequest { UserId = "u-zoe" })).Result);
        Assert.IsType<NotFoundObjectResult>((await controller.AddPersonnelGroupMember(plant.Team.Id, new PersonnelGroupMemberRequest { UserId = "u-ghost" })).Result);
        Assert.IsType<NotFoundResult>((await controller.AddPersonnelGroupMember(plant.OtherOrgTeam.Id, new PersonnelGroupMemberRequest { UserId = "u-anna" })).Result);
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.AddPersonnelGroupMember(plant.GlobalTeam.Id, new PersonnelGroupMemberRequest { UserId = "u-anna" }));

        var removed = Assert.IsType<PersonnelGroupDetailDto>(Assert.IsType<OkObjectResult>((await controller.RemovePersonnelGroupMember(plant.Team.Id, "u-anna")).Result).Value);
        Assert.Equal("u-bela", Assert.Single(removed.Members).UserId);
    }

    [Fact]
    public async Task Matrix_ShowsDirectAndInheritedDedications_WithTheRecipeSource()
    {
        var db = NewDb("org-a");
        var plant = await SeedAsync(db);
        var service = new DelegationRecipeService(db);
        await service.DedicateToMachineGroupAsync(new MachineGroupDedicationRequest { MachineGroupId = plant.Line.Id, TargetType = "group", TargetId = plant.Team.Id.ToString() });
        await service.DedicateToMachineGroupAsync(new MachineGroupDedicationRequest { MachineGroupId = plant.SubLine.Id, TargetType = "person", TargetId = "u-bela" });

        var matrix = Assert.IsType<DedicationMatrixDto>(Assert.IsType<OkObjectResult>((await Controller(db).GetDedicationMatrix()).Result).Value);

        Assert.DoesNotContain(matrix.MachineGroups, g => g.Name == "B Line");
        Assert.DoesNotContain(matrix.PersonnelGroups, g => g.Name == "B Mechanics");
        Assert.Contains(matrix.Technicians, t => t.UserId == "u-anna" && t.PersonnelGroupIds.Contains(plant.Team.Id));

        var lineCell = Assert.Single(matrix.Cells, c => c.MachineGroupId == plant.Line.Id);
        Assert.True(lineCell.IsDirect);
        Assert.Equal("Controls Shift A → Line 06", lineCell.RecipeName);

        var inherited = Assert.Single(matrix.Cells, c => c.MachineGroupId == plant.SubLine.Id && c.TargetType == "group");
        Assert.False(inherited.IsDirect);
        Assert.Equal(plant.Line.Id, inherited.SourceMachineGroupId);
        Assert.Equal(lineCell.RecipeId, inherited.RecipeId);

        var person = Assert.Single(matrix.Cells, c => c.MachineGroupId == plant.SubLine.Id && c.TargetType == "person");
        Assert.True(person.IsDirect);
        Assert.Equal("Béla Nagy", person.TargetName);
    }

    [Fact]
    public async Task Matrix_ListsTheGroupLeadAsADirectPersonDedication()
    {
        var db = NewDb(null);
        var plant = await SeedAsync(db);
        var line = await db.MachineGroups.SingleAsync(g => g.Id == plant.Line.Id);
        line.LeadEngineerId = "u-anna";
        await db.SaveChangesAsync();

        var matrix = await new DelegationRecipeService(db).GetDedicationMatrixAsync();
        Assert.Contains(matrix.Cells, c => c.MachineGroupId == plant.Line.Id && c.Source == "group_lead" && c.TargetName == "Anna Kiss" && c.IsDirect);
        Assert.Contains(matrix.Cells, c => c.MachineGroupId == plant.SubLine.Id && c.Source == "group_lead" && !c.IsDirect);
        // Platform scope sees every organisation's groups.
        Assert.Contains(matrix.MachineGroups, g => g.Name == "B Line");
    }

    [Fact]
    public async Task Dedication_IsIdempotent_AndDrivesTheExistingResolution()
    {
        var db = NewDb("org-a");
        var plant = await SeedAsync(db);
        var service = new DelegationRecipeService(db);
        var request = new MachineGroupDedicationRequest { MachineGroupId = plant.SubLine.Id, TargetType = "group", TargetId = plant.Team.Id.ToString() };

        var first = await service.DedicateToMachineGroupAsync(request);
        var second = await service.DedicateToMachineGroupAsync(request);
        Assert.Equal(first.RecipeId, second.RecipeId);
        var recipe = await db.DelegationRecipes.SingleAsync();
        Assert.Equal("org-a", recipe.OrganizationId);

        var machine = new Machine { Id = Guid.NewGuid(), Name = "OP20", CustomIdentifier = "L06-OP20", SubLineGroupId = plant.SubLine.Id, LineGroupId = plant.Line.Id, OrganizationId = "org-a" };
        db.Machines.Add(machine);
        await db.SaveChangesAsync();

        var resolved = await service.ResolvePersonnelForMachineAsync(machine.Id);
        Assert.Equal("machine_group", resolved.DedicationSource);
        Assert.Equal(plant.Team.Id, resolved.EffectiveGroupId);
    }

    [Fact]
    public async Task Dedication_RefusesInvisibleTargets()
    {
        var db = NewDb("org-a");
        var plant = await SeedAsync(db);
        var controller = Controller(db);

        Assert.IsType<NotFoundObjectResult>((await controller.DedicateToMachineGroup(new MachineGroupDedicationRequest
        { MachineGroupId = plant.OtherOrgLine.Id, TargetType = "group", TargetId = plant.Team.Id.ToString() })).Result);
        Assert.IsType<NotFoundObjectResult>((await controller.DedicateToMachineGroup(new MachineGroupDedicationRequest
        { MachineGroupId = plant.Line.Id, TargetType = "group", TargetId = plant.OtherOrgTeam.Id.ToString() })).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.DedicateToMachineGroup(new MachineGroupDedicationRequest
        { MachineGroupId = plant.Line.Id, TargetType = "person", TargetId = "u-zoe" })).Result);
        Assert.Empty(db.DelegationRecipes);
    }

    [Fact]
    public async Task Removal_DeletesASinglePurposeRecipe_AndTrimsASharedOne()
    {
        var db = NewDb("org-a");
        var plant = await SeedAsync(db);
        var service = new DelegationRecipeService(db);
        var controller = Controller(db);

        await service.DedicateToMachineGroupAsync(new MachineGroupDedicationRequest { MachineGroupId = plant.Line.Id, TargetType = "group", TargetId = plant.Team.Id.ToString() });
        Assert.IsType<NoContentResult>(await controller.RemoveMachineGroupDedication(plant.Line.Id, "group", plant.Team.Id.ToString()));
        Assert.Empty(db.DelegationRecipes);
        Assert.IsType<NotFoundResult>(await controller.RemoveMachineGroupDedication(plant.Line.Id, "group", plant.Team.Id.ToString()));

        var shared = await service.CreateOrUpdateRecipeAsync(new DelegationRecipeDto
        {
            Name = "Shared",
            MaintenanceGroupIds = new List<Guid> { plant.Team.Id },
            MachineGroupIds = new List<Guid> { plant.Line.Id, plant.SubLine.Id }
        });
        db.ChangeTracker.Clear();
        Assert.IsType<NoContentResult>(await controller.RemoveMachineGroupDedication(plant.SubLine.Id, "group", plant.Team.Id.ToString()));
        db.ChangeTracker.Clear();
        var remaining = await service.GetRecipeByIdAsync(shared.Id);
        Assert.NotNull(remaining);
        Assert.Equal(new[] { plant.Line.Id }, remaining!.MachineGroupIds);
    }

    [Fact]
    public async Task DeletingATeam_TakesItsBoardDedications_ButAHandMadeRecipeStillBlocks()
    {
        // Found in the browser: a team with a dedication made on the board could not be deleted (409), and nothing
        // in the UI explained why. Its board-made recipes exist only for it, so they go with it.
        var db = NewDb("org-a");
        var plant = await SeedAsync(db);
        var service = new DelegationRecipeService(db);
        await service.DedicateToMachineGroupAsync(new MachineGroupDedicationRequest { MachineGroupId = plant.Line.Id, TargetType = "group", TargetId = plant.Team.Id.ToString() });
        await service.DedicateToMachineGroupAsync(new MachineGroupDedicationRequest { MachineGroupId = plant.SubLine.Id, TargetType = "group", TargetId = plant.Team.Id.ToString() });
        db.ChangeTracker.Clear();
        Assert.Equal(PersonnelGroupDeleteResult.Deleted, await service.DeletePersonnelGroupAsync(plant.Team.Id));
        Assert.Empty(db.DelegationRecipes);
        Assert.Empty(db.DelegationMaintenanceGroups);

        var db2 = NewDb("org-a");
        var plant2 = await SeedAsync(db2);
        var service2 = new DelegationRecipeService(db2);
        await service2.DedicateToMachineGroupAsync(new MachineGroupDedicationRequest { MachineGroupId = plant2.Line.Id, TargetType = "group", TargetId = plant2.Team.Id.ToString() });
        await service2.CreateOrUpdateRecipeAsync(new DelegationRecipeDto { Name = "Night escalation", EscalationGroupId = plant2.Team.Id, MachineGroupIds = new List<Guid> { plant2.Line.Id } });
        db2.ChangeTracker.Clear();
        Assert.Equal(PersonnelGroupDeleteResult.InUse, await service2.DeletePersonnelGroupAsync(plant2.Team.Id));
        Assert.Equal(2, await db2.DelegationRecipes.CountAsync()); // nothing deleted when the delete is refused
    }

    [Fact]
    public async Task Removal_OfAGlobalRecipe_IsRefusedForTenants()
    {
        var db = NewDb(null);
        var plant = await SeedAsync(db);
        await new DelegationRecipeService(db).DedicateToMachineGroupAsync(new MachineGroupDedicationRequest
        { MachineGroupId = plant.Line.Id, TargetType = "group", TargetId = plant.GlobalTeam.Id.ToString() });
        db.ChangeTracker.Clear();

        db.CurrentOrganizationId = "org-a";
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => Controller(db).RemoveMachineGroupDedication(plant.Line.Id, "group", plant.GlobalTeam.Id.ToString()));
    }

    [Theory]
    [InlineData(nameof(DelegationController.UpdatePersonnelGroup))]
    [InlineData(nameof(DelegationController.AddPersonnelGroupMember))]
    [InlineData(nameof(DelegationController.RemovePersonnelGroupMember))]
    [InlineData(nameof(DelegationController.DedicateToMachineGroup))]
    [InlineData(nameof(DelegationController.RemoveMachineGroupDedication))]
    public void WriteEndpoints_RequireDelegationManagement(string method)
    {
        var info = typeof(DelegationController).GetMethods().Single(m => m.Name == method && m.GetCustomAttributes<NonActionAttribute>().Count() == 0);
        Assert.Contains(info.GetCustomAttributes<AuthorizeAttribute>(), a => a.Policy == AuthorizationPolicies.DelegationManagement);
    }

    [Theory]
    [InlineData(nameof(DelegationController.GetPersonnelGroup))]
    [InlineData(nameof(DelegationController.GetDedicationMatrix))]
    public void ReadEndpoints_NeedOnlyASignedInUser(string method)
    {
        Assert.NotNull(typeof(DelegationController).GetCustomAttribute<AuthorizeAttribute>());
        var info = typeof(DelegationController).GetMethod(method)!;
        Assert.DoesNotContain(info.GetCustomAttributes<AuthorizeAttribute>(), a => a.Policy != null);
    }
}
