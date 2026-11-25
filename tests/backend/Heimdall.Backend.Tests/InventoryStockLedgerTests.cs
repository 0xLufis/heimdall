using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Inventory stock movements: atomic takes (no lost updates, never below zero), the usage ledger,
/// serialized parts, lifecycle condition, and the PUT fields that used to be ignored.
/// </summary>
public class InventoryStockLedgerTests
{
    private static DbContextOptions<AppDbContext> Options() =>
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"stock-{Guid.NewGuid():N}").Options;

    private static async Task<Guid> SeedBulkAsync(DbContextOptions<AppDbContext> options, int quantity, string? organizationId = null)
    {
        await using var db = new AppDbContext(options);
        var item = new HardwareComponent
        {
            Id = Guid.NewGuid(),
            Name = "M8 fuse",
            DisplayName = "Fuse 8A",
            IsStockItem = true,
            StockQuantity = quantity,
            MinStockThreshold = 2,
            OrganizationId = organizationId,
            ModelNumber = "F-8"
        };
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        return item.Id;
    }

    private static InventoryUsageContext Who(string user = "tech") => new(user, ProductionLine: "Line 6", Department: "Maintenance", Technician: "Ann");

    [Fact]
    public async Task ConcurrentTakes_NeverLoseAnUpdate_NorGoBelowZero()
    {
        var options = Options();
        var id = await SeedBulkAsync(options, 50);

        // 80 parallel takes of one unit, each on its own context (like separate requests).
        var results = await Task.WhenAll(Enumerable.Range(0, 80).Select(async _ =>
        {
            await using var db = new AppDbContext(options);
            return (await new InventoryStockService(db).ConsumeAsync(id, 1, Who())).Status;
        }));

        Assert.Equal(50, results.Count(r => r == StockOperationStatus.Succeeded));
        Assert.Equal(30, results.Count(r => r == StockOperationStatus.InsufficientStock));
        await using var check = new AppDbContext(options);
        Assert.Equal(0, (await check.InventoryItems.SingleAsync(i => i.Id == id)).StockQuantity);
        Assert.Equal(50, await check.InventoryUsageRecords.CountAsync(r => r.InventoryItemId == id && r.Kind == InventoryMovementKinds.Consume));
    }

    [Fact]
    public async Task Take_RecordsCostCenter_AndRestockAddsBack()
    {
        var options = Options();
        var id = await SeedBulkAsync(options, 5);
        await using var db = new AppDbContext(options);
        var service = new InventoryStockService(db);

        var taken = await service.ConsumeAsync(id, 3, Who() with { TicketId = Guid.NewGuid() });
        Assert.True(taken.Succeeded);
        Assert.Equal(2, taken.Item!.StockQuantity);
        Assert.Equal(-3, taken.Record!.QuantityDelta);
        Assert.Equal(2, taken.Record.QuantityAfter);
        Assert.Equal("Line 6", taken.Record.ProductionLine);
        Assert.Equal("Ann", taken.Record.Technician);

        Assert.Equal(StockOperationStatus.InsufficientStock, (await service.ConsumeAsync(id, 3, Who())).Status);
        Assert.Equal(StockOperationStatus.InvalidRequest, (await service.ConsumeAsync(id, 0, Who())).Status);
        Assert.Equal(7, (await service.RestockAsync(id, 5, Who())).Item!.StockQuantity);

        var ledger = await service.GetLedgerAsync(id, null, null, 10);
        Assert.Equal(new[] { InventoryMovementKinds.Restock, InventoryMovementKinds.Consume }, ledger.Select(r => r.Kind));
    }

    [Fact]
    public async Task Serialize_SplitsOneUnitOff_AndSerializedPartsAreUsedOnce()
    {
        var options = Options();
        var id = await SeedBulkAsync(options, 2);
        await using var db = new AppDbContext(options);
        var service = new InventoryStockService(db);

        var split = await service.SerializeAsync(id, new SerializedUnitRequest("SN-001"), Who());
        Assert.True(split.Succeeded);
        Assert.Equal(1, split.Item!.StockQuantity);
        var unit = Assert.IsType<HardwareComponent>(split.SerializedItem);
        Assert.False(unit.IsStockItem);
        Assert.Equal("SN-001", unit.SerialNumber);
        Assert.Equal("F-8", unit.ModelNumber);
        Assert.Equal(InventoryConditions.New, unit.Condition);
        Assert.Equal(unit.Id, split.Record!.SerializedItemId);

        var machine = new Machine { Id = Guid.NewGuid(), Name = "Press" };
        db.Machines.Add(machine);
        await db.SaveChangesAsync();
        var used = await service.ConsumeAsync(unit.Id, 1, Who() with { MachineId = machine.Id });
        Assert.True(used.Succeeded);
        Assert.Equal(InventoryConditions.Used, used.Item!.Condition);
        Assert.Equal(InventoryEquipmentStatuses.InMachine, used.Item.EquipmentStatus);
        Assert.Equal(machine.Id, used.Item.MachineId);

        var scrapped = await service.ChangeLifecycleAsync(unit.Id, "scrap", null, Who());
        Assert.Equal(InventoryConditions.Scrap, scrapped.Item!.Condition);
        Assert.Equal(InventoryEquipmentStatuses.Decommissioned, scrapped.Item.EquipmentStatus);
        Assert.Equal(StockOperationStatus.InsufficientStock, (await service.ConsumeAsync(unit.Id, 1, Who())).Status);
        Assert.Equal(StockOperationStatus.InvalidRequest, (await service.ChangeLifecycleAsync(unit.Id, "melted", null, Who())).Status);

        // The last unit, then nothing left to serialize.
        Assert.True((await service.SerializeAsync(id, new SerializedUnitRequest("SN-002"), Who())).Succeeded);
        Assert.Equal(StockOperationStatus.InsufficientStock, (await service.SerializeAsync(id, new SerializedUnitRequest("SN-003"), Who())).Status);
        Assert.Equal(3, await db.InventoryItems.CountAsync(i => i.Name == "M8 fuse"));
    }

    [Fact]
    public async Task Ledger_IsTenantScoped()
    {
        var options = Options();
        var id = await SeedBulkAsync(options, 5, organizationId: "org-a");
        await using (var db = new AppDbContext(options) { CurrentOrganizationId = "org-a" })
        {
            Assert.True((await new InventoryStockService(db).ConsumeAsync(id, 1, Who())).Succeeded);
        }
        await using var other = new AppDbContext(options) { CurrentOrganizationId = "org-b" };
        var service = new InventoryStockService(other);
        Assert.Equal(StockOperationStatus.NotFound, (await service.ConsumeAsync(id, 1, Who())).Status);
        Assert.Empty(await service.GetLedgerAsync(null, null, null, 50));
    }

    [Fact]
    public async Task Put_ChangesMinimumStockManufacturerAndCondition_AndBooksQuantityCorrections()
    {
        var options = Options();
        var id = await SeedBulkAsync(options, 5);
        await using var db = new AppDbContext(options);
        var controller = new InventoryController(new AssetRepository(db), new FakeControllerRepository(), new FakeMemoryCacheService(),
            stock: new InventoryStockService(db)).As(TestSupport.Caller(null, "u-tech", Heimdall.Contracts.Security.HeimdallRoles.Technician));
        var before = (await db.InventoryItems.AsNoTracking().SingleAsync(i => i.Id == id)).UpdatedAt;

        var body = JsonDocument.Parse("{\"minStockThreshold\":4,\"manufacturer\":\"Siemens\",\"condition\":\"refurbished\",\"stockQuantity\":9}").RootElement;
        var result = await controller.UpdateItem(id, body);
        var item = Assert.IsAssignableFrom<BaseInventoryItem>(Assert.IsType<OkObjectResult>(result.Result).Value);

        Assert.Equal(4, item.MinStockThreshold);
        Assert.Equal("Siemens", (await db.Manufacturers.SingleAsync(m => m.Id == item.ManufacturerId)).Name);
        Assert.Equal(InventoryConditions.Refurbished, item.Condition);
        Assert.True(item.UpdatedAt >= before);
        var adjustment = await db.InventoryUsageRecords.SingleAsync(r => r.InventoryItemId == id);
        Assert.Equal(InventoryMovementKinds.Adjust, adjustment.Kind);
        Assert.Equal(4, adjustment.QuantityDelta);
        Assert.Equal(9, adjustment.QuantityAfter);

        Assert.IsType<BadRequestObjectResult>((await controller.UpdateItem(id, JsonDocument.Parse("{\"condition\":\"melted\"}").RootElement)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.UpdateItem(id, JsonDocument.Parse("{\"stockQuantity\":-1}").RootElement)).Result);
    }

    [Fact]
    public async Task SerializeEndpoint_NamesTheNewUnitInTheSameWrite_AndRefusesBadNames()
    {
        var options = Options();
        var id = await SeedBulkAsync(options, 3);
        await using var db = new AppDbContext(options);
        var controller = new InventoryController(new AssetRepository(db), new FakeControllerRepository(), new FakeMemoryCacheService(),
            stock: new InventoryStockService(db)).As(TestSupport.Caller(null, "u-tech", Heimdall.Contracts.Security.HeimdallRoles.Technician));

        var named = await controller.Serialize(id, new InventoryMovementRequestDto { SerialNumber = "SN-9", Name = " FUSE-0007 ", DisplayName = "Fuse 8A (cabinet 2)" }, default);
        var unit = Assert.IsType<InventoryMovementResultDto>(Assert.IsType<OkObjectResult>(named.Result).Value).SerializedItem!;
        Assert.Equal("FUSE-0007", unit.Name);
        Assert.Equal("Fuse 8A (cabinet 2)", unit.DisplayName);
        await using (var check = new AppDbContext(options))
        {
            var stored = await check.InventoryItems.SingleAsync(i => i.Id == unit.Id);
            Assert.Equal("FUSE-0007", stored.Name);
        }

        // Without a name the unit takes the bulk item's.
        var plain = await controller.Serialize(id, new InventoryMovementRequestDto { SerialNumber = "SN-10" }, default);
        var plainUnit = Assert.IsType<InventoryMovementResultDto>(Assert.IsType<OkObjectResult>(plain.Result).Value).SerializedItem!;
        Assert.Equal(("M8 fuse", "Fuse 8A"), (plainUnit.Name, plainUnit.DisplayName));

        Assert.IsType<BadRequestObjectResult>((await controller.Serialize(id, new InventoryMovementRequestDto { SerialNumber = "SN-11", Name = new string('x', 256) }, default)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.Serialize(id, new InventoryMovementRequestDto { SerialNumber = "SN-11", DisplayName = "a\u0007b" }, default)).Result);
        Assert.Equal(1, (await db.InventoryItems.AsNoTracking().SingleAsync(i => i.Id == id)).StockQuantity); // refused requests took nothing
    }

    [Fact]
    public async Task UseEndpoint_AnswersConflictWhenStockRunsOut()
    {
        var options = Options();
        var id = await SeedBulkAsync(options, 1);
        await using var db = new AppDbContext(options);
        var controller = new InventoryController(new AssetRepository(db), new FakeControllerRepository(), new FakeMemoryCacheService(),
            stock: new InventoryStockService(db)).As(TestSupport.Caller(null, "u-tech", Heimdall.Contracts.Security.HeimdallRoles.Technician));

        var ok = await controller.Use(id, new InventoryMovementRequestDto { Quantity = 1, CostCenter = new InventoryCostCenterDto { ProdLine = "Line 1" } }, default);
        var moved = Assert.IsType<InventoryMovementResultDto>(Assert.IsType<OkObjectResult>(ok.Result).Value);
        Assert.Equal("Line 1", moved.Record.ProductionLine);
        Assert.Equal("u-tech", moved.Record.PerformedBy);
        Assert.IsType<ConflictObjectResult>((await controller.Use(id, new InventoryMovementRequestDto(), default)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.Use(id, new InventoryMovementRequestDto { MachineId = Guid.NewGuid() }, default)).Result);

        var usage = Assert.IsType<List<InventoryUsageRecord>>(Assert.IsType<OkObjectResult>((await controller.GetItemUsage(id)).Result).Value);
        Assert.Single(usage);
    }
}
