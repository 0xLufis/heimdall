using System.Security.Claims;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services.Inventory;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// <c>GET /api/v1/inventory/registry</c>: server-side filters, rollups, KPIs and keyset paging of the parts
/// registry. In-memory provider here; <see cref="InventoryRegistryPostgresTests"/> pages ~10k rows on PostgreSQL.
/// </summary>
public class InventoryRegistryTests
{
    internal static AppDbContext InMemory() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"Registry_{Guid.NewGuid():N}").Options);

    /// <summary>A small registry: serialized hardware, bulk stock in each alert state, software, a station (excluded).</summary>
    private static async Task SeedSmallAsync(AppDbContext db)
    {
        var siemens = new Manufacturer { Id = Guid.NewGuid(), Name = "Siemens" };
        db.Manufacturers.Add(siemens);
        db.InventoryItems.AddRange(
            new Machine { Id = Guid.NewGuid(), Name = "L01-OP010", CustomIdentifier = "L01-OP010" },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "SRV-001", DisplayName = "Servo drive", SerialNumber = "SN-77", ManufacturerId = siemens.Id, CostInHUF = 400_000, StorageLocation = "Shelf A1" },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "SRV-002", DisplayName = "Servo drive", EquipmentStatus = "UnderRepair", Condition = "Used", CostInHUF = 400_000 },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "BLT-001", DisplayName = "Belt", IsStockItem = true, StockQuantity = 50, MinStockThreshold = 10, CostInHUF = 2_000 },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "BLT-002", DisplayName = "Belt narrow", IsStockItem = true, StockQuantity = 5, MinStockThreshold = 10, CostInHUF = 1_000 },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "FUS-001", DisplayName = "Fuse", IsStockItem = true, StockQuantity = 0, MinStockThreshold = 3, CostInHUF = 100 },
            new SoftwareAsset { Id = Guid.NewGuid(), Name = "SW-TIA", DisplayName = "TIA Portal licence", CostInHUF = 800_000, Condition = "Scrap", EquipmentStatus = "Scrapped" });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task Page_ExcludesStations_FiltersInTheDatabase_AndCountsRollupsWithoutFacets()
    {
        await using var db = InMemory();
        await SeedSmallAsync(db);
        var registry = new InventoryRegistryService(db);

        var all = await registry.GetPageAsync(new InventoryRegistryQuery());
        Assert.Equal(6, all.Total);
        Assert.DoesNotContain(all.Items, i => i.Name == "L01-OP010");
        Assert.Equal(new[] { "BLT-001", "BLT-002", "FUS-001", "SRV-001", "SRV-002", "SW-TIA" }, all.Items.Select(i => i.Name));
        Assert.Null(all.NextCursor);
        Assert.Equal("Siemens", all.Items.Single(i => i.Name == "SRV-001").ManufacturerName);
        Assert.Equal("SoftwareAsset", all.Items.Single(i => i.Name == "SW-TIA").ItemType);
        Assert.Equal(6, all.Rollups.All);
        Assert.Equal(4, all.Rollups.Optimal); // two serialized, software, BLT-001
        Assert.Equal(1, all.Rollups.LowStock);
        Assert.Equal(1, all.Rollups.OutOfStock);
        Assert.Equal(3, all.Rollups.Serialized);
        Assert.Equal(3, all.Rollups.Bulk);

        // A facet narrows the rows and the total, not the rollups (they are the buttons' counts).
        var low = await registry.GetPageAsync(new InventoryRegistryQuery { StockAlert = "low_stock" });
        Assert.Equal(new[] { "BLT-002" }, low.Items.Select(i => i.Name));
        Assert.Equal(1, low.Total);
        Assert.Equal(6, low.Rollups.All);
        var bulk = await registry.GetPageAsync(new InventoryRegistryQuery { TrackingType = "bulk" });
        Assert.Equal(3, bulk.Total);

        // Search and category narrow the rollups too.
        var servo = await registry.GetPageAsync(new InventoryRegistryQuery { Q = "servo" });
        Assert.Equal(new[] { "SRV-001", "SRV-002" }, servo.Items.Select(i => i.Name));
        Assert.Equal(2, servo.Rollups.All);
        Assert.Equal(new[] { "SRV-001" }, (await registry.GetPageAsync(new InventoryRegistryQuery { Q = "siemens" })).Items.Select(i => i.Name));
        Assert.Equal(new[] { "SRV-001" }, (await registry.GetPageAsync(new InventoryRegistryQuery { Q = "shelf a" })).Items.Select(i => i.Name));
        Assert.Equal(new[] { "SW-TIA" }, (await registry.GetPageAsync(new InventoryRegistryQuery { Category = "software" })).Items.Select(i => i.Name));
        Assert.Equal(5, (await registry.GetPageAsync(new InventoryRegistryQuery { Category = "hardware" })).Total);
        Assert.Equal(new[] { "SRV-002" }, (await registry.GetPageAsync(new InventoryRegistryQuery { OperationalState = "in_service" })).Items.Select(i => i.Name));
        Assert.Equal(new[] { "SW-TIA" }, (await registry.GetPageAsync(new InventoryRegistryQuery { OperationalState = "broken" })).Items.Select(i => i.Name));
        Assert.Equal(new[] { "SRV-002" }, (await registry.GetPageAsync(new InventoryRegistryQuery { Condition = "used" })).Items.Select(i => i.Name));

        // KPIs cover the whole registry whatever the filter.
        Assert.Equal(6, servo.Kpis.TotalPartsCount);
        Assert.Equal(1, servo.Kpis.LowStockAlertCount);
        Assert.Equal(1, servo.Kpis.OutOfStockAlertCount);
        Assert.Equal(400_000m * 2 + 2_000m * 50 + 1_000m * 5 + 800_000m, servo.Kpis.TotalValuationHuf);
    }

    [Fact]
    public async Task Placement_SplitsStockFromInstalledItems_TheMachineLinkWinsOverTheStatus()
    {
        await using var db = InMemory();
        var station = new Machine { Id = Guid.NewGuid(), Name = "L01-OP010", CustomIdentifier = "L01-OP010" };
        db.InventoryItems.AddRange(
            station,
            new HardwareComponent { Id = Guid.NewGuid(), Name = "A-SHELF", EquipmentStatus = "InStorage" },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "B-NOSTATUS", EquipmentStatus = "" },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "C-BULK", EquipmentStatus = "InStorage", IsStockItem = true, StockQuantity = 4 },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "D-INSTALLED", EquipmentStatus = "InMachine", MachineId = station.Id },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "E-INMACHINE-NOLINK", EquipmentStatus = "InMachine" },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "F-STALE-STORAGE", EquipmentStatus = "InStorage", MachineId = station.Id },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "G-REPAIR-ON-MACHINE", EquipmentStatus = "UnderRepair", MachineId = station.Id },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "H-WORKSHOP", EquipmentStatus = "UnderRepair" },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "I-SCRAPPED", EquipmentStatus = "Scrapped" });
        await db.SaveChangesAsync();
        var registry = new InventoryRegistryService(db);

        var stock = await registry.GetPageAsync(new InventoryRegistryQuery { Placement = "in_stock" });
        Assert.Equal(new[] { "A-SHELF", "B-NOSTATUS", "C-BULK" }, stock.Items.Select(i => i.Name));
        Assert.Equal(3, stock.Total);
        Assert.Equal(3, stock.Rollups.All); // a filter: the rollup buttons count inside it
        Assert.Equal(1, stock.Rollups.Bulk);

        var installed = await registry.GetPageAsync(new InventoryRegistryQuery { Placement = "IN_MACHINE" });
        Assert.Equal(new[] { "D-INSTALLED", "E-INMACHINE-NOLINK", "F-STALE-STORAGE", "G-REPAIR-ON-MACHINE" }, installed.Items.Select(i => i.Name));

        // Unset or "all": everything, including the workshop and scrapped items that are in neither.
        Assert.Equal(9, (await registry.GetPageAsync(new InventoryRegistryQuery())).Total);
        Assert.Equal(9, (await registry.GetPageAsync(new InventoryRegistryQuery { Placement = "all" })).Total);
        await Assert.ThrowsAsync<InventoryRegistryQueryException>(() => registry.GetPageAsync(new InventoryRegistryQuery { Placement = "on_the_moon" }));
    }

    [Theory]
    [InlineData("identifier", "asc")]
    [InlineData("name", "desc")]
    [InlineData("price", "desc")]
    [InlineData("stock", "asc")]
    [InlineData("manufacturer", "asc")]
    [InlineData("location", "desc")]
    public async Task Pages_CoverEveryRowOnce_InTheSortOrder(string sort, string dir)
    {
        await using var db = InMemory();
        await SeedSmallAsync(db);
        var registry = new InventoryRegistryService(db);
        var whole = await registry.GetPageAsync(new InventoryRegistryQuery { Sort = sort, Dir = dir, Limit = 500 });

        var paged = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await registry.GetPageAsync(new InventoryRegistryQuery { Sort = sort, Dir = dir, Limit = 2, Cursor = cursor });
            Assert.True(page.Items.Count <= 2);
            paged.AddRange(page.Items.Select(i => i.Id));
            cursor = page.NextCursor;
        } while (cursor != null);

        Assert.Equal(whole.Items.Select(i => i.Id), paged);
        Assert.Equal(6, paged.Distinct().Count());
    }

    [Fact]
    public async Task Refuses_UnknownValues_AndCursorsOfAnotherSort()
    {
        await using var db = InMemory();
        await SeedSmallAsync(db);
        var registry = new InventoryRegistryService(db);
        var first = await registry.GetPageAsync(new InventoryRegistryQuery { Limit = 2 });
        Assert.NotNull(first.NextCursor);

        await Assert.ThrowsAsync<InventoryRegistryQueryException>(() => registry.GetPageAsync(new InventoryRegistryQuery { Cursor = first.NextCursor, Sort = "price" }));
        await Assert.ThrowsAsync<InventoryRegistryQueryException>(() => registry.GetPageAsync(new InventoryRegistryQuery { Cursor = "not-a-cursor" }));
        await Assert.ThrowsAsync<InventoryRegistryQueryException>(() => registry.GetPageAsync(new InventoryRegistryQuery { Sort = "colour" }));
        await Assert.ThrowsAsync<InventoryRegistryQueryException>(() => registry.GetPageAsync(new InventoryRegistryQuery { StockAlert = "plenty" }));
        Assert.Single((await registry.GetPageAsync(new InventoryRegistryQuery { Limit = 0 })).Items);
    }

    [Fact]
    public async Task Endpoint_AnswersTheTenantsPage_And400ForABadQuery()
    {
        await using var db = InMemory();
        db.InventoryItems.AddRange(
            new HardwareComponent { Id = Guid.NewGuid(), Name = "A-OWN", OrganizationId = "org-a" },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "B-OTHER", OrganizationId = "org-b" },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "G-GLOBAL" });
        await db.SaveChangesAsync();
        db.CurrentOrganizationId = "org-a";

        var controller = new InventoryController(new AssetRepository(db), new FakeControllerRepository(), new FakeMemoryCacheService())
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity()) } }
        };
        var ok = Assert.IsType<OkObjectResult>((await controller.GetRegistry(new InventoryRegistryQuery(), new InventoryRegistryService(db), CancellationToken.None)).Result);
        var page = Assert.IsType<InventoryRegistryPageDto>(ok.Value);
        Assert.Equal(new[] { "A-OWN", "G-GLOBAL" }, page.Items.Select(i => i.Name));

        var bad = await controller.GetRegistry(new InventoryRegistryQuery { Dir = "sideways" }, new InventoryRegistryService(db), CancellationToken.None);
        Assert.IsType<BadRequestObjectResult>(bad.Result);
    }

    [Fact]
    public async Task ItemChanges_TellTheOrganisationWhichItemsChanged()
    {
        await using var db = InMemory();
        var item = new HardwareComponent { Id = Guid.NewGuid(), Name = "BLT-9", OrganizationId = "org-a", IsStockItem = true, StockQuantity = 4 };
        db.InventoryItems.Add(item);
        await db.SaveChangesAsync();
        var hub = new TestHubContext();
        var controller = new InventoryController(new AssetRepository(db), new FakeControllerRepository(), new FakeMemoryCacheService(),
            stock: new Heimdall.Infrastructure.Services.InventoryStockService(db), hub: hub)
            .As(TestSupport.Caller("org-a", "u-tech", Heimdall.Contracts.Security.HeimdallRoles.Technician));

        Assert.IsType<OkObjectResult>((await controller.Restock(item.Id, new InventoryMovementRequestDto { Quantity = 2 }, CancellationToken.None)).Result);
        Assert.IsType<NoContentResult>(await controller.DeleteItem(item.Id));

        var updates = hub.TestClients.TestClient.InventoryUpdates;
        Assert.Equal(new[] { InventoryController.InventoryChangeSources.Changed, InventoryController.InventoryChangeSources.Deleted }, updates.Select(u => u.Source));
        Assert.All(updates, u => Assert.Equal(new[] { item.Id }, u.ItemIds));
        Assert.All(hub.TestClients.Audiences, a => Assert.Contains("org:org-a", a, StringComparison.Ordinal));
    }
}

