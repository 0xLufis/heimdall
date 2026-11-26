using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// What a ticket write may change (security review r9, A-2): the create and update bodies carry the reporter's and
/// editor's fields only; history, timing and KPI fields, the reservation and the status are the server's.
/// </summary>
public class TicketWriteBoundaryTests
{
    private const string ForgedHistory = "[{\"field\":\"status\",\"changedBy\":\"plant_director\",\"note\":\"forged\"}]";

    private static (TestDbContextFactory Factory, AppDbContext Db, MaintenanceTicketController Controller) Host(string org = "org-a", string user = "u-op", string role = HeimdallRoles.Operator)
    {
        var factory = TestSupport.NewFactory("ticket-writes");
        var db = factory.CreateDbContext();
        db.CurrentOrganizationId = org;
        var http = new DefaultHttpContext { User = TestSupport.Caller(org, user, role) };
        http.Items[TenantScopeMiddleware.ScopeItemKey] = org;
        var controller = new MaintenanceTicketController(new MaintenanceTicketRepository(db), new TestHubContext(), new FakeMemoryCacheService(), factory)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        return (factory, db, controller);
    }

    private static async Task<MaintenanceTicket> SeedAsync(TestDbContextFactory factory, string status = "InProgress", string? org = "org-a")
    {
        await using var seed = factory.CreateDbContext();
        var ticket = new MaintenanceTicket
        {
            Title = "Leak",
            Status = status,
            OrganizationId = org,
            IsLineStop = true,
            CreatedAt = DateTimeOffset.UtcNow.AddHours(-2),
            StartedAt = DateTimeOffset.UtcNow.AddHours(-1),
            ReactionTimeMinutes = 60,
            ChangeHistory = "[{\"field\":\"status\",\"changedBy\":\"tech-1\",\"note\":\"real\"}]"
        };
        seed.MaintenanceTickets.Add(ticket);
        await seed.SaveChangesAsync();
        return ticket;
    }

    private static async Task<MaintenanceTicket> StoredAsync(TestDbContextFactory factory, Guid id)
    {
        await using var check = factory.CreateDbContext();
        return await check.MaintenanceTickets.AsNoTracking().SingleAsync(t => t.Id == id);
    }

    /// <summary>The repository no longer copies server-owned fields from a detached body (the old PUT path).</summary>
    [Fact]
    public async Task DetachedUpdate_KeepsHistoryTimingReservationAndStatus()
    {
        var (factory, db, _) = Host();
        var seeded = await SeedAsync(factory);

        var body = await StoredAsync(factory, seeded.Id);
        body.Title = "Leak (edited)";
        body.ChangeHistory = ForgedHistory;
        body.ReactionTimeMinutes = 0.5;
        body.StartedAt = DateTimeOffset.UtcNow;
        body.QrScannedAt = DateTimeOffset.UtcNow;
        body.ReservedBy = "mallory";
        body.Status = "Closed";
        await new MaintenanceTicketRepository(db).UpdateAsync(body);

        var stored = await StoredAsync(factory, seeded.Id);
        Assert.Equal("Leak (edited)", stored.Title);
        Assert.Equal(seeded.ChangeHistory, stored.ChangeHistory);
        Assert.Equal(60, stored.ReactionTimeMinutes);
        Assert.Equal(seeded.StartedAt, stored.StartedAt);
        Assert.Null(stored.QrScannedAt);
        Assert.Null(stored.ReservedBy);
        Assert.Equal("InProgress", stored.Status);
    }

