using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Data.DatabaseObjects;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Tests;

/// <summary>
/// inventory_items.template_id: set when a part is logged from a template (key or uuid, tenant-consistent),
/// inherited by serialized units, which are numbered from the template inside the split's transaction;
/// templates with items cannot be deleted. The PostgreSQL test covers the reservation SQL and the tenant trigger.
/// </summary>
public sealed class InventoryTemplateLinkTests
{
    private static InventoryAssetTemplate Template(string key, string? organization, int counter = 41) => new()
    {
        Id = Guid.NewGuid(),
        Key = key,
        Name = key,
        OrganizationId = organization,
        IdentifierPattern = "IPC-{number}",
        SequentialCounter = counter
    };

    private static HttpContext Http(string? scope) => new DefaultHttpContext
    {
        User = TestSupport.Caller(scope, "u-eng", HeimdallRoles.Engineer),
        Items = { [TenantScopeMiddleware.ScopeItemKey] = scope ?? TenantScopeMiddleware.UnscopedCacheScope }
    };

    private static InventoryController Inventory(AppDbContext db, string? scope)
    {
        db.CurrentOrganizationId = scope;
        return new InventoryController(new AssetRepository(db), new FakeControllerRepository(), new FakeMemoryCacheService(), stock: new InventoryStockService(db))
        {
            ControllerContext = new ControllerContext { HttpContext = Http(scope) }
        };
    }

    private static JsonElement Part(string templateId, bool bulk = false) => JsonDocument.Parse(JsonSerializer.Serialize(new
    {
        itemType = "HardwareComponent",
        name = bulk ? "IPC-BULK" : "IPC-0042",
        templateId,
        isStockItem = bulk,
        stockQuantity = bulk ? 2 : (int?)null
    })).RootElement;

    private static BaseInventoryItem Created(ActionResult<BaseInventoryItem> result) =>
        Assert.IsAssignableFrom<BaseInventoryItem>(Assert.IsType<CreatedAtActionResult>(result.Result).Value);

    [Fact]
    public async Task LoggingFromATemplate_StoresTheLink_ByKeyOrUuid_AndOnlyForTheItemsOrganisation()
    {
        var factory = TestSupport.NewFactory("template-link");
        var own = Template("tmpl-ipc", "org-a");
        var shared = Template("tmpl-shared", null);
        var foreign = Template("tmpl-b", "org-b");
        await using (var seed = factory.CreateDbContext())
        {
            seed.InventoryAssetTemplates.AddRange(own, shared, foreign);
            await seed.SaveChangesAsync();
        }

        await using var db = factory.CreateDbContext();
        var controller = Inventory(db, "org-a");
        var numbering = new AssetTemplateNumbering(db);

        var byKey = Created(await controller.CreateItem(Part("tmpl-ipc"), numbering));
        Assert.Equal(own.Id, byKey.TemplateId);
        Assert.Equal("org-a", byKey.OrganizationId); // a tenant's item is its organisation's
        Assert.Equal(shared.Id, Created(await controller.CreateItem(Part(shared.Id.ToString()), numbering)).TemplateId);

        // Another organisation's template is not visible to the tenant; a GUID-like typo is not found either.
        Assert.IsType<BadRequestObjectResult>((await controller.CreateItem(Part("tmpl-b"), numbering)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.CreateItem(Part(foreign.Id.ToString()), numbering)).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.CreateItem(JsonDocument.Parse("{\"itemType\":\"HardwareComponent\",\"name\":\"x\",\"templateId\":5}").RootElement, numbering)).Result);

