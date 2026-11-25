using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>Inventory filter tags (manufacturer, status, item type, condition) on the global search.</summary>
public class InventorySearchFilterTests
{
    private static async Task<AppDbContext> SeedAsync()
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"search-filter-{Guid.NewGuid():N}").Options);
        var siemens = new Manufacturer { Id = Guid.NewGuid(), Name = "Siemens" };
        var festo = new Manufacturer { Id = Guid.NewGuid(), Name = "Festo" };
        db.Manufacturers.AddRange(siemens, festo);
        db.InventoryItems.AddRange(
            new HardwareComponent { Id = Guid.NewGuid(), Name = "Drive A", ManufacturerId = siemens.Id, EquipmentStatus = "InStorage" },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "Drive B", ManufacturerId = siemens.Id, EquipmentStatus = "InMachine", Condition = "Used" },
            new HardwareComponent { Id = Guid.NewGuid(), Name = "Valve", ManufacturerId = festo.Id, EquipmentStatus = "InStorage" },
            new SoftwareAsset { Id = Guid.NewGuid(), Name = "Drive firmware", ManufacturerId = siemens.Id, EquipmentStatus = "InStorage" });
        await db.SaveChangesAsync();
        return db;
    }

    private static async Task<List<string>> NamesAsync(AppDbContext db, string? q, string filters)
    {
        var result = await new SearchController(db).Search(q, "inventory", 50, filters);
        var response = Assert.IsType<GlobalSearchResponse>(Assert.IsType<OkObjectResult>(result.Result).Value);
        return response.Inventory.Select(i => i.Name).OrderBy(n => n).ToList();
    }

    [Fact]
    public async Task Filters_NarrowTextSearches_AndWorkWithoutText()
    {
        await using var db = await SeedAsync();
        Assert.Equal(new[] { "Drive A", "Drive B", "Drive firmware" }, await NamesAsync(db, "drive", ""));
        Assert.Equal(new[] { "Drive A", "Drive B" }, await NamesAsync(db, "drive", "manufacturer:siemens,itemType:HardwareComponent"));
        Assert.Equal(new[] { "Drive A" }, await NamesAsync(db, "drive", "itemType:HardwareComponent,status:instorage"));
        Assert.Equal(new[] { "Drive A", "Valve" }, await NamesAsync(db, null, "status:InStorage,itemType:HardwareComponent"));
        Assert.Equal(new[] { "Drive B" }, await NamesAsync(db, null, "condition:used"));
        Assert.Equal(new[] { "Drive A", "Drive B", "Drive firmware", "Valve" }, await NamesAsync(db, null, "manufacturer:Siemens|Festo"));
    }

    [Fact]
    public async Task UnknownFilterKeys_AreRejected()
    {
        await using var db = await SeedAsync();
        Assert.IsType<BadRequestObjectResult>((await new SearchController(db).Search("drive", null, null, "colour:red")).Result);
    }
}
