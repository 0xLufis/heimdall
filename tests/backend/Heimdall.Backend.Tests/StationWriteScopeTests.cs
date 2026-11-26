using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Contracts.Machine;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Station writes and the global-row rule (security review r9, B-1): a station without an organisation is visible to
/// every organisation and changed only in the platform scope; every write path (edit, status, decommission, hierarchy,
/// 3D model, telemetry bindings, part assignment) refuses a tenant with <see cref="TenantWriteDeniedException"/> (403).
/// </summary>
public class StationWriteScopeTests
{
    private sealed record Plant(TestDbContextFactory Factory, Machine Global, Machine Own, MachineComponent GlobalSlot);

    private static Plant Seed(string prefix)
    {
        var factory = TestSupport.NewFactory(prefix);
        var global = new Machine { Id = Guid.NewGuid(), Name = "ST-GLOBAL", Status = "active", OrganizationId = null };
        var own = new Machine { Id = Guid.NewGuid(), Name = "ST-A", Status = "active", OrganizationId = "org-a" };
        var child = new Machine { Id = Guid.NewGuid(), Name = "ST-GLOBAL-CHILD", Status = "active", ParentMachineId = global.Id };
        var slot = new MachineComponent { Id = Guid.NewGuid(), MachineId = global.Id, Name = "Drive", FunctionalSlotIdentifier = "M1" };
        using var db = factory.CreateDbContext();
        db.Machines.AddRange(global, own, child);
        db.MachineComponents.Add(slot);
        db.SaveChanges();
        return new Plant(factory, global, own, slot);
    }

    private static AppDbContext Scoped(TestDbContextFactory factory, string? organizationId)
    {
        var db = factory.CreateDbContext();
        db.CurrentOrganizationId = organizationId;
        return db;
    }

    private static MachineController Machines(AppDbContext db, string? organizationId) =>
        new MachineController(new StationRepository(db), db).As(organizationId == null
            ? TestSupport.PlatformAdmin()
            : TestSupport.Caller(organizationId, "u-a", HeimdallRoles.Engineer));