    [Fact]
    public async Task Put_IgnoresServerOwnedFields_AndRecordsALineStopCorrection()
    {
        var (factory, _, controller) = Host();
        var seeded = await SeedAsync(factory);
        var body = JsonSerializer.Deserialize<UpdateTicketRequest>(JsonSerializer.Serialize(new
        {
            id = seeded.Id,
            title = "Leak",
            isLineStop = true,
            lineStopDurationMinutes = 1,
            changeHistory = "[]",
            reactionTimeMinutes = 0.5,
            reservedBy = "mallory",
            status = "Closed",
            resolvedAt = DateTimeOffset.UtcNow
        }), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

        Assert.IsType<NoContentResult>(await controller.UpdateTicket(seeded.Id, body));

        var stored = await StoredAsync(factory, seeded.Id);
        Assert.Equal((60d, (string?)null, "InProgress", (DateTimeOffset?)null), (stored.ReactionTimeMinutes!.Value, stored.ReservedBy, stored.Status, stored.ResolvedAt));
        Assert.Equal(1, stored.LineStopDurationMinutes);
        Assert.Contains("\"note\":\"real\"", stored.ChangeHistory);
        Assert.Contains("\"changedBy\":\"u-op\"", stored.ChangeHistory);
        Assert.Contains("lineStopDurationMinutes", stored.ChangeHistory);
    }

    [Fact]
    public async Task Post_RefusesAClosedTicket_AndIgnoresHistoryTimingAndReservation()
    {
        var (factory, _, controller) = Host();
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);

        var closed = JsonSerializer.Deserialize<CreateTicketRequest>("{\"title\":\"t\",\"status\":\"Closed\"}", web)!;
        Assert.IsType<BadRequestObjectResult>((await controller.CreateTicket(closed)).Result);

        var forgedId = Guid.NewGuid();
        var body = JsonSerializer.Deserialize<CreateTicketRequest>(JsonSerializer.Serialize(new
        {
            id = forgedId,
            title = "t",
            changeHistory = ForgedHistory,
            resolvedAt = DateTimeOffset.UtcNow,
            startedAt = DateTimeOffset.UtcNow.AddDays(-1),
            reactionTimeMinutes = 0.1,
            reservedBy = "mallory",
            qrScannedAt = DateTimeOffset.UtcNow
        }), web)!;
        var created = Assert.IsType<MaintenanceTicket>(Assert.IsType<CreatedAtActionResult>((await controller.CreateTicket(body)).Result).Value);

        var stored = await StoredAsync(factory, created.Id);
        Assert.NotEqual(forgedId, stored.Id);
        Assert.Equal("Open", stored.Status);
        Assert.Null(stored.ChangeHistory);
        Assert.Null(stored.ResolvedAt);
        Assert.Null(stored.StartedAt);
        Assert.Null(stored.ReactionTimeMinutes);
        Assert.Null(stored.ReservedBy);
        Assert.Null(stored.QrScannedAt);

        // A ticket opened as InProgress starts at its creation (reaction time 0).
        var started = Assert.IsType<MaintenanceTicket>(Assert.IsType<CreatedAtActionResult>(
            (await controller.CreateTicket(new CreateTicketRequest { Title = "on site", Status = "inprogress" })).Result).Value);
        Assert.Equal(("InProgress", 0d), (started.Status, started.ReactionTimeMinutes!.Value));
        Assert.Equal(started.CreatedAt, started.StartedAt);
    }

    [Fact]
    public async Task StatusPatch_TakesCanonicalStatusesOnly_AndRecordsTheCaller()
    {
        var (factory, _, controller) = Host();
        var seeded = await SeedAsync(factory, status: "Open");

        Assert.IsType<BadRequestObjectResult>(await controller.UpdateStatus(seeded.Id, "Hacked"));
        Assert.IsType<NoContentResult>(await controller.UpdateStatus(seeded.Id, "resolved"));

        var stored = await StoredAsync(factory, seeded.Id);
        Assert.Equal("Resolved", stored.Status);
        Assert.Contains("\"changedBy\":\"u-op\"", stored.ChangeHistory);
        Assert.Contains("\"newValue\":\"Resolved\"", stored.ChangeHistory);
    }

    [Fact]
    public async Task Put_WithAnUnknownAssignee_IsRefused()
    {
        var (factory, _, controller) = Host();
        var seeded = await SeedAsync(factory);

        var refused = await controller.UpdateTicket(seeded.Id, new UpdateTicketRequest { Title = "Leak", AssignedTo = "nobody@else" });
        Assert.IsType<BadRequestObjectResult>(refused);
        Assert.Null((await StoredAsync(factory, seeded.Id)).AssignedTo);
    }

