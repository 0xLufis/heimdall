using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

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
            (await controller.CreateTicket(new MaintenanceTicket { Title = "x", CreatedBy = "The Plant Director" })).Result).Value);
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
}
