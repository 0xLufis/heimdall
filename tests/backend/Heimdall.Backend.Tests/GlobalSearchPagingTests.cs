using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Per-kind paging of the global search ("show all" of the launcher) and the preview / action fields
/// every hit carries (controller of a station, station of a controller and of a ticket, open tickets,
/// line stop, stock threshold ...), so the launcher needs no further request.
/// </summary>
public class GlobalSearchPagingTests
{
    private static readonly Guid Station = Guid.Parse("0f6a1d1e-0000-4000-8000-000000000001");
    private static readonly Guid Controller = Guid.Parse("0f6a1d1e-0000-4000-8000-000000000002");
    private static readonly Guid OtherOrgController = Guid.Parse("0f6a1d1e-0000-4000-8000-000000000003");

    private static AppDbContext NewContext() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"GlobalSearchPaging_{Guid.NewGuid():N}").Options);

    private static AppDbContext Seeded(string? organizationId = "org-a")
    {
        var db = NewContext();
        SeedInto(db);
        db.CurrentOrganizationId = organizationId;
        return db;
    }

    internal static void SeedInto(AppDbContext db)
    {
        var station = new Machine
        {
            Id = Station,
            Name = "L07-OP040",
            CustomIdentifier = "LINE-07-OP040",
            PinnedObjectHandle = "7F40",
            Status = "maintenance",
            OrganizationId = "org-a"
        };
        db.Machines.Add(station);
        db.ClientPcs.AddRange(
            new ClientPc { Id = Controller, Name = "IPC-L07-OP040", Hostname = "IPC-L07-OP040", MacAddress = "02:00:00:07:40:01", PinnedObjectHandle = "7F41", OrganizationId = "org-a" },
            new ClientPc { Id = OtherOrgController, Name = "IPC-A-OTHER-ORG", Hostname = "IPC-A-OTHER-ORG", MacAddress = "02:00:00:07:40:02", OrganizationId = "org-b" });
        db.StationControllers.AddRange(
            new StationController { MachineId = Station, ClientPcId = Controller },
            new StationController { MachineId = Station, ClientPcId = OtherOrgController });
        for (var i = 1; i <= 12; i++)
        {
            db.MaintenanceTickets.Add(new MaintenanceTicket
            {
                Id = Guid.NewGuid(),
                TicketNumber = $"TKT-{i:000000}",
                Title = $"Paging fault {i:00}",
                Status = i <= 3 ? "Closed" : "Open",
                Priority = "High",
                IsLineStop = i == 12,
                ReservedBy = i == 12 ? "Anna Tech" : null,
                SlaDueAt = DateTimeOffset.UtcNow.AddHours(4),
                Machine = station,
                ClientPcId = Controller,
                OrganizationId = "org-a",
                CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-i)
            });
        }
        db.InventoryItems.Add(new HardwareComponent
        {
            Id = Guid.NewGuid(),
            Name = "PAGING-BEARING-01",
            IsStockItem = true,
            StockQuantity = 2,
            MinStockThreshold = 5,
            Condition = "Used",
            Machine = station,
            OrganizationId = "org-a"
        });
        db.SaveChanges();
        db.ChangeTracker.Clear();
    }

    private static Task<GlobalSearchResponse> Search(AppDbContext db, string text, int limit, int offset = 0, params string[] kinds) =>
        new GlobalSearchService(db).SearchAsync(new GlobalSearchQuery { Text = text, Limit = limit, Offset = offset, Kinds = kinds, CanSearchUsers = true });

    [Fact]
    public async Task Paging_WalksAKindPageByPage_AndSaysWhenMoreFollow()
    {
        using var db = Seeded();
        var seen = new List<string>();
        for (var offset = 0; ; offset += 5)
        {
            var page = await Search(db, "paging fault", 5, offset, SearchKinds.Tickets);
            seen.AddRange(page.Tickets.Select(t => t.TicketNumber));
            Assert.Equal(offset, page.Offset);
            Assert.Equal(5, page.Limit);
            var paging = page.Paging[SearchKinds.Tickets];
            Assert.Equal(offset, paging.Offset);
            Assert.Equal(page.Tickets.Count, paging.Count);
            if (!paging.HasMore) break;
            Assert.Equal(5, page.Tickets.Count);
        }

        // Every ticket exactly once, across three pages (5 + 5 + 2).
        Assert.Equal(12, seen.Count);
        Assert.Equal(12, seen.Distinct().Count());
    }

    [Fact]
    public async Task Paging_IsReportedForEverySearchedKind()
    {
        using var db = Seeded();
        var result = await Search(db, "l07-op040", 1, 0, SearchKinds.Stations, SearchKinds.Controllers);
        Assert.False(result.Paging[SearchKinds.Stations].HasMore);
        Assert.Equal(1, result.Paging[SearchKinds.Controllers].Count);
        Assert.DoesNotContain(SearchKinds.Tickets, result.Paging.Keys);
    }

    [Fact]
    public async Task Offset_IsClampedAndAPageBeyondTheEndIsEmpty()
    {
        using var db = Seeded();
        var beyond = await Search(db, "paging fault", 5, 100, SearchKinds.Tickets);
        Assert.Empty(beyond.Tickets);
        Assert.False(beyond.Paging[SearchKinds.Tickets].HasMore);

        var negative = await Search(db, "paging fault", 5, -10, SearchKinds.Tickets);
        Assert.Equal(0, negative.Offset);
        var huge = await Search(db, "paging fault", 5, 1_000_000, SearchKinds.Tickets);
        Assert.Equal(GlobalSearchService.MaxOffset, huge.Offset);
    }

    [Fact]
    public async Task StationHits_CarryStatusControllerAndOpenTickets_OfTheCallersOrganizationOnly()
    {
        using var db = Seeded();
        var hit = Assert.Single((await Search(db, "l07-op040", 5, 0, SearchKinds.Stations)).Stations);
        Assert.Equal("maintenance", hit.Status);
        Assert.Equal(Controller, hit.ControllerId);
        Assert.Equal("IPC-L07-OP040", hit.ControllerHostname);
        // The org-b controller sorts first but is not visible to org-a. 12 tickets, 3 closed.
        Assert.Equal(9, hit.OpenTicketCount);
    }

    [Fact]
    public async Task ControllerHits_CarryHandleAndStation()
    {
        using var db = Seeded();
        var hit = (await Search(db, "ipc-l07", 5, 0, SearchKinds.Controllers)).Controllers.Single(c => c.Id == Controller);
        Assert.Equal("7F41", hit.PinnedObjectHandle);
        Assert.Equal(Station, hit.StationId);
        Assert.Equal("L07-OP040", hit.StationName);
    }

    [Fact]
    public async Task TicketHits_CarryStationControllerLineStopAndSla()
    {
        using var db = Seeded();
        var hit = Assert.Single((await Search(db, "TKT-000012", 5, 0, SearchKinds.Tickets)).Tickets);
        Assert.Equal(Station, hit.StationId);
        Assert.Equal("7F40", hit.StationHandle);
        Assert.Equal(Controller, hit.ControllerId);
        Assert.Equal("IPC-L07-OP040", hit.ControllerHostname);
        Assert.True(hit.IsLineStop);
        Assert.Equal("Anna Tech", hit.ReservedBy);
        Assert.NotNull(hit.SlaDueAt);
    }

    [Fact]
    public async Task InventoryHits_CarryStockThresholdConditionAndStation()
    {
        using var db = Seeded();
        var hit = Assert.Single((await Search(db, "paging-bearing", 5, 0, SearchKinds.Inventory)).Inventory);
        Assert.Equal(2, hit.StockQuantity);
        Assert.Equal(5, hit.MinStockThreshold);
        Assert.Equal("Used", hit.Condition);
        Assert.Equal(Station, hit.MachineId);
        Assert.Equal("L07-OP040", hit.MachineName);
    }

    [Fact]
    public async Task Controller_PassesTheOffsetThrough()
    {
        using var db = Seeded();
        var action = await new SearchController(db).Search("paging fault", "tickets", 5, null, 5);
        var body = Assert.IsType<GlobalSearchResponse>(Assert.IsType<OkObjectResult>(action.Result).Value);
        Assert.Equal(5, body.Offset);
        Assert.Equal(5, body.Tickets.Count);
        Assert.True(body.Paging["tickets"].HasMore);
    }

    /// <summary>The same contract against PostgreSQL: the joins and the open-ticket grouping translate to SQL.</summary>
    [PostgresFact]
    public async Task PagingAndPreviewFields_TranslateOnPostgres()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_search_paging");
        await using (var seed = ScratchPostgresDatabase.Context(database.ConnectionString))
        {
            SeedInto(seed);
        }
        await using var db = ScratchPostgresDatabase.Context(database.ConnectionString);
        db.CurrentOrganizationId = "org-a";

        var first = await Search(db, "paging fault", 5, 0, SearchKinds.Tickets);
        var last = await Search(db, "paging fault", 5, 10, SearchKinds.Tickets);
        Assert.True(first.Paging[SearchKinds.Tickets].HasMore);
        Assert.Equal(2, last.Tickets.Count);
        Assert.False(last.Paging[SearchKinds.Tickets].HasMore);

        var station = Assert.Single((await Search(db, "l07-op040", 5, 0, SearchKinds.Stations)).Stations);
        Assert.Equal("IPC-L07-OP040", station.ControllerHostname);
        Assert.Equal(9, station.OpenTicketCount);
        var controller = (await Search(db, "ipc-l07", 5, 0, SearchKinds.Controllers)).Controllers.Single();
        Assert.Equal("L07-OP040", controller.StationName);
        var ticket = Assert.Single((await Search(db, "TKT-000012", 5, 0, SearchKinds.Tickets)).Tickets);
        Assert.Equal("7F40", ticket.StationHandle);
        Assert.Equal("IPC-L07-OP040", ticket.ControllerHostname);
        var item = Assert.Single((await Search(db, "paging-bearing", 5, 0, SearchKinds.Inventory)).Inventory);
        Assert.Equal("L07-OP040", item.MachineName);
    }
}
