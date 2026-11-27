using System.Reflection;
using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services.Escalations;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services.Escalations;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Escalations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Acknowledging a ticket's escalation: the endpoint (who, when, level; idempotent; refused when closed or not
/// escalated; tenancy), the automatic acknowledgement when a person picks up the work (and not when a script changes
/// the status), a higher level making the ticket unacknowledged again, and the matrix clock running on regardless.
/// </summary>
public class TicketEscalationAcknowledgementTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 26, 8, 0, 0, TimeSpan.Zero);

    private sealed class Host : IAsyncDisposable
    {
        public required ServiceProvider Provider { get; init; }
        public required string DbName { get; init; }
        public ManualClock Clock { get; } = new(T0);
        public TestHubContext Hub { get; } = new();

        public AppDbContext Db(string? tenant = null) =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(DbName).Options) { CurrentOrganizationId = tenant };

        public TicketEscalationRunner Runner() =>
            new(Provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new TicketEscalationRunnerOptions { InstanceId = "inst-a", TickSeconds = 30 }),
                NullLogger<TicketEscalationRunner>.Instance, Hub, Clock);

        /// <summary>A Critical ticket of org-a, open for <paramref name="minutes"/> minutes, escalated to <paramref name="level"/> (0 = not).</summary>
        public async Task<MaintenanceTicket> AddTicketAsync(int level = 1, string status = "Open", string? org = "org-a", int minutes = 20)
        {
            var ticket = new MaintenanceTicket
            {
                Title = "Gripper timeout",
                Priority = "Critical",
                Status = status,
                OrganizationId = org,
                CreatedAt = Clock.GetUtcNow().AddMinutes(-minutes),
                SlaDueAt = Clock.GetUtcNow().AddMinutes(240 - minutes)
            };
            await using var db = Db();
            db.MaintenanceTickets.Add(ticket);
            await db.SaveChangesAsync();
            if (level > 0)
            {
                await new TicketEscalationService(db, Clock).EscalateAsync(ticket.Id, level, "test", "System:EscalationMatrix", source: TicketEscalationSources.Matrix);
            }
            return ticket;
        }

        public async Task<MaintenanceTicket> TicketAsync(Guid id)
        {
            await using var db = Db();
            return await db.MaintenanceTickets.AsNoTracking().SingleAsync(t => t.Id == id);
        }

        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    private static Host NewHost()
    {
        var dbName = $"escalation-ack-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        return new Host { Provider = services.BuildServiceProvider(), DbName = dbName };
    }

    private static MaintenanceTicketController Controller(Host host, AppDbContext db, System.Security.Claims.ClaimsPrincipal user) =>
        new MaintenanceTicketController(new MaintenanceTicketRepository(db), host.Hub, new TestNoCache(),
            new TestDbContextFactory(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(host.DbName).Options)).As(user);

    private static System.Security.Claims.ClaimsPrincipal Technician(string name = "Anna Kovacs", string? org = "org-a") =>
        TestSupport.Caller(org, name, HeimdallRoles.Technician);

    private static List<JsonElement> History(MaintenanceTicket ticket, string field)
    {
        if (string.IsNullOrWhiteSpace(ticket.ChangeHistory)) return new();
        using var doc = JsonDocument.Parse(ticket.ChangeHistory);
        return doc.RootElement.EnumerateArray().Where(e => e.TryGetProperty("field", out var f) && f.GetString() == field).Select(e => e.Clone()).ToList();
    }

    [Fact]
    public async Task Acknowledge_RecordsWhoWhenAndTheLevel_InTheTicketAndItsHistory_AndAnnouncesIt()
    {
        await using var host = NewHost();
        var ticket = await host.AddTicketAsync(level: 2);
        await using var db = host.Db();

        var answer = Assert.IsType<OkObjectResult>(await Controller(host, db, Technician()).AcknowledgeEscalation(ticket.Id));
        var answered = Assert.IsType<MaintenanceTicket>(answer.Value);
        Assert.True(answered.EscalationAcknowledged);

        var stored = await host.TicketAsync(ticket.Id);
        Assert.Equal(2, stored.EscalationAcknowledgedLevel);
        Assert.Equal("Anna Kovacs", stored.EscalationAcknowledgedBy);
        Assert.NotNull(stored.EscalationAcknowledgedAt);
        Assert.True(stored.EscalationAcknowledged);
        var entry = Assert.Single(History(stored, TicketEscalationAcknowledgement.HistoryField));
        Assert.Equal("Anna Kovacs", entry.GetProperty("changedBy").GetString());
        Assert.Equal("L2", entry.GetProperty("newValue").GetString());
        Assert.Equal("Escalation L2 acknowledged", entry.GetProperty("note").GetString());
        Assert.Contains(host.Hub.TestClients.Audiences, a => a.Contains("org:org-a"));

        // The escalation panel's read model carries it.
        var state = await new TicketEscalationService(db, host.Clock).GetTicketStateAsync(ticket.Id);
        Assert.True(state!.Acknowledged);
        Assert.Equal((2, "Anna Kovacs"), (state.AcknowledgedLevel!.Value, state.AcknowledgedBy));
    }

    [Fact]
    public async Task Acknowledge_IsIdempotent_TheFirstAcknowledgementStays()
    {
        await using var host = NewHost();
        var ticket = await host.AddTicketAsync(level: 1);
        await using (var db = host.Db()) Assert.IsType<OkObjectResult>(await Controller(host, db, Technician("Anna Kovacs")).AcknowledgeEscalation(ticket.Id));
        var first = await host.TicketAsync(ticket.Id);

        await using (var db = host.Db())
        {
            var again = Assert.IsType<OkObjectResult>(await Controller(host, db, Technician("Bela Nagy")).AcknowledgeEscalation(ticket.Id));
            Assert.True(Assert.IsType<MaintenanceTicket>(again.Value).EscalationAcknowledged);
        }
        var stored = await host.TicketAsync(ticket.Id);
        Assert.Equal("Anna Kovacs", stored.EscalationAcknowledgedBy);
        Assert.Equal(first.EscalationAcknowledgedAt, stored.EscalationAcknowledgedAt);
        Assert.Single(History(stored, TicketEscalationAcknowledgement.HistoryField));
    }

    [Fact]
    public async Task Acknowledge_IsRefused_WithoutAnActiveEscalation_AndOnAClosedTicket()
    {
        await using var host = NewHost();
        var never = await host.AddTicketAsync(level: 0);
        var closed = await host.AddTicketAsync(level: 1, status: "Closed");
        var deescalated = await host.AddTicketAsync(level: 1);
        await using (var db = host.Db()) await new TicketEscalationService(db, host.Clock).DeescalateAsync(deescalated.Id, "Anna Kovacs", null);

        await using var context = host.Db();
        var controller = Controller(host, context, Technician());
        foreach (var id in new[] { never.Id, deescalated.Id })
        {
            var refused = Assert.IsType<ObjectResult>(await controller.AcknowledgeEscalation(id));
            Assert.Equal(409, refused.StatusCode);
            Assert.Equal(ErrorCode.TicketNotEscalated, Assert.IsType<ApiError>(refused.Value).Code);
        }
        var closedRefusal = Assert.IsType<ObjectResult>(await controller.AcknowledgeEscalation(closed.Id));
        Assert.Equal(409, closedRefusal.StatusCode);
        Assert.Equal(ErrorCode.TicketAlreadyClosed, Assert.IsType<ApiError>(closedRefusal.Value).Code);
        Assert.IsType<NotFoundObjectResult>(await controller.AcknowledgeEscalation(Guid.NewGuid()));
        Assert.Null((await host.TicketAsync(closed.Id)).EscalationAcknowledgedAt);
    }

    [Fact]
    public async Task Acknowledge_FollowsTheTenancyRules_OfTheOtherTicketWrites()
    {
        await using var host = NewHost();
        var foreign = await host.AddTicketAsync(level: 1, org: "org-b");
        var global = await host.AddTicketAsync(level: 1, org: null);

        // Another organisation's ticket is invisible (tenant filter); a shared ticket is read-only for tenants.
        await using var db = host.Db("org-a");
        var controller = Controller(host, db, Technician());
        Assert.IsType<NotFoundObjectResult>(await controller.AcknowledgeEscalation(foreign.Id));
        await Assert.ThrowsAsync<TenantWriteDeniedException>(() => controller.AcknowledgeEscalation(global.Id));

        // Same authorisation as the sibling write actions: whoever may work a ticket may acknowledge it.
        static string? PolicyOf(string method) =>
            typeof(MaintenanceTicketController).GetMethod(method)!.GetCustomAttributes<AuthorizeAttribute>().SingleOrDefault()?.Policy;
        Assert.Equal(PolicyOf(nameof(MaintenanceTicketController.UpdateStatus)), PolicyOf(nameof(MaintenanceTicketController.AcknowledgeEscalation)));
        Assert.Equal(AuthorizationPolicies.MaintenanceOperations, PolicyOf(nameof(MaintenanceTicketController.AcknowledgeEscalation)));
    }

    [Fact]
    public async Task ReachingAHigherLevel_MakesTheTicketUnacknowledgedAgain_AndTheMatrixClockRunsOn()
    {
        await using var host = NewHost();
        var ticket = await host.AddTicketAsync(level: 1, minutes: 20); // Critical: L1 15 min, L2 30 min
        await using (var db = host.Db()) Assert.IsType<OkObjectResult>(await Controller(host, db, Technician()).AcknowledgeEscalation(ticket.Id));
        var acknowledged = await host.TicketAsync(ticket.Id);
        var dueBefore = acknowledged.SlaDueAt;

        // Acknowledging does not hold the matrix: L2 is raised when its threshold passes.
        host.Clock.Advance(TimeSpan.FromMinutes(15));
        Assert.Equal(1, (await host.Runner().TickAsync()).Escalated);

        var raised = await host.TicketAsync(ticket.Id);
        Assert.Equal(2, raised.EscalationLevel);
        Assert.False(raised.EscalationAcknowledged);
        Assert.Null(raised.EscalationAcknowledgedLevel);
        Assert.Null(raised.EscalationAcknowledgedBy);
        Assert.Equal(dueBefore, raised.SlaDueAt);
    }

    [Theory]
    [InlineData("Open")]
    [InlineData("Pending")]
    public async Task StartingOrResumingWork_AcknowledgesAsTheCaller(string from)
    {
        await using var host = NewHost();
        var ticket = await host.AddTicketAsync(level: 2, status: from);
        await using var db = host.Db();

        Assert.IsType<NoContentResult>(await Controller(host, db, Technician("Bela Nagy")).UpdateStatus(ticket.Id, "InProgress"));

        var stored = await host.TicketAsync(ticket.Id);
        Assert.True(stored.EscalationAcknowledged);
        Assert.Equal("Bela Nagy", stored.EscalationAcknowledgedBy);
        Assert.Equal("Escalation L2 acknowledged: work picked up", Assert.Single(History(stored, TicketEscalationAcknowledgement.HistoryField)).GetProperty("note").GetString());
    }

    [Fact]
    public async Task OtherStatusChanges_AndScriptStatusChanges_DoNotAcknowledge()
    {
        await using var host = NewHost();
        var pending = await host.AddTicketAsync(level: 1);
        var scripted = await host.AddTicketAsync(level: 1);
        await using (var db = host.Db())
        {
            Assert.IsType<NoContentResult>(await Controller(host, db, Technician()).UpdateStatus(pending.Id, "Pending"));
            // The Lua provider's path: the repository without a person behind it.
            await new MaintenanceTicketRepository(db).UpdateStatusAsync(scripted.Id, "InProgress", "LuaAutomation");
        }
        Assert.False((await host.TicketAsync(pending.Id)).EscalationAcknowledged);
        Assert.False((await host.TicketAsync(scripted.Id)).EscalationAcknowledged);
        Assert.Null((await host.TicketAsync(scripted.Id)).EscalationAcknowledgedBy);
    }

    [Fact]
    public async Task ReserveAndQrPickup_AcknowledgeAsThePersonActing_NotTheNameInTheBody()
    {
        await using var host = NewHost();
        var reserved = await host.AddTicketAsync(level: 1);
        var scanned = await host.AddTicketAsync(level: 3);
        await using (var db = host.Db())
        {
            // The named technician is a member of the ticket's organisation (the assignee rule).
            db.AuthUsers.Add(new AuthUser { Id = "u-else", Name = "Somebody Else", Email = "else@heimdall.local", Role = HeimdallRoles.Technician });
            db.AuthMembers.Add(new AuthMember { Id = "m-else", OrganizationId = "org-a", UserId = "u-else", Role = "member" });
            await db.SaveChangesAsync();
            var controller = Controller(host, db, Technician("Csilla Toth"));
            Assert.IsType<OkObjectResult>(await controller.ReserveTicket(reserved.Id, new ReserveTicketRequest("Somebody Else")));
            Assert.IsType<OkObjectResult>(await controller.QrPickupTicket(scanned.Id, new QrPickupRequest("Somebody Else")));
        }
        var r = await host.TicketAsync(reserved.Id);
        Assert.Equal(("Csilla Toth", 1), (r.EscalationAcknowledgedBy, r.EscalationAcknowledgedLevel!.Value));
        var s = await host.TicketAsync(scanned.Id);
        Assert.Equal(("Csilla Toth", 3), (s.EscalationAcknowledgedBy, s.EscalationAcknowledgedLevel!.Value));
    }

    [Fact]
    public async Task PickingUpWork_WithoutAnEscalation_RecordsNoAcknowledgement()
    {
        await using var host = NewHost();
        var ticket = await host.AddTicketAsync(level: 0);
        await using (var db = host.Db()) Assert.IsType<NoContentResult>(await Controller(host, db, Technician()).UpdateStatus(ticket.Id, "InProgress"));
        var stored = await host.TicketAsync(ticket.Id);
        Assert.Null(stored.EscalationAcknowledgedAt);
        Assert.Empty(History(stored, TicketEscalationAcknowledgement.HistoryField));
    }
}

/// <summary>An <see cref="Heimdall.Backend.Api.Services.ICacheService"/> that caches nothing.</summary>
internal sealed class TestNoCache : Heimdall.Backend.Api.Services.ICacheService
{
    public Task<T?> GetAsync<T>(string key) => Task.FromResult<T?>(default);
    public Task SetAsync<T>(string key, T value, TimeSpan? absoluteExpiration = null, TimeSpan? slidingExpiration = null) => Task.CompletedTask;
    public Task RemoveAsync(string key) => Task.CompletedTask;
    public Task<T> GetOrSetAsync<T>(string key, Func<Task<T>> factory, TimeSpan? expiration = null) => factory();
    public Task InvalidateNamespaceAsync(string ns) => Task.CompletedTask;
    public Task<string> NamespacedKeyAsync(string ns, string key) => Task.FromResult($"{ns}:{key}");
}
