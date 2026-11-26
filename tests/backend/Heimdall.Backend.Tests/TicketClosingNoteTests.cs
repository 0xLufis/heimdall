using System.Reflection;
using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Infrastructure.Services.ClosingNotes;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The structured closing note: resolving needs Issue and Immediate action, the optional parts and the free text are
/// kept, a bare status change does not resolve, the note can be amended later (closed tickets included) with history
/// entries, Lua and machine closes record free text only, and the structurer seam answers "unavailable".
/// </summary>
public class TicketClosingNoteTests
{
    private sealed class Fixture : IAsyncDisposable
    {
        public string DbName { get; } = $"closing-note-{Guid.NewGuid():N}";
        public TestHubContext Hub { get; } = new();

        public AppDbContext Db(string? tenant = null) =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(DbName).Options) { CurrentOrganizationId = tenant };

        public async Task<MaintenanceTicket> AddTicketAsync(string status = "InProgress", string? org = "org-a", bool lineStop = false)
        {
            var ticket = new MaintenanceTicket { Title = "Spindle overheat", Status = status, OrganizationId = org, IsLineStop = lineStop, CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-45) };
            await using var db = Db();
            db.MaintenanceTickets.Add(ticket);
            await db.SaveChangesAsync();
            return ticket;
        }

        public async Task<MaintenanceTicket> TicketAsync(Guid id)
        {
            await using var db = Db();
            return await db.MaintenanceTickets.AsNoTracking().SingleAsync(t => t.Id == id);
        }

        public MaintenanceTicketController Controller(AppDbContext db, string user = "Anna Kovacs", string? org = "org-a") =>
            new MaintenanceTicketController(new MaintenanceTicketRepository(db), Hub, new TestNoCache()).As(TestSupport.Caller(org, user, HeimdallRoles.Technician));

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static List<JsonElement> History(MaintenanceTicket ticket, string? field = null)
    {
        if (string.IsNullOrWhiteSpace(ticket.ChangeHistory)) return new();
        using var doc = JsonDocument.Parse(ticket.ChangeHistory);
        return doc.RootElement.EnumerateArray().Where(e => field == null || (e.TryGetProperty("field", out var f) && f.GetString() == field)).Select(e => e.Clone()).ToList();
    }

    private static ErrorCode CodeOf(IActionResult result, int status)
    {
        var refusal = Assert.IsAssignableFrom<ObjectResult>(result);
        Assert.Equal(status, refusal.StatusCode);
        return Assert.IsType<ApiError>(refusal.Value).Code;
    }

    [Fact]
    public async Task Resolve_StoresTheStructuredNote_AsManual_WithTheFreeText_AndRecordsTheStatusChange()
    {
        await using var f = new Fixture();
        var ticket = await f.AddTicketAsync(lineStop: true);
        await using var db = f.Db();

        var answer = Assert.IsType<OkObjectResult>(await f.Controller(db).ResolveTicket(ticket.Id,
            new ResolveTicketRequest("  Spindle bearing overheated  ", "Replaced the bearing, restarted the line", null, "", "Bearing ran dry, replaced it.")));
        Assert.Equal("Resolved", Assert.IsType<MaintenanceTicket>(answer.Value).Status);

        var stored = await f.TicketAsync(ticket.Id);
        Assert.Equal("Resolved", stored.Status);
        Assert.NotNull(stored.ResolvedAt);
        Assert.NotNull(stored.LineStopDurationMinutes);
        Assert.Equal("Spindle bearing overheated", stored.ClosingNoteIssue);
        Assert.Equal("Replaced the bearing, restarted the line", stored.ClosingNoteImmediateAction);
        Assert.Null(stored.ClosingNoteRootCause);
        Assert.Null(stored.ClosingNoteLongTermAction);
        Assert.Equal("Bearing ran dry, replaced it.", stored.ClosingNoteFreeText);
        Assert.Equal((ClosingNoteSources.Manual, (string?)null, (bool?)null), (stored.ClosingNoteSource, stored.ClosingNoteConverterId, stored.ClosingNoteReviewed));
        Assert.Equal("Anna Kovacs", stored.ClosingNoteRecordedBy);
        var status = Assert.Single(History(stored, "status"));
        Assert.Equal(("InProgress", "Resolved", "Resolved with closing note", "Anna Kovacs"),
            (status.GetProperty("oldValue").GetString(), status.GetProperty("newValue").GetString(), status.GetProperty("note").GetString(), status.GetProperty("changedBy").GetString()));
        Assert.Contains(f.Hub.TestClients.Audiences, a => a.Contains("org:org-a"));
    }

    [Theory]
    [InlineData(null, "Restarted")]
    [InlineData("Overheat", "  ")]
    [InlineData("", "")]
    public async Task Resolve_WithoutIssueOrImmediateAction_IsRefused_AndChangesNothing(string? issue, string? action)
    {
        await using var f = new Fixture();
        var ticket = await f.AddTicketAsync();
        await using var db = f.Db();
        Assert.Equal(ErrorCode.ClosingNoteRequired, CodeOf(await f.Controller(db).ResolveTicket(ticket.Id, new ResolveTicketRequest(issue, action, "Root", "Long", "free")), 400));

        var stored = await f.TicketAsync(ticket.Id);
        Assert.Equal("InProgress", stored.Status);
        Assert.Null(stored.ClosingNoteSource);
        Assert.Null(stored.ClosingNoteRootCause);
    }

    [Fact]
    public async Task Resolve_IsRefused_OnAClosedTicket_AndForOverlongFields()
    {
        await using var f = new Fixture();
        var closed = await f.AddTicketAsync("Closed");
        var open = await f.AddTicketAsync();
        await using var db = f.Db();
        var controller = f.Controller(db);
        Assert.Equal(ErrorCode.TicketAlreadyClosed, CodeOf(await controller.ResolveTicket(closed.Id, new ResolveTicketRequest("Issue", "Action")), 409));
        Assert.Equal(ErrorCode.InvalidInput, CodeOf(await controller.ResolveTicket(open.Id,
            new ResolveTicketRequest("Issue", new string('x', TicketClosingNoteLimits.FieldMaxLength + 1))), 400));
        Assert.IsType<NotFoundObjectResult>(await controller.ResolveTicket(Guid.NewGuid(), new ResolveTicketRequest("Issue", "Action")));
        Assert.Equal("InProgress", (await f.TicketAsync(open.Id)).Status);
    }

    [Fact]
    public async Task APersonsStatusChange_DoesNotResolve_ButClosingDirectlyStaysAStatusChange()
    {
        await using var f = new Fixture();
        var working = await f.AddTicketAsync();
        var duplicate = await f.AddTicketAsync();
        var resolved = await f.AddTicketAsync();
        await using var db = f.Db();
        var controller = f.Controller(db);

        Assert.Equal(ErrorCode.ClosingNoteRequired, CodeOf(await controller.UpdateStatus(working.Id, "resolved"), 400));
        Assert.Equal("InProgress", (await f.TicketAsync(working.Id)).Status);
        // A duplicate or a false alarm is closed without a note (nothing was resolved).
        Assert.IsType<NoContentResult>(await controller.UpdateStatus(duplicate.Id, "Closed"));
        Assert.Null((await f.TicketAsync(duplicate.Id)).ClosingNoteSource);

        // Resolved with a note: closing it, reopening it and closing it again are plain status changes.
        Assert.IsType<OkObjectResult>(await controller.ResolveTicket(resolved.Id, new ResolveTicketRequest("Issue", "Action")));
        Assert.IsType<NoContentResult>(await controller.UpdateStatus(resolved.Id, "Closed"));
        Assert.IsType<NoContentResult>(await controller.UpdateStatus(resolved.Id, "Open"));
        Assert.IsType<NoContentResult>(await controller.UpdateStatus(resolved.Id, "Closed"));
        Assert.Equal("Closed", (await f.TicketAsync(resolved.Id)).Status);
    }

    [Fact]
    public async Task ScriptStatusChanges_StillResolve_AndRecordTheirTextAsFreeTextOnly()
    {
        await using var f = new Fixture();
        var ticket = await f.AddTicketAsync(org: null);
        var noted = await f.AddTicketAsync(org: null);
        await using var db = f.Db();
        var provider = new DbPlantDataProvider(db, new MachineGroupRepository(db), new MaintenanceTicketRepository(db), NullLogger<DbPlantDataProvider>.Instance);

        Assert.True(await provider.UpdateTicketStatusAsync(ticket.Id, "Resolved", "Watchdog cleared the jam"));
        var stored = await f.TicketAsync(ticket.Id);
        Assert.Equal("Resolved", stored.Status);
        Assert.Equal("Watchdog cleared the jam", stored.ClosingNoteFreeText);
        Assert.Equal(ClosingNoteSources.Manual, stored.ClosingNoteSource);
        Assert.Null(stored.ClosingNoteIssue);
        Assert.Null(stored.ClosingNoteImmediateAction);
        Assert.DoesNotContain("Watchdog cleared the jam", stored.Description ?? string.Empty);

        // A note a person wrote is never overwritten by a script; its text goes to the description as before.
        await using (var other = f.Db())
        {
            await new MaintenanceTicketRepository(other).ResolveAsync(noted.Id, new ClosingNoteFields("Issue", "Action", null, null), null, "Anna Kovacs");
        }
        await using var again = f.Db();
        var provider2 = new DbPlantDataProvider(again, new MachineGroupRepository(again), new MaintenanceTicketRepository(again), NullLogger<DbPlantDataProvider>.Instance);
        Assert.True(await provider2.UpdateTicketStatusAsync(noted.Id, "Closed", "Closed by the nightly job"));
        var kept = await f.TicketAsync(noted.Id);
        Assert.Equal(("Issue", (string?)null), (kept.ClosingNoteIssue, kept.ClosingNoteFreeText));
        Assert.Contains("Closed by the nightly job", kept.Description);
    }

    [Fact]
    public async Task AutoClose_RecordsTheMachinesNotesAsFreeText_WithoutOverwritingAPersonsNote()
    {
        await using var f = new Fixture();
        var plain = await f.AddTicketAsync();
        var noted = await f.AddTicketAsync();
        await using var db = f.Db();
        var controller = f.Controller(db, "Line Supervisor");
        Assert.IsType<OkObjectResult>(await controller.ResolveTicket(noted.Id, new ResolveTicketRequest("Jam", "Cleared")));

        Assert.IsType<OkObjectResult>(await controller.AutoCloseTicket(plain.Id, new AutoCloseTicketRequest("M-01", "PLC-7", "Overtemperature cleared", "Self-cleared by watchdog")));
        Assert.IsType<OkObjectResult>(await controller.AutoCloseTicket(noted.Id, new AutoCloseTicketRequest("M-01", "PLC-7", "Cleared", "Machine text")));

        var p = await f.TicketAsync(plain.Id);
        Assert.Equal(("Self-cleared by watchdog", (string?)null, ClosingNoteSources.Manual), (p.ClosingNoteFreeText, p.ClosingNoteIssue, p.ClosingNoteSource));
        var n = await f.TicketAsync(noted.Id);
        Assert.Equal(("Jam", (string?)null), (n.ClosingNoteIssue, n.ClosingNoteFreeText));
    }

    [Fact]
    public async Task Amend_FillsTheOptionalParts_OnAClosedTicket_WithAHistoryEntryPerPart()
    {
        await using var f = new Fixture();
        var ticket = await f.AddTicketAsync();
        await using (var db = f.Db())
        {
            var controller = f.Controller(db);
            Assert.IsType<OkObjectResult>(await controller.ResolveTicket(ticket.Id, new ResolveTicketRequest("Overheat", "Replaced bearing")));
            Assert.IsType<NoContentResult>(await controller.UpdateStatus(ticket.Id, "Closed"));
        }
        await using (var db = f.Db())
        {
            var answer = Assert.IsType<OkObjectResult>(await f.Controller(db, "Bela Nagy").UpdateClosingNote(ticket.Id,
                new UpdateClosingNoteRequest(RootCause: "Lubrication interval too long", LongTermAction: "Shorten the interval to 2 weeks")));
            Assert.Equal("Lubrication interval too long", Assert.IsType<MaintenanceTicket>(answer.Value).ClosingNoteRootCause);
        }
        var stored = await f.TicketAsync(ticket.Id);
        Assert.Equal("Closed", stored.Status);
        Assert.Equal(("Overheat", "Replaced bearing"), (stored.ClosingNoteIssue, stored.ClosingNoteImmediateAction));
        Assert.Equal("Shorten the interval to 2 weeks", stored.ClosingNoteLongTermAction);
        Assert.Equal("Bela Nagy", stored.ClosingNoteRecordedBy);
        var rootCause = Assert.Single(History(stored, "closingNoteRootCause"));
        Assert.Equal(("Bela Nagy", "Lubrication interval too long", "Closing note amended"),
            (rootCause.GetProperty("changedBy").GetString(), rootCause.GetProperty("newValue").GetString(), rootCause.GetProperty("note").GetString()));
        Assert.Single(History(stored, "closingNoteLongTermAction"));

        // Clearing an optional part is an amendment too; an unchanged request writes nothing.
        await using (var db = f.Db())
        {
            Assert.IsType<OkObjectResult>(await f.Controller(db).UpdateClosingNote(ticket.Id, new UpdateClosingNoteRequest(LongTermAction: "")));
            Assert.IsType<OkObjectResult>(await f.Controller(db).UpdateClosingNote(ticket.Id, new UpdateClosingNoteRequest(RootCause: "Lubrication interval too long")));
        }
        var cleared = await f.TicketAsync(ticket.Id);
        Assert.Null(cleared.ClosingNoteLongTermAction);
        Assert.Equal(2, History(cleared, "closingNoteLongTermAction").Count);
        Assert.Single(History(cleared, "closingNoteRootCause"));
    }

    [Fact]
    public async Task Amend_IsRefused_WithoutANote_AndForClearingARequiredPart()
    {
        await using var f = new Fixture();
        var bare = await f.AddTicketAsync();
        var resolved = await f.AddTicketAsync();
        await using var db = f.Db();
        var controller = f.Controller(db);
        Assert.Equal(ErrorCode.ClosingNoteRequired, CodeOf(await controller.UpdateClosingNote(bare.Id, new UpdateClosingNoteRequest(RootCause: "x")), 409));
        Assert.IsType<OkObjectResult>(await controller.ResolveTicket(resolved.Id, new ResolveTicketRequest("Issue", "Action")));
        Assert.Equal(ErrorCode.InvalidInput, CodeOf(await controller.UpdateClosingNote(resolved.Id, new UpdateClosingNoteRequest(Issue: " ")), 400));
        Assert.Equal("Issue", (await f.TicketAsync(resolved.Id)).ClosingNoteIssue);
    }

    [Fact]
    public async Task ALegacyFreeTextNote_CanBeCompletedWithTheStructuredFields()
    {
        await using var f = new Fixture();
        var ticket = await f.AddTicketAsync("Closed");
        await using (var db = f.Db())
        {
            var row = await db.MaintenanceTickets.SingleAsync(t => t.Id == ticket.Id);
            row.ClosingNoteFreeText = "Replaced the fuse";
            row.ClosingNoteSource = ClosingNoteSources.Manual;
            await db.SaveChangesAsync();
        }
        await using (var db = f.Db())
        {
            Assert.IsType<OkObjectResult>(await f.Controller(db).UpdateClosingNote(ticket.Id, new UpdateClosingNoteRequest(Issue: "Fuse blown", ImmediateAction: "Replaced the fuse")));
        }
        var stored = await f.TicketAsync(ticket.Id);
        Assert.Equal(("Fuse blown", "Replaced the fuse", "Replaced the fuse"), (stored.ClosingNoteIssue, stored.ClosingNoteImmediateAction, stored.ClosingNoteFreeText));
    }

    [Fact]
    public async Task ClosingNoteWrites_FollowTheTenancyAndAuthorisationOfTheOtherTicketWrites()
    {
        await using var f = new Fixture();
        var global = await f.AddTicketAsync(org: null);
        var foreign = await f.AddTicketAsync(org: "org-b");
        await using var db = f.Db("org-a");
        var controller = f.Controller(db);
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.ResolveTicket(global.Id, new ResolveTicketRequest("Issue", "Action")));
        Assert.IsType<NotFoundObjectResult>(await controller.ResolveTicket(foreign.Id, new ResolveTicketRequest("Issue", "Action")));
        Assert.IsType<NotFoundObjectResult>(await controller.UpdateClosingNote(foreign.Id, new UpdateClosingNoteRequest(RootCause: "x")));

        static string? PolicyOf(string method) =>
            typeof(MaintenanceTicketController).GetMethod(method)!.GetCustomAttributes<AuthorizeAttribute>().SingleOrDefault()?.Policy;
        Assert.Equal(AuthorizationPolicies.MaintenanceOperations, PolicyOf(nameof(MaintenanceTicketController.ResolveTicket)));
        Assert.Equal(AuthorizationPolicies.MaintenanceOperations, PolicyOf(nameof(MaintenanceTicketController.UpdateClosingNote)));
    }

    [Fact]
    public async Task TheStructurerSeam_IsUnavailable_UntilAConverterIsRegistered()
    {
        await using var f = new Fixture();
        await using var db = f.Db();
        var structurer = new NullClosingNoteStructurer();
        var status = Assert.IsType<ClosingNoteStructurerStatusDto>(Assert.IsType<OkObjectResult>(f.Controller(db).GetClosingNoteStructurer(structurer).Result).Value);
        Assert.Equal(new ClosingNoteStructurerStatusDto(false, null), status);

        var proposal = await structurer.ProposeAsync(new ClosingNoteStructuringRequest(Guid.NewGuid(), "Replaced the fuse", "Line 3 down", null, "High", "OP10", null, true));
        Assert.False(proposal.Available);
        Assert.Null(proposal.Fields);
        Assert.Equal(NullClosingNoteStructurer.UnavailableReason, proposal.Reason);

        // The backend registers the null structurer and nothing else.
        var program = File.ReadAllText(TestRepository.PathOf("src", "backend", "Heimdall.Backend.Api", "Program.cs"));
        Assert.Single(program.Split('\n'), l => l.Contains("IClosingNoteStructurer,", StringComparison.Ordinal));
        Assert.Contains("IClosingNoteStructurer, Heimdall.Infrastructure.Services.ClosingNotes.NullClosingNoteStructurer>()", program);
    }
}