    /// <summary>A-4: deleting a ticket (comments, history, attachments) needs the force-close right, not ticket access.</summary>
    [Fact]
    public void Delete_NeedsPlantWideAccess_LikeForceClose()
    {
        static string? Policy(string action) => typeof(MaintenanceTicketController).GetMethod(action)!
            .GetCustomAttributes(typeof(Microsoft.AspNetCore.Authorization.AuthorizeAttribute), false)
            .Cast<Microsoft.AspNetCore.Authorization.AuthorizeAttribute>().Single().Policy;
        Assert.Equal(AuthorizationPolicies.PlantWideAccess, Policy(nameof(MaintenanceTicketController.DeleteTicket)));
        Assert.Equal(Policy(nameof(MaintenanceTicketController.ForceCloseTicket)), Policy(nameof(MaintenanceTicketController.DeleteTicket)));
    }

    /// <summary>A-7: a ticket is assigned only to a member of its organisation (the check used the global directory).</summary>
    [Fact]
    public async Task Assignee_MustBeAMemberOfTheTicketsOrganisation()
    {
        var (factory, _, controller) = Host();
        await using (var seed = factory.CreateDbContext())
        {
            seed.AuthUsers.AddRange(new AuthUser { Id = "u-a", Name = "Ann A", Email = "ann@a.test" }, new AuthUser { Id = "u-b", Name = "Bob B", Email = "ceo@b.test" });
            seed.AuthMembers.AddRange(new AuthMember { Id = "m-a", OrganizationId = "org-a", UserId = "u-a" }, new AuthMember { Id = "m-b", OrganizationId = "org-b", UserId = "u-b" });
            await seed.SaveChangesAsync();
        }

        Assert.IsType<BadRequestObjectResult>((await controller.CreateTicket(new CreateTicketRequest { Title = "t", AssignedTo = "ceo@b.test" })).Result);
        var created = Assert.IsType<MaintenanceTicket>(Assert.IsType<CreatedAtActionResult>((await controller.CreateTicket(new CreateTicketRequest { Title = "t", AssignedTo = "ann@a.test" })).Result).Value);
        Assert.IsType<BadRequestObjectResult>(await controller.UpdateTicket(created.Id, new UpdateTicketRequest { Title = "t", AssignedTo = "u-b" }));
        Assert.Equal("ann@a.test", (await StoredAsync(factory, created.Id)).AssignedTo);
    }

    /// <summary>
    /// A hand-over (a changed assignee through <c>PUT</c>) is recorded in the change history with the caller, like a
    /// status change, so the ticket's timeline says who handed it to whom (ui-review r9 E9); an unchanged assignee adds
    /// nothing.
    /// </summary>
    [Fact]
    public async Task Handover_ToAnotherMember_IsRecordedWithTheCaller()
    {
        var (factory, _, controller) = Host();
        await using (var seed = factory.CreateDbContext())
        {
            seed.AuthUsers.AddRange(new AuthUser { Id = "u-a", Name = "Ann A", Email = "ann@a.test" }, new AuthUser { Id = "u-c", Name = "Cid C", Email = "cid@a.test" });
            seed.AuthMembers.AddRange(new AuthMember { Id = "m-a", OrganizationId = "org-a", UserId = "u-a" }, new AuthMember { Id = "m-c", OrganizationId = "org-a", UserId = "u-c" });
            await seed.SaveChangesAsync();
        }
        var created = Assert.IsType<MaintenanceTicket>(Assert.IsType<CreatedAtActionResult>((await controller.CreateTicket(new CreateTicketRequest { Title = "t", AssignedTo = "Ann A" })).Result).Value);

        Assert.IsNotType<BadRequestObjectResult>(await controller.UpdateTicket(created.Id, new UpdateTicketRequest { Title = "t", AssignedTo = "Cid C" }));
        Assert.IsNotType<BadRequestObjectResult>(await controller.UpdateTicket(created.Id, new UpdateTicketRequest { Title = "t2", AssignedTo = "Cid C" }));

        var stored = await StoredAsync(factory, created.Id);
        Assert.Equal("Cid C", stored.AssignedTo);
        var history = System.Text.Json.JsonDocument.Parse(stored.ChangeHistory!).RootElement.EnumerateArray()
            .Where(e => e.GetProperty("field").GetString() == "assignedTo").ToList();
        var entry = Assert.Single(history);
        Assert.Equal("Ann A", entry.GetProperty("oldValue").GetString());
        Assert.Equal("Cid C", entry.GetProperty("newValue").GetString());
        Assert.False(string.IsNullOrWhiteSpace(entry.GetProperty("changedBy").GetString()));
    }
}
