using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.TaskTracking;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>An <see cref="IHttpClientFactory"/> whose clients answer through <see cref="Handler"/> (records every request).</summary>
internal sealed class FakeTrackerHttp : IHttpClientFactory
{
    public Func<HttpRequestMessage, string?, HttpResponseMessage> Handler { get; set; } =
        (_, _) => new HttpResponseMessage(HttpStatusCode.NotFound);
    public List<(HttpRequestMessage Request, string? Body)> Requests { get; } = new();

    public HttpClient CreateClient(string name) => new(new StubHandler(this));

    public static HttpResponseMessage Json(string json, HttpStatusCode status = HttpStatusCode.OK)
        => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    public static string JiraIssue(string key, string statusName, string categoryKey, string summary = "Replace gripper", string id = "10001")
        => JsonSerializer.Serialize(new
        {
            id,
            key,
            fields = new
            {
                summary,
                status = new { name = statusName, statusCategory = new { key = categoryKey } },
                assignee = new { displayName = "Ada Admin" }
            }
        });

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly FakeTrackerHttp _owner;
        public StubHandler(FakeTrackerHttp owner) => _owner = owner;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content == null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
            _owner.Requests.Add((request, body));
            return _owner.Handler(request, body);
        }
    }
}

/// <summary>
/// Ticket task links: the closure gate on every close path, native tasks and auto-close, Jira status mapping,
/// webhooks and the poller.
/// </summary>
public class TicketTaskLinkTests
{
    private sealed class World
    {
        public required AppDbContext Db { get; init; }
        public required MaintenanceTicketRepository Repository { get; init; }
        public required TicketTaskLinkService Links { get; init; }
        public required FakeTrackerHttp Http { get; init; }
        public required MaintenanceTicketController Tickets { get; init; }
        public required TaskBoardController Board { get; init; }
        public required TicketTaskLinkController LinkApi { get; init; }
        public required TestHubContext Hub { get; init; }
        public required string DatabaseName { get; init; }
    }

    private static ClaimsPrincipal User(string name = "tech-1") => TestSupport.Caller(null, name, "technician");