    [Fact]
    public async Task Tenant_CannotChange_AGlobalStation_ThroughAnyStationWritePath()
    {
        var plant = Seed("station-global-write");
        await using (var db = Scoped(plant.Factory, "org-a"))
        {
            var machines = Machines(db, "org-a");
            // Readable (shared row) ...
            Assert.IsType<OkObjectResult>((await machines.GetMachine(plant.Global.Id.ToString())).Result);
            // ... but not edited, re-parented, retired, extended or detached.
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => machines.UpdateMachine(plant.Global.Id, new MachineUpdateDto { Name = "mine", ControllerIds = new() }));
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => machines.UpdateMachineStatus(plant.Global.Id, new MachineStatusUpdateDto { Status = "maintenance" }));
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => machines.DecommissionMachine(plant.Global.Id, new MachineDecommissionDto { Reason = "x" }));
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => machines.AddSubMachine(plant.Global.Id, new Machine { Name = "evil" }));
            var childId = await db.Machines.Where(m => m.ParentMachineId == plant.Global.Id).Select(m => m.Id).SingleAsync();
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => machines.RemoveSubMachine(plant.Global.Id, childId));
            // Its own station is not placed inside the shared one either.
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => machines.UpdateMachine(plant.Own.Id, new MachineUpdateDto { ParentMachineId = plant.Global.Id }));

            var models = new StationModelController(db, null!, new FakeMemoryCacheService()).As(TestSupport.Caller("org-a", "u-a", HeimdallRoles.Engineer));
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => models.SetModel3dUrl(plant.Global.Id, new Model3dUrlDto { Model3dUrl = "/evil.glb" }, default));
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => models.Upload(plant.Global.Id, null, default));
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => models.Delete(plant.Global.Id, default));

            var telemetry = new ComponentTelemetryController(db).As(TestSupport.Caller("org-a", "u-a", HeimdallRoles.Engineer));
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => telemetry.PutBindings(plant.Global.Id, new ComponentTelemetryBindingsRequest
            {
                Bindings = { new ComponentTelemetryBindingDto { ComponentId = plant.GlobalSlot.Id, Metric = "temp" } }
            }, default));

            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => new ComponentInventoryBridge(db).AssignPartAsync(new AssignPartToComponentRequestDto
            {
                MachineId = plant.Global.Id,
                PartId = Guid.NewGuid()
            }));
        }

        await using var check = plant.Factory.CreateDbContext();
        var stored = await check.Machines.SingleAsync(m => m.Id == plant.Global.Id);
        Assert.Equal("ST-GLOBAL", stored.Name);
        Assert.Equal("active", stored.Status);
        Assert.Null(stored.Metadata);
        Assert.Equal(1, await check.Machines.CountAsync(m => m.ParentMachineId == plant.Global.Id));
        Assert.Null((await check.Machines.SingleAsync(m => m.Id == plant.Own.Id)).ParentMachineId);
        Assert.Empty(await check.ComponentTelemetryBindings.ToListAsync());
        Assert.Empty(await check.MachineServiceLogs.ToListAsync());
        Assert.Equal(3, await check.Machines.CountAsync());
    }

    [Fact]
    public async Task Tenant_ChangesItsOwnStation_AndPlatformScope_ChangesTheGlobalOne()
    {
        var plant = Seed("station-global-platform");
        await using (var db = Scoped(plant.Factory, "org-a"))
        {
            var machines = Machines(db, "org-a");
            Assert.IsType<NoContentResult>(await machines.UpdateMachine(plant.Own.Id, new MachineUpdateDto { Name = "ST-A2" }));
            Assert.IsType<OkObjectResult>(await machines.UpdateMachineStatus(plant.Own.Id, new MachineStatusUpdateDto { Status = "maintenance" }));
            Assert.IsType<CreatedAtActionResult>((await machines.AddSubMachine(plant.Own.Id, new Machine { Name = "ST-A-CHILD" })).Result);
        }
        await using (var db = Scoped(plant.Factory, null))
        {
            var machines = Machines(db, null);
            Assert.IsType<NoContentResult>(await machines.UpdateMachine(plant.Global.Id, new MachineUpdateDto { Name = "ST-GLOBAL2" }));
            Assert.IsType<OkObjectResult>(await machines.DecommissionMachine(plant.Global.Id, new MachineDecommissionDto { Reason = "end of line" }));
            var models = new StationModelController(db, null!, new FakeMemoryCacheService()).As(TestSupport.PlatformAdmin());
            Assert.IsType<OkObjectResult>((await models.SetModel3dUrl(plant.Global.Id, new Model3dUrlDto { Model3dUrl = "/m.glb" }, default)).Result);
        }

        await using var check = plant.Factory.CreateDbContext();
        Assert.Equal("ST-A2", (await check.Machines.SingleAsync(m => m.Id == plant.Own.Id)).Name);
        Assert.Equal("org-a", (await check.Machines.SingleAsync(m => m.Name == "ST-A-CHILD")).OrganizationId);
        var global = await check.Machines.SingleAsync(m => m.Id == plant.Global.Id);
        Assert.Equal("ST-GLOBAL2", global.Name);
        Assert.Equal("decommissioned", global.Status);
    }

    [Fact]
    public async Task Tenant_CannotBindOrUnbind_ASharedClientPcOrStation_OnEitherEnd()
    {
        // Security review r9 B-3: shared client PCs are read-only for tenants, also through station bindings.
        var plant = Seed("station-bindings");
        var sharedPc = new ClientPc { Id = Guid.NewGuid(), Name = "KIOSK-G", Hostname = "KIOSK-G", MacAddress = "02:00:00:00:0B:01", OrganizationId = null };
        var ownPc = new ClientPc { Id = Guid.NewGuid(), Name = "PC-A", Hostname = "PC-A", MacAddress = "02:00:00:00:0B:02", OrganizationId = "org-a" };
        var boundOwn = new Machine { Id = Guid.NewGuid(), Name = "ST-A-BOUND", Status = "active", OrganizationId = "org-a" };
        await using (var db = plant.Factory.CreateDbContext())
        {
            db.ClientPcs.AddRange(sharedPc, ownPc);
            db.Machines.Add(boundOwn);
            await db.SaveChangesAsync();
        }
        // A platform administrator bound the shared kiosk to one of org-a's stations.
        await using (var platform = Scoped(plant.Factory, null))
        {
            await new StationRepository(platform).UpdateAsync(boundOwn.Id, null, null, null, null, new List<Guid> { sharedPc.Id });
        }

        await using (var db = Scoped(plant.Factory, "org-a"))
        {
            var stations = new StationRepository(db);
            var pcs = new ControllerRepository(db);
            // Station side: the shared PC is neither added to an own station nor removed from one.
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => stations.UpdateAsync(plant.Own.Id, null, null, null, null, new List<Guid> { sharedPc.Id }));
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => stations.UpdateAsync(boundOwn.Id, null, null, null, null, new List<Guid>()));
            // PC side: a shared station is neither added to an own PC nor removed from it.
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => pcs.UpdateAsync(ownPc.Id, null, null, null, null, new List<Guid> { plant.Global.Id }));
        }
        await using (var db = Scoped(plant.Factory, "org-a"))
        {
            // Keeping the shared binding while adding the tenant's own PC is fine.
            Assert.NotNull(await new StationRepository(db).UpdateAsync(boundOwn.Id, null, null, null, null, new List<Guid> { sharedPc.Id, ownPc.Id }));
        }

        await using var check = plant.Factory.CreateDbContext();
        var links = await check.StationControllers.Select(l => new { l.MachineId, l.ClientPcId }).ToListAsync();
        Assert.DoesNotContain(links, l => l.MachineId == plant.Own.Id);
        Assert.DoesNotContain(links, l => l.MachineId == plant.Global.Id);
        Assert.Contains(links, l => l.MachineId == boundOwn.Id && l.ClientPcId == sharedPc.Id);
        Assert.Contains(links, l => l.MachineId == boundOwn.Id && l.ClientPcId == ownPc.Id);
    }

    [Fact]
    public async Task AssignPart_RecordsTheCaller_AndUsesOnlyTheStationsOwnSpareParts()
    {
        // Security review r9 B-5 / B-6.
        var plant = Seed("assign-part");
        var globalStock = new HardwareComponent { Id = Guid.NewGuid(), Name = "Shared valve", IsStockItem = true, StockQuantity = 5, OrganizationId = null };
        var foreignStock = new HardwareComponent { Id = Guid.NewGuid(), Name = "B valve", IsStockItem = true, StockQuantity = 5, OrganizationId = "org-b" };
        var ownStock = new HardwareComponent { Id = Guid.NewGuid(), Name = "A valve", IsStockItem = true, StockQuantity = 5, OrganizationId = "org-a" };
        var ownStation = new Machine { Id = Guid.NewGuid(), Name = "ST-A2", Status = "active", OrganizationId = "org-a" };
        await using (var db = plant.Factory.CreateDbContext())
        {
            db.InventoryItems.AddRange(globalStock, foreignStock, ownStock, ownStation);
            await db.SaveChangesAsync();
        }

        await using (var db = Scoped(plant.Factory, "org-a"))
        {
            var controller = new ComponentController(new ComponentInventoryBridge(db), db)
                .As(TestSupport.Caller("org-a", "u-tech", HeimdallRoles.Technician));
            AssignPartToComponentRequestDto Request(Guid partId) => new()
            {
                MachineId = plant.Own.Id,
                PartId = partId,
                NewComponentSlotIdentifier = "=A1",
                SwappedByUserId = "u-victim",
                SwappedByUserName = "Victim"
            };

            // Shared stock is read-only for a tenant (403), another station is no spare part (400).
            await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.AssignPart(Request(globalStock.Id)));
            Assert.IsType<BadRequestObjectResult>((await controller.AssignPart(Request(ownStation.Id))).Result);
            // Another organisation's stock is not even found (filtered).
            Assert.IsType<BadRequestObjectResult>((await controller.AssignPart(Request(foreignStock.Id))).Result);

            // Its own spare part: recorded as the caller, whatever the body says.
            Assert.IsType<OkObjectResult>((await controller.AssignPart(Request(ownStock.Id))).Result);
        }

        await using var check = plant.Factory.CreateDbContext();
        Assert.Equal(5, (await check.InventoryItems.SingleAsync(i => i.Id == globalStock.Id)).StockQuantity);
        Assert.Equal(4, (await check.InventoryItems.SingleAsync(i => i.Id == ownStock.Id)).StockQuantity);
        Assert.Null((await check.InventoryItems.SingleAsync(i => i.Id == ownStation.Id)).MachineId);
        var history = await check.ComponentPartHistories.SingleAsync();
        Assert.Equal("u-tech", history.SwappedByUserId);
        Assert.Equal("u-tech", history.SwappedByUserName);
        Assert.Equal("u-tech", (await check.MachineServiceLogs.SingleAsync()).Author);
        Assert.DoesNotContain(await check.InventoryUsageRecords.ToListAsync(), r => r.PerformedBy.Contains("Victim"));
    }
}