        // A platform administrator sees every template but still cannot link one of another organisation.
        await using var admin = factory.CreateDbContext();
        var platform = Inventory(admin, null);
        var body = JsonDocument.Parse(JsonSerializer.Serialize(new { itemType = "HardwareComponent", name = "x", organizationId = "org-a", templateId = foreign.Id.ToString() })).RootElement;
        Assert.IsType<BadRequestObjectResult>((await platform.CreateItem(body, new AssetTemplateNumbering(admin))).Result);
    }

    [Fact]
    public async Task SerializeOnUse_InheritsTheTemplate_AndNumbersTheUnitFromIt_UnlessNamed()
    {
        var factory = TestSupport.NewFactory("template-serialize");
        var template = Template("tmpl-ipc", "org-a");
        await using (var seed = factory.CreateDbContext())
        {
            seed.InventoryAssetTemplates.Add(template);
            await seed.SaveChangesAsync();
        }
        await using var db = factory.CreateDbContext();
        var controller = Inventory(db, "org-a");
        var bulk = Created(await controller.CreateItem(Part("tmpl-ipc", bulk: true), new AssetTemplateNumbering(db)));

        var numbered = await controller.Serialize(bulk.Id, new InventoryMovementRequestDto { SerialNumber = "SN-1" }, default);
        var unit = Assert.IsType<InventoryMovementResultDto>(Assert.IsType<OkObjectResult>(numbered.Result).Value).SerializedItem!;
        Assert.Equal("IPC-0042", unit.Name);
        Assert.Equal(template.Id, unit.TemplateId);

        var named = await controller.Serialize(bulk.Id, new InventoryMovementRequestDto { SerialNumber = "SN-2", Name = "IPC-SPARE" }, default);
        Assert.Equal("IPC-SPARE", Assert.IsType<InventoryMovementResultDto>(Assert.IsType<OkObjectResult>(named.Result).Value).SerializedItem!.Name);

        // Out of stock: nothing is reserved.
        Assert.IsType<ConflictObjectResult>((await controller.Serialize(bulk.Id, new InventoryMovementRequestDto { SerialNumber = "SN-3" }, default)).Result);
        await using var check = factory.CreateDbContext();
        Assert.Equal(42, (await check.InventoryAssetTemplates.SingleAsync()).SequentialCounter);
    }

    [Fact]
    public async Task ATemplateWithItems_CannotBeDeleted_AndShowsItsUuid()
    {
        var factory = TestSupport.NewFactory("template-delete");
        var template = Template("tmpl-ipc", "org-a");
        await using (var seed = factory.CreateDbContext())
        {
            seed.InventoryAssetTemplates.Add(template);
            seed.InventoryItems.Add(new HardwareComponent { Id = Guid.NewGuid(), Name = "IPC-0001", OrganizationId = "org-a", TemplateId = template.Id });
            await seed.SaveChangesAsync();
        }
        await using var db = factory.CreateDbContext();
        db.CurrentOrganizationId = "org-a";
        var catalogue = new PartsCatalogueController(db) { ControllerContext = new ControllerContext { HttpContext = Http("org-a") } };

        var dto = Assert.IsType<InventoryAssetTemplateDto>((await catalogue.GetAssetTemplate("tmpl-ipc", default)).Value);
        Assert.Equal(template.Id, dto.Uuid);
        var reserved = (await catalogue.NextAssetIdentifier(template.Id.ToString(), default)).Value!;
        Assert.Equal("IPC-0042", reserved.Identifier);
        Assert.IsType<ConflictObjectResult>(await catalogue.DeleteAssetTemplate("tmpl-ipc", default));
    }

    [PostgresFact]
    public async Task OnPostgres_SerializeReservesInTheTransaction_AndTheTriggerRefusesForeignTemplates()
    {
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("template_link");
        var template = Template("tmpl-ipc", "org-a", counter: 0);
        var foreign = Template("tmpl-b", "org-b");
        var bulkId = Guid.NewGuid();
        await using (var seed = ScratchPostgresDatabase.Context(scratch.ConnectionString))
        {
            await ScratchPostgresDatabase.ExecuteDdlAsync(seed.Database, InventoryItemTemplateTenantGuard.CreateSql);
            seed.InventoryAssetTemplates.AddRange(template, foreign);
            seed.InventoryItems.Add(new HardwareComponent { Id = bulkId, Name = "IPC-BULK", OrganizationId = "org-a", TemplateId = template.Id, IsStockItem = true, StockQuantity = 20 });
            await seed.SaveChangesAsync();
        }

        // 20 concurrent splits: every unit gets its own number, all inside the splits' transactions.
        var names = await Task.WhenAll(Enumerable.Range(0, 20).Select(async i =>
        {
            await using var db = ScratchPostgresDatabase.Context(scratch.ConnectionString);
            var result = await new InventoryStockService(db).SerializeAsync(bulkId, new SerializedUnitRequest($"SN-{i}"), new InventoryUsageContext("tech"));
            return result.SerializedItem!.Name;
        }));
        Assert.Equal(Enumerable.Range(1, 20).Select(n => $"IPC-{n:D4}"), names.OrderBy(n => n));

        await using (var db = ScratchPostgresDatabase.Context(scratch.ConnectionString))
        {
            // Out of stock: the transaction rolls back, the counter with it.
            Assert.Equal(StockOperationStatus.InsufficientStock, (await new InventoryStockService(db).SerializeAsync(bulkId, new SerializedUnitRequest("SN-X"), new InventoryUsageContext("tech"))).Status);
        }
        await using (var check = ScratchPostgresDatabase.Context(scratch.ConnectionString))
        {
            Assert.Equal(20, (await check.InventoryAssetTemplates.SingleAsync(t => t.Id == template.Id)).SequentialCounter);
            Assert.Equal(20, await check.InventoryItems.CountAsync(i => i.TemplateId == template.Id && !i.IsStockItem));

            // The trigger: a link to another organisation's template is refused whoever writes it.
            check.InventoryItems.Add(new HardwareComponent { Id = Guid.NewGuid(), Name = "x", OrganizationId = "org-a", TemplateId = foreign.Id });
            var refused = await Assert.ThrowsAsync<DbUpdateException>(() => check.SaveChangesAsync());
            Assert.Contains("another organization", refused.InnerException?.Message ?? refused.Message);
        }
        await using (var restrict = ScratchPostgresDatabase.Context(scratch.ConnectionString))
        {
            // The restricted foreign key: a template with items stays.
            restrict.InventoryAssetTemplates.Remove(await restrict.InventoryAssetTemplates.SingleAsync(t => t.Id == template.Id));
            await Assert.ThrowsAsync<DbUpdateException>(() => restrict.SaveChangesAsync());
        }
    }
}
