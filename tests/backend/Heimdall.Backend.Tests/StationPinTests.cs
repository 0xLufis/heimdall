using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The floor-plan pin of a station through <c>PUT /api/v1/Machine/{id}</c>: an empty <c>pinnedObjectHandle</c> unpins
/// the station (the web app's Unpin sends <c>""</c>), an absent one leaves the pin alone, like the client PC update.
/// </summary>
public class StationPinTests
{
    private static (TestDbContextFactory Factory, Machine Station) Seed(string prefix)
    {
        var factory = TestSupport.NewFactory(prefix);
        var station = new Machine { Id = Guid.NewGuid(), Name = "ST-A", Status = "active", OrganizationId = "org-a", PinnedObjectHandle = "mesh-17" };
        using var db = factory.CreateDbContext();
        db.Machines.Add(station);
        db.SaveChanges();
        return (factory, station);
    }

    private static async Task<string?> PutAndReadPin(TestDbContextFactory factory, Guid id, MachineUpdateDto update)
    {
        await using (var db = factory.CreateDbContext())
        {
            db.CurrentOrganizationId = "org-a";
            var machines = new MachineController(new StationRepository(db), db).As(TestSupport.Caller("org-a", "u-a", HeimdallRoles.Engineer));
            Assert.IsType<NoContentResult>(await machines.UpdateMachine(id, update));
        }
        await using var read = factory.CreateDbContext();
        return (await read.Machines.FindAsync(id))!.PinnedObjectHandle;
    }

    [Fact]
    public async Task EmptyHandle_UnpinsTheStation()
    {
        var (factory, station) = Seed("station-unpin");
        Assert.Null(await PutAndReadPin(factory, station.Id, new MachineUpdateDto { Name = "ST-A", PinnedObjectHandle = "" }));
    }

    [Fact]
    public async Task AbsentHandle_KeepsThePin_AndANewHandleReplacesIt()
    {
        var (factory, station) = Seed("station-pin-keep");
        Assert.Equal("mesh-17", await PutAndReadPin(factory, station.Id, new MachineUpdateDto { Name = "ST-A" }));
        Assert.Equal("mesh-42", await PutAndReadPin(factory, station.Id, new MachineUpdateDto { Name = "ST-A", PinnedObjectHandle = " mesh-42 " }));
    }
}
