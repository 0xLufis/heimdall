using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;
using Heimdall.Backend.Api.Dtos;

namespace Heimdall.Backend.Tests;

/// <summary>Mass-assignment leftovers (2026-11 security review, round 2): reporter and organisation come from the caller.</summary>
public class MassAssignmentRound2Tests
{
    private static DefaultHttpContext Request(string? scope, string userName)
    {
        var http = new DefaultHttpContext { User = TestSupport.Caller(scope == TenantScopeMiddleware.NoOrganizationSentinel ? null : scope, userName, HeimdallRoles.Engineer) };
        http.Items[TenantScopeMiddleware.ScopeItemKey] = scope ?? TenantScopeMiddleware.UnscopedCacheScope;
        return http;
    }

    [Fact]
    public async Task TicketReporter_IsTheCaller_NotTheBody()
    {
        var factory = TestSupport.NewFactory("created-by");
        await using var db = factory.CreateDbContext();
        db.CurrentOrganizationId = "org-a";
        var controller = new MaintenanceTicketController(new MaintenanceTicketRepository(db), new TestHubContext(), new FakeMemoryCacheService(), factory)
        {
            ControllerContext = new ControllerContext { HttpContext = Request("org-a", "Real Reporter") }
        };

        var created = Assert.IsType<MaintenanceTicket>(Assert.IsType<CreatedAtActionResult>(
            (await controller.CreateTicket(TestSupport.Body<CreateTicketRequest>(new MaintenanceTicket { Title = "x", CreatedBy = "The Plant Director" }))).Result).Value);
        Assert.Equal("Real Reporter", created.CreatedBy);
    }

    [Fact]
    public async Task InventoryItem_OfAUserWithoutOrganisation_IsRefused()
    {
        var factory = TestSupport.NewFactory("inventory-orphan");
        await using var db = factory.CreateDbContext();
        db.CurrentOrganizationId = TenantScopeMiddleware.NoOrganizationSentinel;
        var controller = new InventoryController(new AssetRepository(db), new FakeControllerRepository(), new FakeMemoryCacheService())
        {
            ControllerContext = new ControllerContext { HttpContext = Request(TenantScopeMiddleware.NoOrganizationSentinel, "u-orphan") }
        };
        var body = JsonSerializer.SerializeToElement(new { itemType = nameof(HardwareComponent), name = "Drive", organizationId = "org-victim" });
        var refused = Assert.IsType<ObjectResult>((await controller.CreateItem(body)).Result);
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        await using var check = factory.CreateDbContext();
        Assert.Empty(await check.InventoryItems.ToListAsync());

        // A tenant's item still belongs to its organisation whatever the body says.
        db.CurrentOrganizationId = "org-a";
        controller.ControllerContext = new ControllerContext { HttpContext = Request("org-a", "u-a") };
        var created = Assert.IsType<HardwareComponent>(Assert.IsType<CreatedAtActionResult>((await controller.CreateItem(body)).Result).Value);
        Assert.Equal("org-a", created.OrganizationId);
    }

    /// <summary>
    /// A user without an organisation creates no ticket: it used to become a shared row (no organisation) that every
    /// tenant's list and line-stop KPI counted and no tenant could close.
    /// </summary>
    [Fact]
    public async Task Ticket_OfAUserWithoutOrganisation_IsRefused()
    {
        var factory = TestSupport.NewFactory("ticket-orphan");
        await using var db = factory.CreateDbContext();
        db.CurrentOrganizationId = TenantScopeMiddleware.NoOrganizationSentinel;
        var controller = new MaintenanceTicketController(new MaintenanceTicketRepository(db), new TestHubContext(), new FakeMemoryCacheService(), factory)
        {
            ControllerContext = new ControllerContext { HttpContext = Request(TenantScopeMiddleware.NoOrganizationSentinel, "u-orphan") }
        };
        var body = TestSupport.Body<CreateTicketRequest>(new MaintenanceTicket { Title = "x", IsLineStop = true, LineStopDurationMinutes = 50000 });
        var refused = Assert.IsType<ObjectResult>((await controller.CreateTicket(body)).Result);
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        await using var check = factory.CreateDbContext();
        Assert.Empty(await check.MaintenanceTickets.ToListAsync());
    }

    /// <summary>A user without an organisation creates no task board task (it used to become a shared task).</summary>
    [Fact]
    public async Task Task_OfAUserWithoutOrganisation_IsRefused()
    {
        var factory = TestSupport.NewFactory("task-orphan");
        await using var db = factory.CreateDbContext();
        db.CurrentOrganizationId = TenantScopeMiddleware.NoOrganizationSentinel;
        var links = new Heimdall.Backend.Api.Services.TaskTracking.TicketTaskLinkService(db, new MaintenanceTicketRepository(db),
            new Heimdall.Backend.Api.Services.TaskTracking.ITaskTrackerProvider[] { new Heimdall.Backend.Api.Services.TaskTracking.HeimdallTaskBoardProvider(db) });
        var controller = new TaskBoardController(db, links)
        {
            ControllerContext = new ControllerContext { HttpContext = Request(TenantScopeMiddleware.NoOrganizationSentinel, "u-orphan") }
        };
        var refused = Assert.IsType<ObjectResult>((await controller.Create(new UpsertTaskBoardTaskRequest { Title = "x" }, default)).Result);
        Assert.Equal(StatusCodes.Status403Forbidden, refused.StatusCode);
        await using var check = factory.CreateDbContext();
        Assert.Empty(await check.TaskBoardTasks.ToListAsync());
    }