    /// <summary>The DelegationManagement policy of Program.cs (who may lift the closure gate).</summary>
    private static Microsoft.AspNetCore.Authorization.IAuthorizationService LinkAuthorization()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddAuthorization(o => o.AddPolicy(AuthorizationPolicies.DelegationManagement,
            p => p.RequireRole(HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin, HeimdallRoles.PlantDirector, HeimdallRoles.EngineeringAdmin,
                HeimdallRoles.PlantEngineeringManager, HeimdallRoles.GroupLeader, HeimdallRoles.LeadEngineer)));
        return services.BuildServiceProvider().GetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationService>();
    }

    /// <summary>
    /// Review r9 A-6: a ticket user cannot switch off the closure gate by unblocking or unlinking a blocking task that
    /// is not done (the documented override is force-close); leads can, and a done task is unlinked by anyone.
    /// </summary>
    [Fact]
    public async Task ATicketUser_CannotLiftTheClosureGate()
    {
        var w = Create();
        var ticket = await TicketAsync(w);
        var (_, link) = await NativeLinkAsync(w, ticket);
        var user = new TicketTaskLinkController(w.Links, LinkAuthorization()).As(TestSupport.Caller(null, "op-1", HeimdallRoles.Operator));

        var refused = await user.Update(ticket.Id, link.Id, new UpdateTicketTaskLinkRequest { BlocksClosure = false }, default);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(refused.Result).StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await user.Remove(ticket.Id, link.Id, default)).StatusCode);
        Assert.True((await w.Db.TicketTaskLinks.IgnoreQueryFilters().AsNoTracking().SingleAsync()).BlocksClosure);
        AssertBlocked(await w.Tickets.UpdateStatus(ticket.Id, "Closed"));

        // Without an authorization service nobody may (fail closed); a lead may.
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await new TicketTaskLinkController(w.Links).As(TestSupport.PlatformAdmin()).Remove(ticket.Id, link.Id, default)).StatusCode);
        Assert.IsType<NoContentResult>(await w.LinkApi.Remove(ticket.Id, link.Id, default));
    }

    private static World Create(string? databaseName = null)
    {
        var name = databaseName ?? "task-links-" + Guid.NewGuid().ToString("N");
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options);
        var repository = new MaintenanceTicketRepository(db);
        var http = new FakeTrackerHttp();
        var hub = new TestHubContext();
        var cache = new CacheService(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())), new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance);
        var links = new TicketTaskLinkService(db, repository, Providers(db, http), hub, cache);
        return new World
        {
            Db = db,
            Repository = repository,
            Links = links,
            Http = http,
            DatabaseName = name,
            Hub = hub,
            Tickets = new MaintenanceTicketController(repository, hub, cache).As(User()),
            Board = new TaskBoardController(db, links).As(User()),
            // A lead: the tests below unblock and unlink open blocking tasks (review r9 A-6 keeps that to leads).
            LinkApi = new TicketTaskLinkController(links, LinkAuthorization()).As(TestSupport.Caller(null, "tech-1", "technician", HeimdallRoles.GroupLeader))
        };
    }

    private static IEnumerable<ITaskTrackerProvider> Providers(AppDbContext db, FakeTrackerHttp http) => new ITaskTrackerProvider[]
    {
        new HeimdallTaskBoardProvider(db),
        new JiraTaskTrackerProvider(http),
        new GenericTaskTrackerProvider(http)
    };

    private static async Task<MaintenanceTicket> TicketAsync(World w, string status = "Resolved", string? org = null)
    {
        var ticket = new MaintenanceTicket { Title = "Gripper timeout", Status = status, OrganizationId = org, CreatedAt = DateTimeOffset.UtcNow.AddHours(-1) };
        w.Db.MaintenanceTickets.Add(ticket);
        await w.Db.SaveChangesAsync();
        return ticket;
    }

    private static async Task<(TaskBoardTask Task, TicketTaskLinkDto Link)> NativeLinkAsync(World w, MaintenanceTicket ticket, bool blocks = true)
    {
        var created = Assert.IsType<TicketTaskLinkDto>(Assert.IsType<ObjectResult>(
            (await w.LinkApi.Create(ticket.Id, new CreateLinkedTaskRequest { Title = "Order spare gripper", BlocksClosure = blocks }, default)).Result).Value);
        var task = await w.Db.TaskBoardTasks.SingleAsync(t => t.Id.ToString() == created.ExternalId);
        return (task, created);
    }

    private static TaskTrackerConnection JiraConnection(bool cloud = true, bool autoClose = true) => new()
    {
        Name = "Plant Jira",
        Provider = TaskTrackerProviders.Jira,
        BaseUrl = cloud ? "https://acme.atlassian.net" : "https://jira.acme.local",
        Deployment = cloud ? JiraDeployments.Cloud : JiraDeployments.DataCenter,
        Username = cloud ? "bot@acme.test" : null,
        ApiToken = "tok-123",
        WebhookSecret = "hook-secret",
        WebhooksEnabled = true,
        AutoCloseTickets = autoClose
    };

    private static async Task<TicketTaskLink> JiraLinkAsync(World w, MaintenanceTicket ticket, TaskTrackerConnection connection, string key = "MAINT-7", string category = TaskStatusCategories.InProgress)
    {
        var link = new TicketTaskLink
        {
            MaintenanceTicketId = ticket.Id,
            OrganizationId = ticket.OrganizationId,
            Provider = TaskTrackerProviders.Jira,
            ConnectionId = connection.Id,
            ExternalKey = key,
            ExternalId = "10001",
            Status = "In Progress",
            StatusCategory = category
        };
        w.Db.TicketTaskLinks.Add(link);
        await w.Db.SaveChangesAsync();
        return link;
    }

    private static TicketClosureBlockedError AssertBlocked(IActionResult result)
    {
        var conflict = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status409Conflict, conflict.StatusCode);
        var error = Assert.IsType<TicketClosureBlockedError>(conflict.Value);
        Assert.Equal(ErrorCode.TicketClosureBlocked, error.Code);
        return error;
    }

    private static string[] HistoryNotes(MaintenanceTicket ticket)
    {
        using var doc = JsonDocument.Parse(ticket.ChangeHistory ?? "[]");
        return doc.RootElement.EnumerateArray().Select(e => e.GetProperty("note").GetString() ?? string.Empty).ToArray();
    }

    // ------------------------------------------------------------------ closure gate on every close path

    [Fact]
    public async Task StatusPatch_ToClosed_IsRefusedWhileABlockingTaskIsOpen()
    {
        var w = Create();
        var ticket = await TicketAsync(w);
        var (task, _) = await NativeLinkAsync(w, ticket);

        var error = AssertBlocked(await w.Tickets.UpdateStatus(ticket.Id, "Closed"));
        Assert.Equal(ticket.Id, error.TicketId);
        Assert.Equal(task.TaskKey, Assert.Single(error.OpenTasks).Key);
        Assert.Contains(task.TaskKey!, error.Message);
        Assert.Equal("Resolved", (await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task EntityPut_WithClosedStatus_DoesNotCloseTheTicket()
    {
        // The PUT body carries no status (it changes through PATCH /status and the transition endpoints, which
        // pass the gate): a body that says Closed leaves the status as stored.
        var w = Create();
        var ticket = await TicketAsync(w);
        await NativeLinkAsync(w, ticket);
        var body = await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync();
        var stored = body.Status;
        body.Status = "Closed";

        Assert.IsType<NoContentResult>(await w.Tickets.UpdateTicket(ticket.Id, TestSupport.Body<UpdateTicketRequest>(body)));
        Assert.Equal(stored, (await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync()).Status);
        AssertBlocked(await w.Tickets.UpdateStatus(ticket.Id, "Closed"));
    }

    [Fact]
    public async Task Retract_IsRefused_AndMachineAutoClose_ResolvesInstead()
    {
        var w = Create();
        var ticket = await TicketAsync(w, "InProgress");
        await NativeLinkAsync(w, ticket);

        AssertBlocked(await w.Tickets.RetractTicket(ticket.Id, new RetractTicketRequest("Operator", "Mistake")));

        var result = await w.Tickets.AutoCloseTicket(ticket.Id, new AutoCloseTicketRequest("M-1", "PLC-1", "Fault cleared", null));
        var answered = Assert.IsType<MaintenanceTicket>(Assert.IsType<OkObjectResult>(result).Value);
        Assert.Equal("Resolved", answered.Status);
        var stored = await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync();
        Assert.Equal("Resolved", stored.Status);
        Assert.Contains(HistoryNotes(stored), n => n.Contains("closure waits for linked tasks"));
    }

    [Fact]
    public async Task LuaStyleUpdate_OfTheTrackedEntity_StillHitsTheGate()
    {
        var w = Create();
        var ticket = await TicketAsync(w);
        await NativeLinkAsync(w, ticket);

        var provider = new DbPlantDataProvider(w.Db, null!, w.Repository, NullLogger<DbPlantDataProvider>.Instance);
        Assert.False(await provider.UpdateTicketStatusAsync(ticket.Id, "Closed", "script"));
        Assert.Equal("Resolved", (await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync()).Status);

        // The tracked entity itself already says Closed: the repository compares with the stored value.
        var tracked = await w.Repository.GetByIdAsync(ticket.Id);
        tracked!.Status = "Closed";
        await Assert.ThrowsAsync<TicketClosureBlockedException>(() => w.Repository.UpdateAsync(tracked));
    }

    [Fact]
    public async Task NonBlockingAndDoneLinks_DoNotBlock_AndOtherTransitionsAreFree()
    {
        var w = Create();
        var ticket = await TicketAsync(w, "InProgress");
        await NativeLinkAsync(w, ticket, blocks: false);

        Assert.IsType<NoContentResult>(await w.Tickets.UpdateStatus(ticket.Id, "Pending"));
        // A person resolves with a closing note (TicketClosingNoteTests); the gate does not stand in the way.
        Assert.IsType<OkObjectResult>(await w.Tickets.ResolveTicket(ticket.Id, new Heimdall.Backend.Api.Dtos.ResolveTicketRequest("Issue", "Action")));
        Assert.IsType<NoContentResult>(await w.Tickets.UpdateStatus(ticket.Id, "Closed"));
    }

    [Fact]
    public async Task UnknownStatus_BlocksLikeAnOpenTask()
    {
        var w = Create();
        var ticket = await TicketAsync(w);
        var connection = JiraConnection();
        w.Db.TaskTrackerConnections.Add(connection);
        await JiraLinkAsync(w, ticket, connection, category: TaskStatusCategories.Unknown);

        AssertBlocked(await w.Tickets.UpdateStatus(ticket.Id, "Closed"));
    }

    [Fact]
    public async Task ForceClose_ClosesDespiteOpenTasks_AndRecordsTheReason()
    {
        var w = Create();
        var ticket = await TicketAsync(w);
        var (task, _) = await NativeLinkAsync(w, ticket);
        var admin = new MaintenanceTicketController(w.Repository, new TestHubContext(),
            new CacheService(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())), new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance))
            .As(TestSupport.PlatformAdmin("root"));

        Assert.IsType<BadRequestObjectResult>(await admin.ForceCloseTicket(ticket.Id, new ForceCloseTicketRequest { Reason = "" }));
        var result = await admin.ForceCloseTicket(ticket.Id, new ForceCloseTicketRequest { Reason = "Vendor task abandoned" });
        Assert.Equal("Closed", Assert.IsType<MaintenanceTicket>(Assert.IsType<OkObjectResult>(result).Value).Status);

        var stored = await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync();
        var note = HistoryNotes(stored).Last();
        Assert.Contains("Force-closed by administrator: Vendor task abandoned", note);
        Assert.Contains(task.TaskKey!, note);
        Assert.Contains(await w.Db.TicketComments.ToListAsync(), c => c.Author == "root" && c.Content.Contains("force-closed"));
    }

    [Fact]
    public async Task EntityPut_WithoutHistory_KeepsTheServerHistory()
    {
        var w = Create();
        var ticket = await TicketAsync(w, "InProgress");
        await w.Tickets.AutoCloseTicket(ticket.Id, new AutoCloseTicketRequest("M-1", "PLC-1", "cleared", null));
        var body = await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync();
        body.ChangeHistory = null;
        body.Title = "Edited";

        Assert.IsType<NoContentResult>(await w.Tickets.UpdateTicket(ticket.Id, TestSupport.Body<UpdateTicketRequest>(body)));
        Assert.NotEmpty(HistoryNotes(await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync()));
    }

    // ------------------------------------------------------------------ native tasks and auto-close

    [Fact]
    public async Task NativeTaskDone_AutoClosesTheResolvedTicket_WithHistoryAndComment()
    {
        var w = Create();
        var ticket = await TicketAsync(w);
        var (task, link) = await NativeLinkAsync(w, ticket);
        Assert.StartsWith("TASK-", task.TaskKey);
        Assert.Equal(TaskStatusCategories.ToDo, link.StatusCategory);

        var listed = Assert.IsType<TicketTaskLinksDto>(Assert.IsType<OkObjectResult>((await w.LinkApi.List(ticket.Id, default)).Result).Value);
        Assert.False(listed.CanClose);
        Assert.NotNull(listed.ClosureBlockedReason);

        await w.Board.Move(task.Id, new MoveTaskBoardTaskRequest { Status = "InProgress" }, default);
        Assert.Equal("Resolved", (await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync()).Status);

        await w.Board.Move(task.Id, new MoveTaskBoardTaskRequest { Status = "Done" }, default);
        var stored = await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync();
        Assert.Equal("Closed", stored.Status);
        Assert.Contains(HistoryNotes(stored), n => n == $"Auto-closed: linked tasks done ({task.TaskKey})");
        Assert.Contains(await w.Db.TicketComments.ToListAsync(), c => c.Content.Contains("all blocking linked tasks are done"));
        Assert.Equal(TaskStatusCategories.Done, (await w.Db.TicketTaskLinks.AsNoTracking().SingleAsync()).StatusCategory);
    }

    [Fact]
    public async Task NativeTaskDone_DoesNotCloseATicketThatIsNotResolved()
    {
        var w = Create();
        var ticket = await TicketAsync(w, "InProgress");
        var (task, _) = await NativeLinkAsync(w, ticket);

        await w.Board.Move(task.Id, new MoveTaskBoardTaskRequest { Status = "Done" }, default);
        Assert.Equal("InProgress", (await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync()).Status);
        // ... but it can now be closed by hand.
        Assert.IsType<NoContentResult>(await w.Tickets.UpdateStatus(ticket.Id, "Closed"));
    }

    [Fact]
    public async Task AutoClose_WaitsForEveryBlockingTask()
    {
        var w = Create();
        var ticket = await TicketAsync(w);
        var (first, _) = await NativeLinkAsync(w, ticket);
        var (second, _) = await NativeLinkAsync(w, ticket);

        await w.Board.Move(first.Id, new MoveTaskBoardTaskRequest { Status = "Done" }, default);
        Assert.Equal("Resolved", (await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync()).Status);
        await w.Board.Move(second.Id, new MoveTaskBoardTaskRequest { Status = "Done" }, default);
        Assert.Equal("Closed", (await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task LinkByKey_RefusesDuplicates_AndTasksOfAnotherOrganization()
    {
        var w = Create();
        var ticket = await TicketAsync(w);
        var (task, _) = await NativeLinkAsync(w, ticket);

        var duplicate = await w.LinkApi.Add(ticket.Id, new AddTicketTaskLinkRequest { KeyOrUrl = task.TaskKey!.ToLowerInvariant() }, default);
        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsType<ObjectResult>(duplicate.Result).StatusCode);

        var foreign = new TaskBoardTask { Title = "Other plant", OrganizationId = "org-b" };
        w.Db.TaskBoardTasks.Add(foreign);
        await w.Db.SaveChangesAsync();
        var refused = await w.LinkApi.Add(ticket.Id, new AddTicketTaskLinkRequest { KeyOrUrl = foreign.Id.ToString() }, default);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsType<ObjectResult>(refused.Result).StatusCode);

        var missing = await w.LinkApi.Add(ticket.Id, new AddTicketTaskLinkRequest { KeyOrUrl = "TASK-999999" }, default);
        Assert.Equal(StatusCodes.Status400BadRequest, Assert.IsType<ObjectResult>(missing.Result).StatusCode);
    }

    [Fact]
    public async Task UnlinkingOrUnblocking_ReleasesTheGate()
    {
        var w = Create();
        var ticket = await TicketAsync(w);
        var (_, link) = await NativeLinkAsync(w, ticket);

        var patched = await w.LinkApi.Update(ticket.Id, link.Id, new UpdateTicketTaskLinkRequest { BlocksClosure = false }, default);
        Assert.False(Assert.IsType<TicketTaskLinkDto>(Assert.IsType<OkObjectResult>(patched.Result).Value).BlocksClosure);
        Assert.IsType<NoContentResult>(await w.Tickets.UpdateStatus(ticket.Id, "Closed"));
    }

    private static JsonElement[] HistoryOf(World w, Guid ticketId)
    {
        var json = w.Db.MaintenanceTickets.AsNoTracking().Where(t => t.Id == ticketId).Select(t => t.ChangeHistory).Single();
        using var doc = JsonDocument.Parse(json ?? "[]");
        return doc.RootElement.EnumerateArray().Select(e => e.Clone()).ToArray();
    }

    private static string? Text(JsonElement entry, string property)
        => entry.TryGetProperty(property, out var value) && value.ValueKind != JsonValueKind.Null ? value.GetString() : null;

    [Fact]
    public async Task Linking_Unblocking_AndUnlinking_AreWrittenToTheTicketHistory()
    {
        var w = Create();
        var ticket = await TicketAsync(w, status: "InProgress");
        var (task, link) = await NativeLinkAsync(w, ticket);

        // Created and linked: who, which task (key, tracker), blocking.
        var created = Assert.Single(HistoryOf(w, ticket.Id));
        Assert.Equal(TicketTaskLinkService.LinkHistoryField, Text(created, "field"));
        Assert.Equal("tech-1", Text(created, "changedBy"));
        Assert.Null(Text(created, "oldValue"));
        Assert.Equal(task.TaskKey, Text(created, "newValue"));
        Assert.Equal($"Created and linked task {task.TaskKey} on the task board; blocks closure.", Text(created, "note"));
        Assert.True(DateTimeOffset.TryParse(Text(created, "timestamp"), out _));

        // Un-blocking, then a PATCH that changes nothing (no entry), then blocking again.
        await w.LinkApi.Update(ticket.Id, link.Id, new UpdateTicketTaskLinkRequest { BlocksClosure = false }, default);
        await w.LinkApi.Update(ticket.Id, link.Id, new UpdateTicketTaskLinkRequest { BlocksClosure = false }, default);
        await w.LinkApi.Update(ticket.Id, link.Id, new UpdateTicketTaskLinkRequest { BlocksClosure = true }, default);
        var history = HistoryOf(w, ticket.Id);
        Assert.Equal(3, history.Length);
        Assert.Equal(TicketTaskLinkService.BlocksHistoryField, Text(history[1], "field"));
        Assert.Equal(("blocking", "not blocking"), (Text(history[1], "oldValue"), Text(history[1], "newValue")));
        Assert.Equal($"Task {task.TaskKey} on the task board no longer blocks closure.", Text(history[1], "note"));
        Assert.Equal(("not blocking", "blocking"), (Text(history[2], "oldValue"), Text(history[2], "newValue")));

        // Unlinked by someone else.
        var other = new TicketTaskLinkController(w.Links, LinkAuthorization()).As(TestSupport.Caller(null, "tech-2", "technician", HeimdallRoles.LeadEngineer));
        Assert.IsType<NoContentResult>(await other.Remove(ticket.Id, link.Id, default));
        var removed = HistoryOf(w, ticket.Id).Last();
        Assert.Equal(TicketTaskLinkService.LinkHistoryField, Text(removed, "field"));
        Assert.Equal("tech-2", Text(removed, "changedBy"));
        Assert.Equal(task.TaskKey, Text(removed, "oldValue"));
        Assert.Null(Text(removed, "newValue"));
        Assert.StartsWith($"Unlinked task {task.TaskKey} on the task board (", Text(removed, "note"));

        // The status history the repository writes is appended to, not replaced.
        Assert.IsType<NoContentResult>(await w.Tickets.UpdateStatus(ticket.Id, "Closed"));
        Assert.Equal(4, HistoryOf(w, ticket.Id).Count(e => Text(e, "field") is TicketTaskLinkService.LinkHistoryField or TicketTaskLinkService.BlocksHistoryField));
    }

    [Fact]
    public async Task LinkingAJiraIssue_NamesTheConnection_AndARefusedLinkWritesNoHistory()
    {
        var w = Create();
        var ticket = await TicketAsync(w);
        var connection = JiraConnection();
        w.Db.TaskTrackerConnections.Add(connection);
        await w.Db.SaveChangesAsync();
        w.Http.Handler = (_, _) => FakeTrackerHttp.Json(FakeTrackerHttp.JiraIssue("MAINT-9", "In Progress", "indeterminate"));

        await w.LinkApi.Add(ticket.Id, new AddTicketTaskLinkRequest { ConnectionId = connection.Id, KeyOrUrl = "MAINT-9", BlocksClosure = false }, default);
        var duplicate = await w.LinkApi.Add(ticket.Id, new AddTicketTaskLinkRequest { ConnectionId = connection.Id, KeyOrUrl = "MAINT-9" }, default);
        Assert.Equal(StatusCodes.Status409Conflict, Assert.IsType<ObjectResult>(duplicate.Result).StatusCode);

        var entry = Assert.Single(HistoryOf(w, ticket.Id));
        Assert.Equal("MAINT-9", Text(entry, "newValue"));
        Assert.Equal("Linked task MAINT-9 in Plant Jira (jira); does not block closure.", Text(entry, "note"));
    }

    private static TicketTaskLink StoredLink(MaintenanceTicket ticket, string key, string category, bool blocks = true, string? organizationId = null) => new()
    {
        MaintenanceTicketId = ticket.Id,
        OrganizationId = organizationId ?? ticket.OrganizationId,
        Provider = TaskTrackerProviders.Heimdall,
        ExternalKey = key,
        StatusCategory = category,
        BlocksClosure = blocks
    };

    [Fact]
    public async Task TicketLists_CarryTheBlockingTaskCount_AsTheGateCountsIt_EvenUnderATenantFilter()
    {
        var w = Create();
        var held = await TicketAsync(w, org: "org-a");
        var free = await TicketAsync(w, org: "org-a");
        var done = await TicketAsync(w, org: "org-a");
        w.Db.TicketTaskLinks.AddRange(
            StoredLink(held, "TASK-000001", TaskStatusCategories.InProgress),
            StoredLink(held, "TASK-000002", TaskStatusCategories.Unknown),              // unknown blocks (fail closed)
            StoredLink(held, "TASK-000003", TaskStatusCategories.ToDo, organizationId: "org-x"), // hidden from org-a's filter
            StoredLink(held, "TASK-000004", TaskStatusCategories.ToDo, blocks: false),
            StoredLink(held, "TASK-000005", TaskStatusCategories.Done),
            StoredLink(done, "TASK-000006", TaskStatusCategories.Done));
        await w.Db.SaveChangesAsync();
        w.Db.CurrentOrganizationId = "org-a";
        Assert.Equal(5, await w.Db.TicketTaskLinks.CountAsync()); // the filter hides org-x's link from ordinary reads

        void AssertCounts(IEnumerable<MaintenanceTicket> tickets)
        {
            var byId = tickets.ToDictionary(t => t.Id, t => t.BlockingTaskCount);
            Assert.Equal(3, byId[held.Id]);
            Assert.Equal(0, byId[free.Id]);
            Assert.Equal(0, byId[done.Id]);
        }

        // The paged list (one grouped query for the page).
        var page = await new Heimdall.Backend.Api.Services.Tickets.TicketListService(w.Db).GetPageAsync(null, new TicketListQuery { Limit = 50 });
        AssertCounts(page.Items);

        // The whole list, served from the tenant's cache the second time: the counts are fresh each call.
        var http = new DefaultHttpContext();
        http.Items[Heimdall.Backend.Api.Security.TenantScopeMiddleware.ScopeItemKey] = "org-a";
        var tickets = new MaintenanceTicketController(w.Repository, w.Hub, new CacheService(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())), new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance))
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
        static IEnumerable<MaintenanceTicket> Listed(ActionResult<IEnumerable<MaintenanceTicket>> answer)
            => Assert.IsAssignableFrom<IEnumerable<MaintenanceTicket>>(Assert.IsType<OkObjectResult>(answer.Result).Value);
        AssertCounts(Listed(await tickets.GetTickets(null)));
        w.Db.CurrentOrganizationId = null;
        var stillOpen = await w.Db.TicketTaskLinks.SingleAsync(l => l.ExternalKey == "TASK-000001");
        stillOpen.StatusCategory = TaskStatusCategories.Done;
        await w.Db.SaveChangesAsync();
        w.Db.CurrentOrganizationId = "org-a";
        Assert.Equal(2, Listed(await tickets.GetTickets(null)).Single(t => t.Id == held.Id).BlockingTaskCount);

        // One ticket.
        Assert.Equal(2, Assert.IsType<MaintenanceTicket>(Assert.IsType<OkObjectResult>((await tickets.GetTicket(held.Id)).Result).Value).BlockingTaskCount);
    }

    [Fact]
    public async Task LinkChanges_BroadcastTheTicketWithItsNewBlockingTaskCount()
    {
        var w = Create();
        var ticket = await TicketAsync(w, status: "InProgress");
        var (_, link) = await NativeLinkAsync(w, ticket);
        Assert.Equal(1, w.Hub.TestClients.TestClient.UpdatedTickets.Last().BlockingTaskCount);

        await w.LinkApi.Update(ticket.Id, link.Id, new UpdateTicketTaskLinkRequest { BlocksClosure = false }, default);
        Assert.Equal(0, w.Hub.TestClients.TestClient.UpdatedTickets.Last().BlockingTaskCount);
    }

    [Fact]
    public async Task DeletingALinkedTask_IsRefused()
    {
        var w = Create();
        var ticket = await TicketAsync(w);
        var (task, _) = await NativeLinkAsync(w, ticket);
        Assert.IsType<ConflictObjectResult>(await w.Board.Delete(task.Id, default));
    }

    // ------------------------------------------------------------------ Jira

    [Theory]
    [InlineData("done", TaskStatusCategories.Done)]
    [InlineData("indeterminate", TaskStatusCategories.InProgress)]
    [InlineData("new", TaskStatusCategories.ToDo)]
    [InlineData("undefined", TaskStatusCategories.Unknown)]
    public async Task Jira_MapsStatusCategory(string categoryKey, string expected)
    {
        var http = new FakeTrackerHttp { Handler = (_, _) => FakeTrackerHttp.Json(FakeTrackerHttp.JiraIssue("MAINT-7", "Whatever", categoryKey)) };
        var snapshot = await new JiraTaskTrackerProvider(http).GetTaskAsync(JiraConnection(), "MAINT-7");
        Assert.NotNull(snapshot);
        Assert.Equal(expected, snapshot!.StatusCategory);
        Assert.Equal("Whatever", snapshot.Status);
        Assert.Equal("Replace gripper", snapshot.Title);
        Assert.Equal("Ada Admin", snapshot.Assignee);
        Assert.Equal("https://acme.atlassian.net/browse/MAINT-7", snapshot.Url);
    }

    [Fact]
    public async Task Jira_CloudUsesV3AndBasicAuth_DataCenterUsesV2AndBearer()
    {
        var http = new FakeTrackerHttp { Handler = (_, _) => FakeTrackerHttp.Json(FakeTrackerHttp.JiraIssue("MAINT-7", "Done", "done")) };
        var jira = new JiraTaskTrackerProvider(http);

        await jira.GetTaskAsync(JiraConnection(cloud: true), "MAINT-7");
        var cloud = http.Requests.Last().Request;
        Assert.Equal("https://acme.atlassian.net/rest/api/3/issue/MAINT-7?fields=status,summary,assignee", cloud.RequestUri!.ToString());
        Assert.Equal("Basic", cloud.Headers.Authorization!.Scheme);
        Assert.Equal("bot@acme.test:tok-123", Encoding.UTF8.GetString(Convert.FromBase64String(cloud.Headers.Authorization.Parameter!)));

        await jira.GetTaskAsync(JiraConnection(cloud: false), "MAINT-7");
        var dc = http.Requests.Last().Request;
        Assert.StartsWith("https://jira.acme.local/rest/api/2/issue/MAINT-7", dc.RequestUri!.ToString());
        Assert.Equal("Bearer", dc.Headers.Authorization!.Scheme);
        Assert.Equal("tok-123", dc.Headers.Authorization.Parameter);
    }

    [Fact]
    public async Task Jira_NotFoundIsNull_RefusalAndTimeoutThrow()
    {
        var http = new FakeTrackerHttp();
        var jira = new JiraTaskTrackerProvider(http);
        Assert.Null(await jira.GetTaskAsync(JiraConnection(), "MAINT-1"));

        http.Handler = (_, _) => new HttpResponseMessage(HttpStatusCode.Unauthorized);
        var refused = await Assert.ThrowsAsync<TaskTrackerException>(() => jira.GetTaskAsync(JiraConnection(), "MAINT-1"));
        Assert.Equal(401, refused.StatusCode);

        http.Handler = (_, _) => throw new TaskCanceledException("timeout");
        await Assert.ThrowsAsync<TaskTrackerException>(() => jira.GetTaskAsync(JiraConnection(), "MAINT-1"));
    }

    [Theory]
    [InlineData("maint-12", "MAINT-12")]
    [InlineData("https://acme.atlassian.net/browse/MAINT-12", "MAINT-12")]
    [InlineData("https://acme.atlassian.net/jira/software/projects/MAINT/boards/1?selectedIssue=MAINT-12", "MAINT-12")]
    [InlineData("not a key", null)]
    public void Jira_ParsesKeysAndUrls(string input, string? expected)
        => Assert.Equal(expected, new JiraTaskTrackerProvider(new FakeTrackerHttp()).ParseKey(JiraConnection(), input));

    [Fact]
    public async Task Jira_CreateFromTicket_PostsTheIssueAndLinksIt()
    {
        var w = Create();
        var ticket = await TicketAsync(w, "InProgress");
        var connection = JiraConnection();
        connection.DefaultProjectKey = "MAINT";
        w.Db.TaskTrackerConnections.Add(connection);
        await w.Db.SaveChangesAsync();
        w.Http.Handler = (request, _) => request.Method == HttpMethod.Post
            ? FakeTrackerHttp.Json("{\"id\":\"10042\",\"key\":\"MAINT-42\"}", HttpStatusCode.Created)
            : FakeTrackerHttp.Json(FakeTrackerHttp.JiraIssue("MAINT-42", "To Do", "new", id: "10042"));

        var result = await w.LinkApi.Create(ticket.Id, new CreateLinkedTaskRequest { ConnectionId = connection.Id, Description = "Swap the gripper." }, default);
        var link = Assert.IsType<TicketTaskLinkDto>(Assert.IsType<ObjectResult>(result.Result).Value);
        Assert.Equal("MAINT-42", link.ExternalKey);
        Assert.Equal(TaskStatusCategories.ToDo, link.StatusCategory);
        Assert.Equal("Plant Jira", link.ConnectionName);

        var post = w.Http.Requests.First(r => r.Request.Method == HttpMethod.Post);
        Assert.Equal("https://acme.atlassian.net/rest/api/3/issue", post.Request.RequestUri!.ToString());
        using var body = JsonDocument.Parse(post.Body!);
        var fields = body.RootElement.GetProperty("fields");
        Assert.Equal("MAINT", fields.GetProperty("project").GetProperty("key").GetString());
        Assert.Equal("Task", fields.GetProperty("issuetype").GetProperty("name").GetString());
        Assert.Equal("doc", fields.GetProperty("description").GetProperty("type").GetString());
    }

    [Fact]
    public async Task Jira_LinkWhileTrackerIsDown_IsKeptAsUnknownAndBlocks()
    {
        var w = Create();
        var ticket = await TicketAsync(w);
        var connection = JiraConnection();
        w.Db.TaskTrackerConnections.Add(connection);
        await w.Db.SaveChangesAsync();
        w.Http.Handler = (_, _) => throw new HttpRequestException("connection refused");

        var result = await w.LinkApi.Add(ticket.Id, new AddTicketTaskLinkRequest { ConnectionId = connection.Id, KeyOrUrl = "https://acme.atlassian.net/browse/MAINT-9" }, default);
        var link = Assert.IsType<TicketTaskLinkDto>(Assert.IsType<ObjectResult>(result.Result).Value);
        Assert.Equal(TaskStatusCategories.Unknown, link.StatusCategory);
        Assert.NotNull(link.LastSyncError);
        AssertBlocked(await w.Tickets.UpdateStatus(ticket.Id, "Closed"));

        // Manual refresh once Jira answers: done -> the Resolved ticket closes.
        w.Http.Handler = (_, _) => FakeTrackerHttp.Json(FakeTrackerHttp.JiraIssue("MAINT-9", "Done", "done"));
        var refreshed = Assert.IsType<TicketTaskLinksDto>(Assert.IsType<OkObjectResult>((await w.LinkApi.RefreshAll(ticket.Id, default)).Result).Value);
        Assert.Equal("Closed", refreshed.TicketStatus);
    }

    // ------------------------------------------------------------------ webhooks

    private static TaskTrackerWebhookController Webhook(World w, string body, Action<HttpRequest>? configure = null)
    {
        var http = new DefaultHttpContext();
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));
        configure?.Invoke(http.Request);
        return new TaskTrackerWebhookController(w.Db, w.Links, NullLogger<TaskTrackerWebhookController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http }
        };
    }

    private static string JiraEvent(string key, string category)
        => $"{{\"webhookEvent\":\"jira:issue_updated\",\"issue\":{FakeTrackerHttp.JiraIssue(key, category == "done" ? "Done" : "In Progress", category)}}}";

    private static string Sign(string secret, string body)
        => "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(body))).ToLowerInvariant();

    [Fact]
    public async Task Webhook_RefusesMissingOrWrongSecrets()
    {
        var w = Create();
        var connection = JiraConnection();
        w.Db.TaskTrackerConnections.Add(connection);
        await w.Db.SaveChangesAsync();
        var body = JiraEvent("MAINT-7", "done");

        Assert.IsType<UnauthorizedObjectResult>(await Webhook(w, body).Receive(connection.Id, null, default));
        Assert.IsType<UnauthorizedObjectResult>(await Webhook(w, body).Receive(connection.Id, "wrong", default));
        Assert.IsType<UnauthorizedObjectResult>(await Webhook(w, body, r => r.Headers["X-Hub-Signature"] = Sign("wrong", body)).Receive(connection.Id, null, default));
        // A valid signature of another body is no signature of this one.
        Assert.IsType<UnauthorizedObjectResult>(await Webhook(w, body, r => r.Headers["X-Hub-Signature"] = Sign("hook-secret", "{}")).Receive(connection.Id, "hook-secret", default));
        Assert.IsType<UnauthorizedObjectResult>(await Webhook(w, body).Receive(Guid.NewGuid(), "hook-secret", default));

        connection.WebhooksEnabled = false;
        await w.Db.SaveChangesAsync();
        Assert.IsType<UnauthorizedObjectResult>(await Webhook(w, body).Receive(connection.Id, "hook-secret", default));
    }

    [Fact]
    public async Task Webhook_SignedJiraEvent_UpdatesTheLinkAndAutoCloses()
    {
        var w = Create();
        var ticket = await TicketAsync(w);
        var connection = JiraConnection();
        w.Db.TaskTrackerConnections.Add(connection);
        await JiraLinkAsync(w, ticket, connection);
        var body = JiraEvent("MAINT-7", "done");

        var result = await Webhook(w, body, r => r.Headers["X-Hub-Signature"] = Sign("hook-secret", body)).Receive(connection.Id, null, default);
        Assert.IsType<OkObjectResult>(result);
        Assert.Equal(TaskStatusCategories.Done, (await w.Db.TicketTaskLinks.AsNoTracking().SingleAsync()).StatusCategory);
        var stored = await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync();
        Assert.Equal("Closed", stored.Status);
        Assert.Contains(HistoryNotes(stored), n => n.Contains("MAINT-7"));
        Assert.Equal("Plant Jira (webhook)", JsonDocument.Parse(stored.ChangeHistory!).RootElement.EnumerateArray().Last().GetProperty("changedBy").GetString());
    }

    [Fact]
    public async Task Webhook_TokenInQuery_IsAccepted_AndAutoCloseCanBeTurnedOff()
    {
        var w = Create();
        var ticket = await TicketAsync(w);
        var connection = JiraConnection(autoClose: false);
        w.Db.TaskTrackerConnections.Add(connection);
        await JiraLinkAsync(w, ticket, connection);

        Assert.IsType<OkObjectResult>(await Webhook(w, JiraEvent("MAINT-7", "done")).Receive(connection.Id, "hook-secret", default));
        Assert.Equal(TaskStatusCategories.Done, (await w.Db.TicketTaskLinks.AsNoTracking().SingleAsync()).StatusCategory);
        // Auto-close is off for this connection: the ticket stays Resolved but may now be closed by hand.
        Assert.Equal("Resolved", (await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync()).Status);
        Assert.IsType<NoContentResult>(await w.Tickets.UpdateStatus(ticket.Id, "Closed"));
    }

    // ------------------------------------------------------------------ generic tracker

    [Fact]
    public async Task Generic_ReadsDottedPropertyNames_AndMapsDoneValues()
    {
        var http = new FakeTrackerHttp
        {
            Handler = (_, _) => FakeTrackerHttp.Json("{\"id\":42,\"fields\":{\"System.State\":\"Closed\",\"System.Title\":\"Fix conveyor\"}}")
        };
        var connection = new TaskTrackerConnection
        {
            Name = "Azure DevOps",
            Provider = TaskTrackerProviders.Generic,
            BaseUrl = "https://dev.azure.com/acme/plant",
            ApiToken = "pat",
            SettingsJson = "{\"statusUrlTemplate\":\"{baseUrl}/_apis/wit/workitems/{key}?api-version=7.1\",\"statusPath\":\"fields.System.State\",\"titlePath\":\"fields.System.Title\",\"doneValues\":[\"Closed\",\"Done\"],\"inProgressValues\":[\"Active\"],\"authScheme\":\"Basic\"}"
        };
        var provider = new GenericTaskTrackerProvider(http);
        Assert.Equal("42", provider.ParseKey(connection, "https://dev.azure.com/acme/plant/_workitems/edit/42"));

        var snapshot = await provider.GetTaskAsync(connection, "42");
        Assert.Equal(TaskStatusCategories.Done, snapshot!.StatusCategory);
        Assert.Equal("Fix conveyor", snapshot.Title);
        var request = http.Requests.Single().Request;
        Assert.Equal("https://dev.azure.com/acme/plant/_apis/wit/workitems/42?api-version=7.1", request.RequestUri!.ToString());
        Assert.StartsWith("Basic ", request.Headers.GetValues("Authorization").Single());
    }

    [Fact]
    public void Generic_StatusMapping()
    {
        var settings = new GenericTrackerSettings { DoneValues = new() { "closed" }, InProgressValues = new() { "in review" } };
        Assert.Equal(TaskStatusCategories.Done, GenericTaskTrackerProvider.MapStatus(settings, "CLOSED"));
        Assert.Equal(TaskStatusCategories.InProgress, GenericTaskTrackerProvider.MapStatus(settings, "In Review"));
        Assert.Equal(TaskStatusCategories.ToDo, GenericTaskTrackerProvider.MapStatus(settings, "open"));
        Assert.Equal(TaskStatusCategories.Unknown, GenericTaskTrackerProvider.MapStatus(settings, null));
    }

    // ------------------------------------------------------------------ poller

    private static (TaskLinkStatusPoller Poller, ServiceProvider Services) Poller(World w, ManualClock clock)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(w.DatabaseName).Options));
        services.AddScoped<IMaintenanceTicketRepository>(sp => new MaintenanceTicketRepository(sp.GetRequiredService<AppDbContext>()));
        services.AddSingleton<IHttpClientFactory>(w.Http);
        services.AddScoped<ITaskTrackerProvider, HeimdallTaskBoardProvider>();
        services.AddScoped<ITaskTrackerProvider, JiraTaskTrackerProvider>();
        services.AddScoped<ITaskTrackerProvider, GenericTaskTrackerProvider>();
        services.AddScoped(sp => new TicketTaskLinkService(sp.GetRequiredService<AppDbContext>(), sp.GetRequiredService<IMaintenanceTicketRepository>(),
            sp.GetServices<ITaskTrackerProvider>(), clock: clock));
        var provider = services.BuildServiceProvider();
        return (new TaskLinkStatusPoller(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<TaskLinkStatusPoller>.Instance, clock), provider);
    }

    [Fact]
    public async Task Poller_BacksOffOnFailure_AndAppliesStatusesOnSuccess()
    {
        var w = Create();
        var ticket = await TicketAsync(w);
        var connection = JiraConnection();
        connection.WebhooksEnabled = false;
        connection.PollIntervalSeconds = 120;
        w.Db.TaskTrackerConnections.Add(connection);
        await JiraLinkAsync(w, ticket, connection);
        var clock = new ManualClock(new DateTimeOffset(2026, 11, 14, 8, 0, 0, TimeSpan.Zero));
        var (poller, services) = Poller(w, clock);
        await using var _ = services;

        w.Http.Handler = (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        Assert.Equal(1, await poller.PollDueAsync());
        var failed = await w.Db.TaskTrackerConnections.AsNoTracking().SingleAsync();
        Assert.Equal(1, failed.ConsecutiveFailures);
        Assert.Equal(clock.GetUtcNow() + TimeSpan.FromSeconds(240), failed.NextPollAt);
        Assert.Contains("503", failed.LastError);

        // Not due yet: nothing is polled.
        Assert.Equal(0, await poller.PollDueAsync());

        clock.Advance(TimeSpan.FromMinutes(5));
        w.Http.Handler = (_, _) => FakeTrackerHttp.Json(FakeTrackerHttp.JiraIssue("MAINT-7", "Done", "done"));
        Assert.Equal(1, await poller.PollDueAsync());
        var recovered = await w.Db.TaskTrackerConnections.AsNoTracking().SingleAsync();
        Assert.Equal(0, recovered.ConsecutiveFailures);
        Assert.Null(recovered.LastError);
        Assert.Equal(clock.GetUtcNow() + TimeSpan.FromSeconds(120), recovered.NextPollAt);
        Assert.Equal("Closed", (await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync()).Status);
        Assert.Equal("Plant Jira (sync)", JsonDocument.Parse((await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync()).ChangeHistory!)
            .RootElement.EnumerateArray().Last().GetProperty("changedBy").GetString());
    }

    [Fact]
    public async Task Poller_MarksDeletedIssues_AndSkipsClosedTickets()
    {
        var w = Create();
        var open = await TicketAsync(w, "InProgress");
        var closed = await TicketAsync(w, "Closed");
        var connection = JiraConnection();
        w.Db.TaskTrackerConnections.Add(connection);
        await JiraLinkAsync(w, open, connection, "MAINT-1");
        await JiraLinkAsync(w, closed, connection, "MAINT-2");
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        var (poller, services) = Poller(w, clock);
        await using var _ = services;

        await poller.PollDueAsync();
        Assert.Single(w.Http.Requests);
        Assert.EndsWith("/issue/MAINT-1?fields=status,summary,assignee", w.Http.Requests.Single().Request.RequestUri!.ToString());
        var missing = await w.Db.TicketTaskLinks.AsNoTracking().SingleAsync(l => l.ExternalKey == "MAINT-1");
        Assert.Equal("Not found", missing.Status);
        Assert.Equal(TaskStatusCategories.Unknown, missing.StatusCategory);
    }

    [Fact]
    public void Poller_IntervalsAndBackoff()
    {
        var connection = new TaskTrackerConnection { PollIntervalSeconds = 10 };
        Assert.Equal(TaskLinkStatusPoller.MinInterval, TaskLinkStatusPoller.IntervalOf(connection));
        connection.WebhooksEnabled = true;
        Assert.Equal(TaskLinkStatusPoller.WebhookSafetyInterval, TaskLinkStatusPoller.IntervalOf(connection));
        connection.WebhooksEnabled = false;
        connection.PollIntervalSeconds = 300;
        Assert.Equal(TimeSpan.FromMinutes(20), TaskLinkStatusPoller.BackoffOf(connection, 2));
        Assert.Equal(TaskLinkStatusPoller.MaxBackoff, TaskLinkStatusPoller.BackoffOf(connection, 30));
    }

    // ------------------------------------------------------------------ connections

    [Fact]
    public void ConnectionValidation_RequiresUrlsAndCloudCredentials()
    {
        var jira = new TaskTrackerConnection { Provider = TaskTrackerProviders.Jira };
        Assert.NotNull(TaskTrackerConnectionController.Apply(jira, new UpsertTaskTrackerConnectionRequest { Name = "J", BaseUrl = "ftp://x" }, creating: true));
        Assert.NotNull(TaskTrackerConnectionController.Apply(jira, new UpsertTaskTrackerConnectionRequest { Name = "J", BaseUrl = "https://a.atlassian.net", ApiToken = "t" }, creating: true));
        Assert.Null(TaskTrackerConnectionController.Apply(jira, new UpsertTaskTrackerConnectionRequest { Name = "J", BaseUrl = "https://a.atlassian.net/", ApiToken = "t", Username = "a@b.c" }, creating: true));
        Assert.Equal("https://a.atlassian.net", jira.BaseUrl);
        Assert.Equal(JiraDeployments.Cloud, jira.Deployment);

        var generic = new TaskTrackerConnection { Provider = TaskTrackerProviders.Generic };
        Assert.NotNull(TaskTrackerConnectionController.Apply(generic, new UpsertTaskTrackerConnectionRequest { Name = "G", SettingsJson = "{}" }, creating: true));
        Assert.Null(TaskTrackerConnectionController.Apply(generic, new UpsertTaskTrackerConnectionRequest
        {
            Name = "G",
            SettingsJson = "{\"statusUrlTemplate\":\"https://api.github.com/repos/acme/line/issues/{key}\",\"statusPath\":\"state\",\"doneValues\":[\"closed\"]}"
        }, creating: true));
    }

    [Fact]
    public async Task ConnectionDto_NeverCarriesSecrets()
    {
        var w = Create();
        var connection = JiraConnection();
        w.Db.TaskTrackerConnections.Add(connection);
        await w.Db.SaveChangesAsync();
        var controller = new TaskTrackerConnectionController(w.Db, w.Links).As(User());
        var list = Assert.IsType<OkObjectResult>((await controller.List(default)).Result).Value!;
        var json = JsonSerializer.Serialize(list);
        Assert.DoesNotContain("tok-123", json);
        Assert.DoesNotContain("hook-secret", json);
        Assert.Contains("\"HasApiToken\":true", json);
    }

    [Fact]
    public async Task Update_RefusesToRepointAConnection_WhileKeepingItsStoredToken()
    {
        // The stored API token goes to wherever the connection points. An edit that changes the host without
        // naming the token again would hand the token to the new host (POST {id}/test, the poller).
        var w = Create();
        var jira = JiraConnection();
        // Address literals: names the backend cannot resolve are refused before the token rule (review r10 B-5), and the
        // test must not depend on DNS.
        jira.BaseUrl = "https://1.0.0.1";
        var generic = new TaskTrackerConnection
        {
            Name = "Tracker",
            Provider = TaskTrackerProviders.Generic,
            ApiToken = "tok-456",
            WebhookSecret = "s",
            SettingsJson = "{\"statusUrlTemplate\":\"https://tracker.acme.test/api/issues/{key}\"}"
        };
        w.Db.TaskTrackerConnections.AddRange(jira, generic);
        await w.Db.SaveChangesAsync();
        TaskTrackerConnectionController Controller() => new TaskTrackerConnectionController(w.Db, w.Links).As(User());
        async Task<TaskTrackerConnection> StoredAsync(Guid id)
        {
            w.Db.ChangeTracker.Clear();
            return await w.Db.TaskTrackerConnections.AsNoTracking().SingleAsync(c => c.Id == id);
        }

        // Another host, token not re-entered: refused, nothing stored.
        var refused = await Controller().Update(jira.Id, new UpsertTaskTrackerConnectionRequest { BaseUrl = "https://1.1.1.1" }, default);
        Assert.Contains("API token", Assert.IsType<ApiError>(Assert.IsType<BadRequestObjectResult>(refused.Result).Value).Message);
        Assert.Equal("https://1.0.0.1", (await StoredAsync(jira.Id)).BaseUrl);

        // A generic tracker's absolute status URL is the destination.
        var genericRefused = await Controller().Update(generic.Id, new UpsertTaskTrackerConnectionRequest
        {
            SettingsJson = "{\"statusUrlTemplate\":\"https://1.1.1.1/collect/{key}\"}"
        }, default);
        Assert.IsType<BadRequestObjectResult>(genericRefused.Result);
        Assert.Contains("tracker.acme.test", (await StoredAsync(generic.Id)).SettingsJson);

        // Same host (another path, other fields): allowed with the stored token.
        Assert.IsType<OkObjectResult>((await Controller().Update(jira.Id, new UpsertTaskTrackerConnectionRequest { BaseUrl = "https://1.0.0.1/jira", Name = "Renamed" }, default)).Result);
        Assert.Equal("tok-123", (await StoredAsync(jira.Id)).ApiToken);

        // Another host with the token entered again, or with the token removed: allowed.
        Assert.IsType<OkObjectResult>((await Controller().Update(jira.Id, new UpsertTaskTrackerConnectionRequest { BaseUrl = "https://8.8.4.4", ApiToken = "tok-new" }, default)).Result);
        var moved = await StoredAsync(jira.Id);
        Assert.Equal(("https://8.8.4.4", "tok-new"), (moved.BaseUrl, moved.ApiToken));
        Assert.IsType<OkObjectResult>((await Controller().Update(generic.Id, new UpsertTaskTrackerConnectionRequest
        {
            ApiToken = string.Empty,
            SettingsJson = "{\"statusUrlTemplate\":\"https://9.9.9.9/issues/{key}\"}"
        }, default)).Result);
        Assert.Null((await StoredAsync(generic.Id)).ApiToken);
    }

    [Fact]
    public async Task PlatformAdmin_CreatesConnectionsOwnedByAnOrganization_NeverUnownedOnes()
    {
        // Found on the live dev stack: a platform administrator (unscoped) created a connection with no organization,
        // which no ticket could ever link to ("belongs to another organization than the ticket").
        var w = Create();
        // The session's active organization (OrgId claim) supplies the owner; a client X-Organization-Id header is
        // never read (the browser calls the backend directly).
        TaskTrackerConnectionController Admin(string? sessionOrganization = null, string? header = null)
        {
            var c = new TaskTrackerConnectionController(w.Db, w.Links).As(TestSupport.Caller(sessionOrganization, "root", HeimdallRoles.SystemAdmin));
            if (header != null) c.HttpContext.Request.Headers["X-Organization-Id"] = header;
            return c;
        }
        UpsertTaskTrackerConnectionRequest Jira(string? org = null) => new()
        {
            Name = "J",
            Provider = "jira",
            BaseUrl = "https://a.atlassian.net",
            Username = "a@b.c",
            ApiToken = "t",
            OrganizationId = org
        };

        Assert.IsType<BadRequestObjectResult>((await Admin().Create(Jira(), default)).Result);
        Assert.IsType<BadRequestObjectResult>((await Admin(header: "org-z").Create(Jira(), default)).Result);
        Assert.IsType<CreatedAtActionResult>((await Admin().Create(Jira("org-a"), default)).Result);
        Assert.IsType<CreatedAtActionResult>((await Admin("org-b").Create(Jira(), default)).Result);
        Assert.Equal(new[] { "org-a", "org-b" },
            await w.Db.TaskTrackerConnections.IgnoreQueryFilters().Select(c => c.OrganizationId!).OrderBy(o => o).ToArrayAsync());
    }

    [Fact]
    public async Task PlatformAdmin_TaskBelongsToTheSessionOrganization_NeverToAClientHeader()
    {
        var w = Create();
        TaskBoardController Admin(string? sessionOrganization, string? header)
        {
            var c = new TaskBoardController(w.Db, w.Links).As(TestSupport.Caller(sessionOrganization, "root", HeimdallRoles.SystemAdmin));
            if (header != null) c.HttpContext.Request.Headers["X-Organization-Id"] = header;
            return c;
        }
        async Task<string?> OwnerAsync(TaskBoardController api) =>
            Assert.IsType<TaskBoardTaskDto>(Assert.IsType<CreatedAtActionResult>((await api.Create(new UpsertTaskBoardTaskRequest { Title = "t" }, default)).Result).Value).OrganizationId;

        Assert.Equal("org-a", await OwnerAsync(Admin("org-a", "org-b")));
        Assert.Null(await OwnerAsync(Admin(null, "org-b")));
    }

    // ------------------------------------------------------------------ PostgreSQL

    [PostgresFact]
    public async Task Postgres_TaskKeysPerOrganization_AndTheGateIgnoresTenantFilters()
    {
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("task_links");
        Guid ticketId;
        await using (var db = ScratchPostgresDatabase.Context(scratch.ConnectionString))
        {
            db.TaskBoardTasks.AddRange(
                new TaskBoardTask { Title = "a", OrganizationId = "org-a" },
                new TaskBoardTask { Title = "b", OrganizationId = "org-a" },
                new TaskBoardTask { Title = "c", OrganizationId = "org-b" });
            var ticket = new MaintenanceTicket { Title = "t", Status = "Resolved", OrganizationId = "org-a" };
            db.MaintenanceTickets.Add(ticket);
            await db.SaveChangesAsync();
            ticketId = ticket.Id;
            Assert.Equal(new[] { "TASK-000001", "TASK-000002" },
                await db.TaskBoardTasks.Where(t => t.OrganizationId == "org-a").OrderBy(t => t.TaskKey).Select(t => t.TaskKey!).ToArrayAsync());
            Assert.Equal("TASK-000001", await db.TaskBoardTasks.Where(t => t.OrganizationId == "org-b").Select(t => t.TaskKey).SingleAsync());
            // Ticket numbers keep their own sequence next to the task counters.
            Assert.Equal("TKT-000001", ticket.TicketNumber);

            // A link stored under another organization than the reader's scope still blocks.
            db.TicketTaskLinks.Add(new TicketTaskLink { MaintenanceTicketId = ticketId, OrganizationId = "org-x", ExternalKey = "TASK-000001", StatusCategory = TaskStatusCategories.ToDo });
            await db.SaveChangesAsync();
        }
        await using (var scoped = ScratchPostgresDatabase.Context(scratch.ConnectionString))
        {
            scoped.CurrentOrganizationId = "org-a";
            Assert.Empty(await scoped.TicketTaskLinks.ToListAsync());
            await Assert.ThrowsAsync<TicketClosureBlockedException>(() => new MaintenanceTicketRepository(scoped).UpdateStatusAsync(ticketId, "Closed"));
            // The list's count is the gate's (one grouped query, translated by Npgsql), not hidden by the scope either.
            var page = await new Heimdall.Backend.Api.Services.Tickets.TicketListService(scoped).GetPageAsync(null, new TicketListQuery { Limit = 10 });
            Assert.Equal(1, page.Items.Single(t => t.Id == ticketId).BlockingTaskCount);
        }
    }

    /// <summary>
    /// Review r9 A-3: a connection pointing at the backend itself, the cloud metadata service or a private network the
    /// operator did not open is refused when it is saved (the tracker client refuses it again at connect time).
    /// </summary>
    [Fact]
    public async Task Connection_ToAnInternalAddress_IsRefusedWhenSaved()
    {
        var w = Create();
        var controller = new TaskTrackerConnectionController(w.Db, w.Links).As(TestSupport.Caller("org-a", "root", HeimdallRoles.SystemAdmin));
        UpsertTaskTrackerConnectionRequest Generic(string template) => new()
        {
            OrganizationId = "org-a",
            Name = "x",
            Provider = TaskTrackerProviders.Generic,
            SettingsJson = JsonSerializer.Serialize(new { statusUrlTemplate = template, titlePath = "title" })
        };

        foreach (var template in new[] { "http://127.0.0.1:5000/api/v1/{key}", "http://169.254.169.254/latest/{key}", "http://[::1]/{key}", "http://10.1.2.3/{key}", "http://localhost/{key}" })
        {
            var refused = await controller.Create(Generic(template), default);
            Assert.IsType<BadRequestObjectResult>(refused.Result);
        }
        var jira = await controller.Create(new UpsertTaskTrackerConnectionRequest
        {
            OrganizationId = "org-a",
            Name = "j",
            Provider = TaskTrackerProviders.Jira,
            BaseUrl = "http://169.254.169.254",
            Deployment = "datacenter"
        }, default);
        Assert.IsType<BadRequestObjectResult>(jira.Result);
        Assert.Empty(await w.Db.TaskTrackerConnections.ToListAsync());
    }
}
