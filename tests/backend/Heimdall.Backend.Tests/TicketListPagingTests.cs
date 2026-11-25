using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services.Tickets;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary><c>GET /api/v1/tickets?limit=</c>: filters, countsByStatus and keyset paging of tickets.</summary>
public class TicketListPagingTests
{
    private static readonly string[] Statuses = { "Open", "InProgress", "Pending", "Resolved", "Closed" };
    private static readonly string[] Priorities = { "Critical", "High", "Medium", "Low" };
    private static readonly DateTimeOffset Start = new(2026, 11, 1, 0, 0, 0, TimeSpan.Zero);

    internal static List<MaintenanceTicket> Seed(AppDbContext db, int count)
    {
        var tickets = new List<MaintenanceTicket>();
        for (var i = 0; i < count; i++)
        {
            tickets.Add(new MaintenanceTicket
            {
                Id = Guid.NewGuid(),
                TicketNumber = $"TKT-{i:D6}",
                Title = i % 11 == 0 ? "Spindle overheating" : $"Fault {i % 37}",
                // Closed dominates, as on a real plant.
                Status = i % 10 < 6 ? "Closed" : Statuses[i % 4],
                Priority = Priorities[i % 4],
                OrganizationId = i % 7 == 0 ? "org-b" : "org-a",
                // Repeating creation times: the id must break the ties.
                CreatedAt = Start.AddMinutes(i % 97),
                SlaDueAt = i % 3 == 0 ? null : Start.AddHours(i % 29)
            });
        }
        db.MaintenanceTickets.AddRange(tickets);
        db.SaveChanges();
        return tickets;
    }

    private static AppDbContext InMemory() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"TicketPages_{Guid.NewGuid():N}").Options);

    internal static async Task<List<Guid>> PageAllAsync(ITicketListService lists, string? status, TicketListQuery query)
    {
        var ids = new List<Guid>();
        string? cursor = null;
        do
        {
            var page = await lists.GetPageAsync(status, new TicketListQuery { Limit = query.Limit, Sort = query.Sort, Dir = query.Dir, Q = query.Q, Priority = query.Priority, Cursor = cursor });
            ids.AddRange(page.Items.Select(t => t.Id));
            cursor = page.NextCursor;
        } while (cursor != null);
        return ids;
    }

    [Fact]
    public async Task Pages_FilterAndCountByStatus_InTheDatabase()
    {
        await using var db = InMemory();
        var all = Seed(db, 300);
        db.CurrentOrganizationId = "org-a";
        var lists = new TicketListService(db);
        var mine = all.Where(t => t.OrganizationId == "org-a").ToList();

        var closed = await lists.GetPageAsync("Closed", new TicketListQuery { Limit = 25 });
        Assert.Equal(25, closed.Items.Count);
        Assert.All(closed.Items, t => Assert.Equal("Closed", t.Status));
        Assert.Equal(mine.Count(t => t.Status == "Closed"), closed.Total);
        // Counts per status ignore the status filter (the kanban headers).
        foreach (var status in Statuses) Assert.Equal(mine.Count(t => t.Status == status), closed.CountsByStatus.GetValueOrDefault(status));

        var spindle = await lists.GetPageAsync(null, new TicketListQuery { Limit = 200, Q = "spindle" });
        Assert.Equal(mine.Count(t => t.Title.Contains("Spindle", StringComparison.Ordinal)), spindle.Total);
        Assert.Equal(spindle.Total, spindle.CountsByStatus.Values.Sum());
        var critical = await lists.GetPageAsync(null, new TicketListQuery { Limit = 1, Priority = "critical" });
        Assert.Equal(mine.Count(t => t.Priority == "Critical"), critical.Total);
    }

    [Theory]
    [InlineData("lifecycle", "asc")]
    [InlineData("created", "desc")]
    [InlineData("priority", "asc")]
    [InlineData("sla", "asc")]
    [InlineData("title", "desc")]
    public async Task Pages_CoverEveryTicketOnce_InTheOrderOfOnePage(string sort, string dir)
    {
        await using var db = InMemory();
        Seed(db, 300);
        db.CurrentOrganizationId = "org-a";
        var lists = new TicketListService(db);
        var whole = await lists.GetPageAsync(null, new TicketListQuery { Limit = 200, Sort = sort, Dir = dir });
        var paged = await PageAllAsync(lists, null, new TicketListQuery { Limit = 7, Sort = sort, Dir = dir });
        Assert.Equal(whole.Total, paged.Count);
        Assert.Equal(paged.Count, paged.Distinct().Count());
        Assert.Equal(whole.Items.Select(t => t.Id), paged.Take(200));
    }

    [Fact]
    public async Task Lifecycle_IsOpenFirst_ThenNewest()
    {
        await using var db = InMemory();
        Seed(db, 120);
        var page = await new TicketListService(db).GetPageAsync(null, new TicketListQuery { Limit = 200 });
        var ranks = page.Items.Select(t => Array.IndexOf(Statuses, t.Status)).ToList();
        Assert.Equal(ranks.OrderBy(r => r), ranks);
        var open = page.Items.Where(t => t.Status == "Open").Select(t => t.CreatedAt).ToList();
        Assert.Equal(open.OrderByDescending(c => c), open);
    }

    [Fact]
    public async Task Refuses_ForeignCursors_AndUnknownSorts()
    {
        await using var db = InMemory();
        Seed(db, 30);
        var lists = new TicketListService(db);
        var first = await lists.GetPageAsync(null, new TicketListQuery { Limit = 5 });
        await Assert.ThrowsAsync<TicketListQueryException>(() => lists.GetPageAsync(null, new TicketListQuery { Limit = 5, Cursor = first.NextCursor, Sort = "title" }));
        await Assert.ThrowsAsync<TicketListQueryException>(() => lists.GetPageAsync(null, new TicketListQuery { Cursor = "garbage" }));
        await Assert.ThrowsAsync<TicketListQueryException>(() => lists.GetPageAsync(null, new TicketListQuery { Sort = "mood" }));
    }
}

