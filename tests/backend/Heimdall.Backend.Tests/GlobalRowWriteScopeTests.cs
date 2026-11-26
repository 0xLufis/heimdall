using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Global (organisation-less) tickets and inventory rows: every tenant reads them, only the platform scope changes them
/// (security review r9 A-5; <see cref="TenantWriteScope"/>).
/// </summary>
public class GlobalRowWriteScopeTests
{
    private static async Task<(TestDbContextFactory Factory, Guid GlobalTicket, Guid OwnTicket, Guid GlobalPart, Guid OwnPart)> SeedAsync()
    {
        var factory = TestSupport.NewFactory("global-rows");
        await using var seed = factory.CreateDbContext();
        var globalTicket = new MaintenanceTicket { Title = "Shared station fault", OrganizationId = null };
        var ownTicket = new MaintenanceTicket { Title = "Own fault", OrganizationId = "org-a" };
        var globalPart = new HardwareComponent { Name = "Shared spares", OrganizationId = null, IsStockItem = true, StockQuantity = 5 };
        var ownPart = new HardwareComponent { Name = "Own spares", OrganizationId = "org-a", IsStockItem = true, StockQuantity = 5 };
        seed.MaintenanceTickets.AddRange(globalTicket, ownTicket);
        seed.InventoryItems.AddRange(globalPart, ownPart);
        await seed.SaveChangesAsync();
        return (factory, globalTicket.Id, ownTicket.Id, globalPart.Id, ownPart.Id);
    }

    private static AppDbContext Scoped(TestDbContextFactory factory, string? scope)
    {
        var db = factory.CreateDbContext();
        db.CurrentOrganizationId = scope;
        return db;
    }

    [Fact]
    public async Task TenantTicketWrites_OnAGlobalTicket_AreRefused_OwnAndPlatformAreNot()
    {
        var (factory, globalTicket, ownTicket, _, _) = await SeedAsync();
        await using var tenant = Scoped(factory, "org-a");
        var tickets = new MaintenanceTicketRepository(tenant);

        // Visible (read) ...
        Assert.NotNull(await tickets.GetByIdAsync(globalTicket));
        // ... but not writable.
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tickets.UpdateStatusAsync(globalTicket, "Resolved", "u-a"));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tickets.ReserveAsync(globalTicket, "u-a"));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tickets.QrPickupAsync(globalTicket, "u-a"));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tickets.SetPendingAsync(globalTicket, PendingReason.Parts, null));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tickets.AutoCloseAsync(globalTicket, "PLC", "cleared"));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tickets.RetractAsync(globalTicket, "op", "mistake"));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tickets.AddCommentAsync(globalTicket, "u-a", "hi"));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tickets.EscalateAsync(globalTicket, "urgent", "u-a"));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tickets.DeleteAsync(globalTicket));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => tickets.UpdateAsync(new MaintenanceTicket { Id = globalTicket, Title = "Renamed" }));

        await using (var check = factory.CreateDbContext())
        {
            var stored = await check.MaintenanceTickets.AsNoTracking().SingleAsync(t => t.Id == globalTicket);
            Assert.Equal(("Open", "Shared station fault", (string?)null, false), (stored.Status, stored.Title, stored.ReservedBy, stored.IsEscalated));
            Assert.Empty(await check.TicketComments.ToListAsync());
        }

        Assert.NotNull(await tickets.UpdateStatusAsync(ownTicket, "Resolved", "u-a"));
        await using var platform = Scoped(factory, null);
        Assert.NotNull(await new MaintenanceTicketRepository(platform).UpdateStatusAsync(globalTicket, "Resolved", "root"));
    }

    [Fact]
    public async Task TenantInventoryWrites_OnAGlobalItem_AreRefused()
    {
        var (factory, _, _, globalPart, ownPart) = await SeedAsync();
        await using var tenant = Scoped(factory, "org-a");
        var http = new DefaultHttpContext { User = TestSupport.Caller("org-a", "u-a", HeimdallRoles.Engineer) };
        http.Items[TenantScopeMiddleware.ScopeItemKey] = "org-a";
        var controller = new InventoryController(new AssetRepository(tenant), new FakeControllerRepository(), new FakeMemoryCacheService(),
            stock: new InventoryStockService(tenant))
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        var zero = JsonSerializer.SerializeToElement(new { stockQuantity = 0 });

        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.UpdateItem(globalPart, zero));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.DeleteItem(globalPart));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.Use(globalPart, new InventoryMovementRequestDto { Quantity = 1 }, default));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.Restock(globalPart, new InventoryMovementRequestDto { Quantity = 1 }, default));
        await using (var check = factory.CreateDbContext())
        {
            Assert.Equal(5, (await check.InventoryItems.AsNoTracking().SingleAsync(i => i.Id == globalPart)).StockQuantity);
        }

        // An own item: changed, but a new shared manufacturer / supplier is not created by name.
        Assert.IsType<OkObjectResult>((await controller.UpdateItem(ownPart, zero)).Result);
        var planted = JsonSerializer.SerializeToElement(new { manufacturer = "Planted Inc" });
        Assert.IsType<BadRequestObjectResult>((await controller.UpdateItem(ownPart, planted)).Result);
        var plantedSupplier = JsonSerializer.SerializeToElement(new { supplierId = "Planted Supplies" });
        Assert.IsType<BadRequestObjectResult>((await controller.UpdateItem(ownPart, plantedSupplier)).Result);
        await using (var check = factory.CreateDbContext())
        {
            Assert.Empty(await check.Manufacturers.ToListAsync());
            Assert.Empty(await check.Suppliers.IgnoreQueryFilters().ToListAsync());
        }
    }
}