    /// <summary>
    /// The create body is bound to the entity type; only the intake fields may reach the database. Children,
    /// installation links into another tenant, navigation objects, metadata, external id and equipment status
    /// are ignored, and the opening stock is booked in the ledger.
    /// </summary>
    [Fact]
    public async Task InventoryItem_TakesOnlyTheIntakeFields_NotTheGraph()
    {
        var factory = TestSupport.NewFactory("inventory-graph");
        Guid foreignMachine, foreignPart, foreignPc;
        await using (var seed = factory.CreateDbContext())
        {
            var machine = new Machine { Id = Guid.NewGuid(), Name = "Victim line", OrganizationId = "org-b" };
            var part = new HardwareComponent { Id = Guid.NewGuid(), Name = "Victim part", OrganizationId = "org-b" };
            var pc = new ClientPc { Id = Guid.NewGuid(), Name = "Victim PC", OrganizationId = "org-b" };
            seed.InventoryItems.AddRange(machine, part);
            seed.ClientPcs.Add(pc);
            await seed.SaveChangesAsync();
            (foreignMachine, foreignPart, foreignPc) = (machine.Id, part.Id, pc.Id);
        }

        await using var db = factory.CreateDbContext();
        db.CurrentOrganizationId = "org-a";
        var controller = new InventoryController(new AssetRepository(db), new FakeControllerRepository(), new FakeMemoryCacheService(),
            stock: new InventoryStockService(db))
        {
            ControllerContext = new ControllerContext { HttpContext = Request("org-a", "u-a") }
        };
        var body = JsonSerializer.SerializeToElement(new
        {
            itemType = nameof(HardwareComponent),
            name = "Drive",
            displayName = "Servo drive",
            serialNumber = "SN-1",
            storageLocation = "Shelf 3",
            technology = "Servo",
            isStockItem = true,
            stockQuantity = 7,
            minStockThreshold = 2,
            costInHUF = 1000,
            organizationId = "org-b",
            machineId = foreignMachine,
            parentId = foreignPart,
            clientPcId = foreignPc,
            equipmentStatus = "Installed",
            externalId = "ext-1",
            metadata = new { owner = "x" },
            manufacturer = new { name = "Planted Inc" },
            responsibleTeams = new[] { new { name = "Planted team" } },
            children = new[] { new { itemType = nameof(HardwareComponent), name = "Smuggled", organizationId = "org-b" } }
        });

        var created = Assert.IsType<HardwareComponent>(Assert.IsType<CreatedAtActionResult>((await controller.CreateItem(body)).Result).Value);

        await using var check = factory.CreateDbContext();
        var stored = await check.InventoryItems.SingleAsync(i => i.Id == created.Id);
        Assert.Equal(("org-a", "Drive", "Servo drive", "SN-1", "Shelf 3", "Servo"),
            (stored.OrganizationId, stored.Name, stored.DisplayName, stored.SerialNumber, stored.StorageLocation, stored.Technology));
        Assert.Equal((true, (int?)7, (int?)2, (decimal?)1000), (stored.IsStockItem, stored.StockQuantity, stored.MinStockThreshold, stored.CostInHUF));
        Assert.Null(stored.MachineId);
        Assert.Null(stored.ParentId);
        Assert.Null(stored.ClientPcId);
        Assert.Null(stored.ManufacturerId);
        Assert.Null(stored.ExternalId);
        Assert.Null(stored.Metadata);
        Assert.Equal("InStorage", stored.EquipmentStatus);
        Assert.False(await check.InventoryItems.AnyAsync(i => i.Name == "Smuggled"));
        Assert.Empty(await check.Manufacturers.ToListAsync());
        Assert.Empty(await check.ResponsibleTeams.ToListAsync());
        var opening = await check.InventoryUsageRecords.SingleAsync(r => r.InventoryItemId == created.Id);
        Assert.Equal((7, (int?)7, "org-a"), (opening.QuantityDelta, opening.QuantityAfter, opening.OrganizationId));

        // A serialized part has no stock quantity; unknown reference ids and negative numbers are refused.
        var serialized = Assert.IsType<HardwareComponent>(Assert.IsType<CreatedAtActionResult>((await controller.CreateItem(
            JsonSerializer.SerializeToElement(new { itemType = nameof(HardwareComponent), name = "Unit", stockQuantity = 5 }))).Result).Value);
        Assert.Null(serialized.StockQuantity);
        Assert.IsType<BadRequestObjectResult>((await controller.CreateItem(
            JsonSerializer.SerializeToElement(new { itemType = nameof(HardwareComponent), name = "x", manufacturerId = Guid.NewGuid() }))).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.CreateItem(
            JsonSerializer.SerializeToElement(new { itemType = nameof(HardwareComponent), name = "x", supplierId = Guid.NewGuid() }))).Result);
        Assert.IsType<BadRequestObjectResult>((await controller.CreateItem(
            JsonSerializer.SerializeToElement(new { itemType = nameof(HardwareComponent), name = "x", isStockItem = true, stockQuantity = -1 }))).Result);
    }
}