/// <summary>Ticket pages on PostgreSQL: the CASE ranks, timestamp and uuid keyset comparisons in SQL.</summary>
public class TicketListPagingPostgresTests
{
    [PostgresFact]
    public async Task TwoThousandTickets_PageInStableOrder_WithCountsByStatus()
    {
        await using var database = await ScratchPostgresDatabase.CreateAsync("heimdall_ticket_pages");
        List<MaintenanceTicket> all;
        await using (var seed = ScratchPostgresDatabase.Context(database.ConnectionString))
        {
            all = TicketListPagingTests.Seed(seed, 2_000);
        }
        var mine = all.Where(t => t.OrganizationId == "org-a").ToList();

        foreach (var (sort, dir) in new[] { ("lifecycle", "asc"), ("created", "desc"), ("priority", "desc"), ("sla", "asc"), ("title", "asc") })
        {
            await using var db = ScratchPostgresDatabase.Context(database.ConnectionString);
            db.CurrentOrganizationId = "org-a";
            var lists = new TicketListService(db);
            var ids = await TicketListPagingTests.PageAllAsync(lists, null, new TicketListQuery { Limit = 200, Sort = sort, Dir = dir });
            Assert.Equal(mine.Count, ids.Count);
            Assert.True(ids.ToHashSet().SetEquals(mine.Select(t => t.Id)), $"{sort} {dir}");
            var first = await lists.GetPageAsync(null, new TicketListQuery { Limit = 200, Sort = sort, Dir = dir });
            Assert.Equal(first.Items.Select(t => t.Id), ids.Take(200));
        }

        await using (var db = ScratchPostgresDatabase.Context(database.ConnectionString))
        {
            db.CurrentOrganizationId = "org-a";
            var lists = new TicketListService(db);
            var closed = await lists.GetPageAsync("Closed", new TicketListQuery { Limit = 25, Q = "FAULT" });
            Assert.Equal(mine.Count(t => t.Status == "Closed" && t.Title.StartsWith("Fault", StringComparison.Ordinal)), closed.Total);
            Assert.Equal(mine.Count(t => t.Title.StartsWith("Fault", StringComparison.Ordinal)), closed.CountsByStatus.Values.Sum());
            var closedIds = await TicketListPagingTests.PageAllAsync(lists, "Closed", new TicketListQuery { Limit = 25 });
            Assert.Equal(mine.Count(t => t.Status == "Closed"), closedIds.Distinct().Count());
        }
    }
}
