using System;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Auto-close and retract write the change history and transition comment in the backend, so a
/// direct backend call records them as the BFF route did.
/// </summary>
public class TicketAutoCloseRetractAuditTests
{
    private static (MaintenanceTicketController Controller, AppDbContext Db, MaintenanceTicket Ticket) Setup(string? callerName)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase("ticket-audit-" + Guid.NewGuid().ToString("N")).Options);
        var ticket = new MaintenanceTicket { Id = Guid.NewGuid(), Title = "Spindle overheat", Status = "InProgress", IsLineStop = true, CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-30) };
        db.MaintenanceTickets.Add(ticket);
        db.SaveChanges();

        var cache = new CacheService(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())), new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance);
        var http = new DefaultHttpContext();
        if (callerName != null)
        {
            http.User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, callerName) }, "Test"));
        }
        var controller = new MaintenanceTicketController(new MaintenanceTicketRepository(db), new TestHubContext(), cache)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        return (controller, db, ticket);
    }

    private static JsonElement LastHistoryEntry(MaintenanceTicket ticket)
    {
        using var doc = JsonDocument.Parse(ticket.ChangeHistory!);
        return doc.RootElement.EnumerateArray().Last().Clone();
    }

    /// <summary>
    /// A repeated "fault cleared" on a closed ticket (a retried command, a second PLC edge) changes nothing: no
    /// second history entry or comment, and ResolvedAt (MTTR) stays.
    /// </summary>
    [Fact]
    public async Task AutoClose_OfAClosedTicket_ChangesNothing()
    {
        var (controller, db, ticket) = Setup("Line Supervisor");
        Assert.IsType<OkObjectResult>(await controller.AutoCloseTicket(ticket.Id, new AutoCloseTicketRequest("M-01", "PLC-7", "Overtemperature cleared", null)));
        var first = await db.MaintenanceTickets.AsNoTracking().SingleAsync();

        Assert.IsType<OkObjectResult>(await controller.AutoCloseTicket(ticket.Id, new AutoCloseTicketRequest("M-01", "PLC-7", "Overtemperature cleared", null)));
        var again = await db.MaintenanceTickets.AsNoTracking().SingleAsync();
        Assert.Equal((first.ResolvedAt, first.ChangeHistory), (again.ResolvedAt, again.ChangeHistory));
        Assert.Single(await db.TicketComments.ToListAsync());
    }

    [Fact]
    public async Task AutoClose_RecordsHistoryAndComment()
    {
        var (controller, db, ticket) = Setup("Line Supervisor");
        var result = await controller.AutoCloseTicket(ticket.Id, new AutoCloseTicketRequest("M-01", "PLC-7", "Overtemperature cleared", null));
        var answered = Assert.IsType<MaintenanceTicket>(Assert.IsType<OkObjectResult>(result).Value);
        // The response carries the transition comment, so clients need no refetch.
        Assert.Contains(answered.Comments, c => c.Content.Contains("Fault condition cleared"));

        var stored = await db.MaintenanceTickets.SingleAsync();
        Assert.Equal("Closed", stored.Status);
        Assert.False(stored.IsLineStop);
        var entry = LastHistoryEntry(stored);
        // The caller is the author of record; the controller named in the body is text only (review r9 A-8).
        Assert.Equal("Line Supervisor", entry.GetProperty("changedBy").GetString());
        Assert.Equal("InProgress", entry.GetProperty("oldValue").GetString());
        Assert.Equal("Closed", entry.GetProperty("newValue").GetString());
        Assert.Equal("Auto-closed by machine: Overtemperature cleared (reported by PLC-7)", entry.GetProperty("note").GetString());

        var comment = await db.TicketComments.SingleAsync();
        Assert.Equal(ticket.Id, comment.MaintenanceTicketId);
        Assert.Equal("Line Supervisor", comment.Author);
        Assert.Contains("Fault condition cleared: Overtemperature cleared", comment.Content);
    }

    [Fact]
    public async Task Retract_RecordsHistoryAndComment_WithTheCallerAsAuthor()
    {
        var (controller, db, ticket) = Setup("kiosk-session-user");
        var result = await controller.RetractTicket(ticket.Id, new RetractTicketRequest("Operator 12", "Raised by mistake"));
        var answered = Assert.IsType<MaintenanceTicket>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Single(answered.Comments);

        var stored = await db.MaintenanceTickets.SingleAsync();
        Assert.Equal("Closed", stored.Status);
        var entry = LastHistoryEntry(stored);
        Assert.Equal("kiosk-session-user", entry.GetProperty("changedBy").GetString());
        Assert.Equal("Ticket retracted: Raised by mistake (on behalf of Operator 12)", entry.GetProperty("note").GetString());

        var comment = await db.TicketComments.SingleAsync();
        Assert.Equal("kiosk-session-user", comment.Author);
        Assert.Equal("Ticket retracted by Operator 12. Reason: Raised by mistake", comment.Content);
    }

    [Fact]
    public async Task History_AppendsToExistingEntries()
    {
        var (controller, db, ticket) = Setup(null);
        ticket.ChangeHistory = "[{\"id\":\"x\",\"field\":\"priority\",\"note\":\"earlier\"}]";
        await db.SaveChangesAsync();

        await controller.RetractTicket(ticket.Id, new RetractTicketRequest(null, null));

        using var doc = JsonDocument.Parse((await db.MaintenanceTickets.SingleAsync()).ChangeHistory!);
        Assert.Equal(2, doc.RootElement.GetArrayLength());
        Assert.Equal("Kiosk Operator", doc.RootElement[1].GetProperty("changedBy").GetString());
    }
}