/// <summary>The registry on PostgreSQL with ~10k items: stable keyset paging, rollups and ILIKE search in SQL.</summary>
public class InventoryRegistryPostgresTests
{
    private const int ItemCount = 10_000;

    [PostgresFact]
    public async Task TenThousandItems_PageThroughInStableOrder_WithMatchingRollups()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_registry");
        var target = database.ConnectionString;

        var maker = new Manufacturer { Id = Guid.NewGuid(), Name = "Beckhoff" };
        var expected = new List<(Guid Id, string Org, bool Stock, int Qty, int Min)>();
        await using (var seed = ScratchPostgresDatabase.Context(target))
        {
            seed.Manufacturers.Add(maker);
            seed.InventoryItems.Add(new Machine { Id = Guid.NewGuid(), Name = "L01-OP010", CustomIdentifier = "L01-OP010", OrganizationId = "org-a" });
            for (var i = 0; i < ItemCount; i++)
            {
                // Repeating names, prices and empty display names: the id tiebreak must keep the order total.
                var stock = i % 3 == 0;
                var qty = stock ? i % 7 : 0;
                var min = stock ? 3 : 0;
                var org = i % 10 == 0 ? "org-b" : "org-a";
                BaseInventoryItem item = i % 5 == 0
                    ? new SoftwareAsset { Name = $"SW-{i % 997:D4}" }
                    : new HardwareComponent { Name = $"HW-{i % 997:D4}" };
                item.Id = Guid.NewGuid();
                item.DisplayName = i % 4 == 0 ? null : $"Part {i % 50}";
                item.OrganizationId = org;
                item.IsStockItem = stock;
                item.StockQuantity = stock ? qty : null;
                item.MinStockThreshold = stock ? min : null;
                item.CostInHUF = (i % 13) * 1000;
                item.StorageLocation = i % 2 == 0 ? $"Shelf {(char)('A' + i % 6)}{i % 9}" : null;
                item.ManufacturerId = i % 8 == 0 ? maker.Id : null;
                seed.InventoryItems.Add(item);
                expected.Add((item.Id, org, stock, qty, min));
            }
            await seed.SaveChangesAsync();
        }

