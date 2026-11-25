using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Contracts.Enums;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>Machine group hierarchy rules: no parent cycles, and deleting a group keeps its sub-groups.</summary>
public class MachineGroupHierarchyTests
{
    private static AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static MachineGroup Group(string name, Guid? parentId = null) =>
        new() { Id = Guid.NewGuid(), Name = name, ParentId = parentId, GroupType = MachineGroupType.Manual };

    [Fact]
    public async Task Update_RejectsMovingAGroupUnderItselfOrItsOwnSubGroups()
    {
        await using var db = NewDb();
        var plant = Group("Plant");
        var line = Group("Line", plant.Id);
        var cell = Group("Cell", line.Id);
        var other = Group("Other");
        db.MachineGroups.AddRange(plant, line, cell, other);
        await db.SaveChangesAsync();
        var controller = MachineGroupWriteScopeTests.ControllerFor(new MachineGroupRepository(db));

        var underGrandchild = await controller.Update(plant.Id, new MachineGroupWriteDto { Name = "Plant", ParentId = cell.Id }, default);
        Assert.IsType<BadRequestObjectResult>(underGrandchild.Result);
        var underItself = await controller.Update(line.Id, new MachineGroupWriteDto { Name = "Line", ParentId = line.Id }, default);
        Assert.IsType<BadRequestObjectResult>(underItself.Result);
        Assert.Null((await db.MachineGroups.AsNoTracking().SingleAsync(g => g.Id == plant.Id)).ParentId);

        // A legal move still works.
        var moved = await controller.Update(cell.Id, new MachineGroupWriteDto { Name = "Cell", ParentId = other.Id }, default);
        Assert.IsType<OkObjectResult>(moved.Result);
        Assert.Equal(other.Id, (await db.MachineGroups.AsNoTracking().SingleAsync(g => g.Id == cell.Id)).ParentId);
    }

    [Fact]
    public async Task Delete_MovesSubGroupsUpToTheDeletedGroupsParent()
    {
        await using var db = NewDb();
        var plant = Group("Plant");
        var line = Group("Line", plant.Id);
        var cellA = Group("Cell A", line.Id);
        var cellB = Group("Cell B", line.Id);
        db.MachineGroups.AddRange(plant, line, cellA, cellB);
        await db.SaveChangesAsync();
        var controller = MachineGroupWriteScopeTests.ControllerFor(new MachineGroupRepository(db));

        Assert.IsType<NoContentResult>(await controller.Delete(line.Id, default));

        var remaining = await db.MachineGroups.AsNoTracking().ToListAsync();
        Assert.Equal(3, remaining.Count);
        Assert.All(remaining.Where(g => g.Name.StartsWith("Cell")), g => Assert.Equal(plant.Id, g.ParentId));

        // Deleting a root leaves its former sub-groups as roots.
        Assert.IsType<NoContentResult>(await controller.Delete(plant.Id, default));
        Assert.All(await db.MachineGroups.AsNoTracking().ToListAsync(), g => Assert.Null(g.ParentId));
        Assert.IsType<NotFoundResult>(await controller.Delete(Guid.NewGuid(), default));
    }

    [Fact]
    public async Task CreateAndUpdate_TakeTypeMembersAndOrganization()
    {
        await using var db = NewDb();
        var pressA = new Machine { Id = Guid.NewGuid(), Name = "Press A" };
        var pressB = new Machine { Id = Guid.NewGuid(), Name = "Press B" };
        db.Machines.AddRange(pressA, pressB);
        await db.SaveChangesAsync();
        var controller = MachineGroupWriteScopeTests.ControllerFor(new MachineGroupRepository(db));

        var created = Assert.IsType<CreatedAtActionResult>((await controller.Create(new MachineGroupWriteDto
        {
            Name = "Line 1",
            GroupType = MachineGroupType.Line,
            MachineIds = new() { pressA.Id },
            OrganizationId = ""
        }, default)).Result);
        var group = Assert.IsType<MachineGroupDto>(created.Value);
        Assert.Equal(MachineGroupType.Line, group.GroupType);
        Assert.Equal(new[] { pressA.Id }, group.MachineIds);
        Assert.Single(db.MachineGroupMemberships.Where(m => m.GroupId == group.Id));

        // PUT changes the type (it used to be ignored) and replaces the members in both stores.
        var updated = Assert.IsType<MachineGroupDto>(Assert.IsType<OkObjectResult>((await controller.Update(group.Id, new MachineGroupWriteDto
        {
            Name = "Sub-line 1",
            GroupType = MachineGroupType.SubLine,
            TechnologyKey = "Welding",
            MachineIdsJson = $"[\"{pressB.Id}\"]"
        }, default)).Result).Value);
        Assert.Equal(MachineGroupType.SubLine, updated.GroupType);
        Assert.Equal("Welding", updated.TechnologyKey);
        Assert.Equal(new[] { pressB.Id }, updated.MachineIds);
        Assert.Equal(new[] { pressB.Id }, db.MachineGroupMemberships.Where(m => m.GroupId == group.Id).Select(m => m.MachineId).ToArray());

        // PUT without members keeps them; unknown machines are refused.
        var kept = Assert.IsType<MachineGroupDto>(Assert.IsType<OkObjectResult>((await controller.Update(group.Id, new MachineGroupWriteDto { Name = "Sub-line 1", GroupType = MachineGroupType.SubLine }, default)).Result).Value);
        Assert.Equal(new[] { pressB.Id }, kept.MachineIds);
        Assert.IsType<BadRequestObjectResult>((await controller.Update(group.Id, new MachineGroupWriteDto { Name = "x", MachineIds = new() { Guid.NewGuid() } }, default)).Result);

        // Member endpoints.
        var added = Assert.IsType<MachineGroupDto>(Assert.IsType<OkObjectResult>((await controller.AddMembers(group.Id, new MachineGroupMembersDto { MachineIds = { pressA.Id } }, default)).Result).Value);
        Assert.Equal(2, added.MachineIds.Count);
        Assert.IsType<NoContentResult>(await controller.RemoveMember(group.Id, pressB.Id, default));
        Assert.IsType<NotFoundResult>(await controller.RemoveMember(group.Id, pressB.Id, default));
        db.ChangeTracker.Clear();
        var stored = await db.MachineGroups.Include(g => g.Memberships).SingleAsync(g => g.Id == group.Id);
        Assert.Equal(new[] { pressA.Id }, stored.GetMachineIds());
    }

    [Fact]
    public void WriteDto_AcceptsTheGroupTypeAsNameOrNumber()
    {
        var options = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web);
        Assert.Equal(MachineGroupType.Line, System.Text.Json.JsonSerializer.Deserialize<MachineGroupWriteDto>("{\"name\":\"x\",\"groupType\":3}", options)!.GroupType);
        Assert.Equal(MachineGroupType.Technological, System.Text.Json.JsonSerializer.Deserialize<MachineGroupWriteDto>("{\"name\":\"x\",\"groupType\":\"Technological\"}", options)!.GroupType);
    }
}