        var orgA = expected.Where(e => e.Org == "org-a").ToList();
        foreach (var (sort, dir) in new[] { ("identifier", "asc"), ("name", "desc"), ("price", "desc"), ("stock", "asc"), ("location", "asc"), ("manufacturer", "desc") })
        {
            await using var db = ScratchPostgresDatabase.Context(target);
            db.CurrentOrganizationId = "org-a";
            var registry = new InventoryRegistryService(db);

            var ids = new List<Guid>();
            string? cursor = null;
            InventoryRegistryPageDto page;
            var pages = 0;
            do
            {
                page = await registry.GetPageAsync(new InventoryRegistryQuery { Sort = sort, Dir = dir, Limit = 500, Cursor = cursor });
                Assert.Equal(orgA.Count, page.Total);
                ids.AddRange(page.Items.Select(i => i.Id));
                cursor = page.NextCursor;
                pages++;
            } while (cursor != null);

            // Every visible row exactly once, the station and the other tenant's rows never.
            Assert.Equal(orgA.Count, ids.Count);
            Assert.Equal(orgA.Count, ids.Distinct().Count());
            Assert.True(ids.ToHashSet().SetEquals(orgA.Select(e => e.Id)), $"{sort} {dir}: other rows than the tenant's");
            Assert.Equal((orgA.Count + 499) / 500, pages);

            // The same order as one ORDER BY key, id over the whole set (the keyset predicate agrees with it).
            await using var check = ScratchPostgresDatabase.Context(target);
            check.CurrentOrganizationId = "org-a";
            var whole = await registry.GetPageAsync(new InventoryRegistryQuery { Sort = sort, Dir = dir, Limit = 500 });
            Assert.Equal(whole.Items.Select(i => i.Id), ids.Take(500));
            var second = await registry.GetPageAsync(new InventoryRegistryQuery { Sort = sort, Dir = dir, Limit = 250, Cursor = (await registry.GetPageAsync(new InventoryRegistryQuery { Sort = sort, Dir = dir, Limit = 250 })).NextCursor });
            Assert.Equal(ids.Skip(250).Take(250), second.Items.Select(i => i.Id));
        }

        await using (var db = ScratchPostgresDatabase.Context(target))
        {
            db.CurrentOrganizationId = "org-a";
            var registry = new InventoryRegistryService(db);
            var first = await registry.GetPageAsync(new InventoryRegistryQuery { Limit = 1 });
            Assert.Equal(orgA.Count, first.Rollups.All);
            Assert.Equal(orgA.Count(e => e.Stock && e.Qty <= 0), first.Rollups.OutOfStock);
            Assert.Equal(orgA.Count(e => e.Stock && e.Qty > 0 && e.Qty <= e.Min), first.Rollups.LowStock);
            Assert.Equal(orgA.Count(e => !e.Stock || e.Qty > e.Min), first.Rollups.Optimal);
            Assert.Equal(orgA.Count(e => e.Stock), first.Rollups.Bulk);
            Assert.Equal(orgA.Count(e => !e.Stock), first.Rollups.Serialized);
            Assert.Equal(orgA.Count, first.Kpis.TotalPartsCount);

            // Facets narrow the total but not the rollups; ILIKE search narrows both.
            var low = await registry.GetPageAsync(new InventoryRegistryQuery { StockAlert = "low_stock", Limit = 1 });
            Assert.Equal(first.Rollups.LowStock, low.Total);
            Assert.Equal(first.Rollups.All, low.Rollups.All);
            var beck = await registry.GetPageAsync(new InventoryRegistryQuery { Q = "BECKH", Limit = 500 });
            Assert.Equal(beck.Total, beck.Rollups.All);
            Assert.True(beck.Total > 0 && beck.Total < orgA.Count);
            Assert.All(beck.Items, i => Assert.Equal("Beckhoff", i.ManufacturerName));
            var percent = await registry.GetPageAsync(new InventoryRegistryQuery { Q = "100%" });
            Assert.Equal(0, percent.Total);
        }
    }
}
