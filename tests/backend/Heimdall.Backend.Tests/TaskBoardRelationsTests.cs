using Heimdall.Lua.Sandbox;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.TaskTracking;
using Heimdall.Backend.Api.Services.TaskTracking.Mentions;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;
using Heimdall.Shared.Lua.Core;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Task board relations: dependencies (blockers, cycle detection, the Done refusal), assignees as people, mentions
/// (grammar, resolution, reverse lookup), comments, the organisational overview, tenant isolation between
/// organizations, and the Lua <c>tasks</c> additions on the in-memory provider, the dry run and the database provider.
/// </summary>
public class TaskBoardRelationsTests
{
    private const string OrgA = "org-a";
    private const string OrgB = "org-b";

    // ------------------------------------------------------------------ shared rules

    private static TaskBoardTask Task(string key, string? org = OrgA, string status = TaskBoardStatuses.ToDo) =>
        new() { TaskKey = key, Title = key, OrganizationId = org, Status = status };

    [Fact]
    public async Task DependencyRules_RefuseSelfOtherOrganizationDuplicateAndTransitiveCycles()
    {
        var a = Task("A");
        var b = Task("B");
        var c = Task("C");
        // Existing: A waits for B, B waits for C.
        var edges = new Dictionary<Guid, List<Guid>> { [a.Id] = new() { b.Id }, [b.Id] = new() { c.Id } };
        Task<IReadOnlyCollection<Guid>> BlockersOf(IReadOnlyCollection<Guid> ids) =>
            System.Threading.Tasks.Task.FromResult<IReadOnlyCollection<Guid>>(ids.SelectMany(i => edges.GetValueOrDefault(i) ?? new List<Guid>()).ToList());

        Assert.Equal(TaskDependencyRefusal.Self, await TaskBoardDependencyRules.CheckAsync(a, a, Array.Empty<Guid>(), BlockersOf));
        Assert.Equal(TaskDependencyRefusal.OtherOrganization, await TaskBoardDependencyRules.CheckAsync(a, Task("X", OrgB), Array.Empty<Guid>(), BlockersOf));
        Assert.Equal(TaskDependencyRefusal.OtherOrganization, await TaskBoardDependencyRules.CheckAsync(a, Task("S", null), Array.Empty<Guid>(), BlockersOf));
        Assert.Equal(TaskDependencyRefusal.Duplicate, await TaskBoardDependencyRules.CheckAsync(a, b, new[] { b.Id }, BlockersOf));
        // C waiting for A closes A -> B -> C -> A.
        Assert.Equal(TaskDependencyRefusal.Cycle, await TaskBoardDependencyRules.CheckAsync(c, a, Array.Empty<Guid>(), BlockersOf));
        Assert.Equal(TaskDependencyRefusal.Cycle, await TaskBoardDependencyRules.CheckAsync(b, a, Array.Empty<Guid>(), BlockersOf));
        // A waiting for C as well is fine (no cycle, just a shortcut).
        Assert.Equal(TaskDependencyRefusal.None, await TaskBoardDependencyRules.CheckAsync(a, c, new[] { b.Id }, BlockersOf));
        Assert.True(TaskBoardDependencyRules.SameOrganization(null, ""));

        var open = new TaskBoardTaskRef(b.Id, "B", "B", TaskBoardStatuses.InProgress, null);
        var done = new TaskBoardTaskRef(c.Id, "C", "C", TaskBoardStatuses.Done, null);
        Assert.True(TaskBoardDependencyRules.IsBlocked(new[] { done, open }));
        Assert.False(TaskBoardDependencyRules.IsBlocked(new[] { done }));
        Assert.True(TaskBoardDependencyRules.MovesToDone(a, new TaskBoardChanges { Status = "done" }));
        Assert.False(TaskBoardDependencyRules.MovesToDone(Task("D", status: TaskBoardStatuses.Done), new TaskBoardChanges { Status = "Done" }));
        Assert.Contains("B (InProgress)", TaskBoardDependencyRules.DescribeBlocked("A", new[] { open }));
    }

    [Fact]
    public void MentionGrammar_ParsesTokens_BuildsTokens_AndNormalizesFilters()
    {
        var machine = Guid.NewGuid();
        var text = $"Check @[Press 1]({TaskMentionKinds.Machine}:{machine}) with @[Ada](user:u-ada), @[x](station:{machine.ToString().ToUpperInvariant()}) "
                   + "and @[nope](galaxy:42), not @[broken](user:) or [plain](user:u-1).";
        var tokens = TaskMentions.Parse(text);
        Assert.Equal(new[] { "machine", "user", "machine", null }, tokens.Select(t => t.Kind));
        Assert.Equal("galaxy", tokens[3].RawKind);
        Assert.Equal("Press 1", tokens[0].Label);
        Assert.Equal(machine.ToString("D"), TaskMentions.NormalizeId("machine", tokens[2].Id));
        Assert.Null(TaskMentions.NormalizeId("ticket", "TKT-1"));

        Assert.Equal($"@[Line 2 press](machine:{machine})", TaskMentions.Token("station", machine.ToString(), "Line 2 [press]".Replace("[", "").Replace("]", "")));
        Assert.Equal("@[a b](user:u-1)", TaskMentions.Token("user", "u-1", "a]b".Replace("]", " ")));
        Assert.Equal("@[u-1](user:u-1)", TaskMentions.Token("user", "u-1", "  "));
        Assert.Null(TaskMentions.Token("galaxy", "1", "x"));
        Assert.Null(TaskMentions.Token("user", "has space", "x"));

        Assert.Equal(("machine", machine.ToString("D")), TaskMentions.ParseFilter($"station:{machine}"));
        Assert.Null(TaskMentions.ParseFilter("machine:not-a-guid"));
        Assert.Null(TaskMentions.ParseFilter("nokind"));
        Assert.Equal(TaskMentions.MaxMentionsPerText, TaskMentions.Parse(string.Concat(Enumerable.Repeat("@[a](user:u) ", 80))).Count);
    }

    [Fact]
    public void OverviewBuilder_CountsAndGroups()
    {
        var now = DateTimeOffset.UtcNow;
        var late = new TaskBoardTask { Title = "late", Assignee = "Ada", DueAt = now.AddDays(-1), Priority = "Low" };
        var soon = new TaskBoardTask { Title = "soon", Assignee = "Ada", DueAt = now.AddDays(1), Status = TaskBoardStatuses.InProgress, Priority = "High" };
        var free = new TaskBoardTask { Title = "free" };
        var done = new TaskBoardTask { Title = "done", Assignee = "Bob", Status = TaskBoardStatuses.Done };
        var tasks = new[] { late, soon, free, done };
        var overview = TaskBoardOverviewBuilder.Build(tasks, new HashSet<Guid> { soon.Id }, "organization", TaskBoardOverviewGroupings.Assignee,
            t => t.Assignee == null ? Array.Empty<TaskBoardOverviewKey>() : new[] { new TaskBoardOverviewKey("name:" + t.Assignee, t.Assignee) },
            now, 3, 1);

        Assert.Equal((4, 3, 1, 1, 1, 1, 1), (overview.Totals.Total, overview.Totals.Open, overview.Totals.Overdue, overview.Totals.DueSoon,
            overview.Totals.Blocked, overview.Totals.Unassigned, overview.Totals.Done));
        Assert.Equal(new[] { "Ada", "Bob", TaskBoardOverviewBuilder.UnassignedLabel }, overview.Groups.Select(g => g.Label));
        var ada = overview.Groups[0];
        // The overdue task comes first even with a lower priority; the list is bounded.
        Assert.Equal("late", Assert.Single(ada.OpenTasks).Title);
        Assert.True(ada.OpenTasksTruncated);
        Assert.Null(overview.Groups[^1].Key);

        var byStatus = TaskBoardOverviewBuilder.Build(tasks, new HashSet<Guid>(), "organization", TaskBoardOverviewGroupings.Status, _ => Array.Empty<TaskBoardOverviewKey>(), now, 3, 10);
        Assert.Equal(new[] { 2, 1, 1 }, byStatus.Groups.Select(g => g.Counts.Total));
        Assert.Equal(TaskBoardOverviewScopes.Mine, TaskBoardOverviewScopes.Normalize("Me"));
        Assert.Equal(TaskBoardOverviewGroupings.PersonnelGroup, TaskBoardOverviewGroupings.Normalize("personnel_group"));
        Assert.Null(TaskBoardOverviewGroupings.Normalize("colour"));
    }

    // ------------------------------------------------------------------ REST world

    private sealed class World
    {
        public required AppDbContext Db { get; init; }
        public required TaskBoardService Board { get; init; }
        public required TicketTaskLinkService Links { get; init; }
        public required MaintenanceTicketRepository Repository { get; init; }
        public required string DatabaseName { get; init; }
        public required TestHubContext Hub { get; init; }

        /// <summary>A controller for <paramref name="userId"/> of <paramref name="organization"/> on a context scoped like the request's.</summary>
        public TaskBoardController Api(string? organization = OrgA, string userId = "u-ada", params string[] roles)
        {
            Db.CurrentOrganizationId = organization;
            var api = new TaskBoardController(Db, Board).As(TestSupport.Caller(organization, userId, roles.Length == 0 ? new[] { HeimdallRoles.Technician } : roles));
            // What TenantScopeMiddleware records for the request (the organization new tasks belong to).
            api.HttpContext.Items[Heimdall.Backend.Api.Security.TenantScopeMiddleware.ScopeItemKey] = organization ?? Heimdall.Backend.Api.Security.TenantScopeMiddleware.UnscopedCacheScope;
            return api;
        }
    }

    private static World Create()
    {
        var name = "task-relations-" + Guid.NewGuid().ToString("N");
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(name).Options);
        var repository = new MaintenanceTicketRepository(db);
        var cache = new CacheService(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())), new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance);
        var links = new TicketTaskLinkService(db, repository, new ITaskTrackerProvider[] { new HeimdallTaskBoardProvider(db) }, new TestHubContext(), cache);
        var hub = new TestHubContext();
        return new World { Db = db, Board = new TaskBoardService(db, links, hub: hub), Links = links, Repository = repository, DatabaseName = name, Hub = hub };
    }

    /// <summary>Users: Ada and Bob in org A (one personnel group with Cy), Cy in org A, Eve in org B.</summary>
    private static async Task SeedPeopleAsync(World w)
    {
        w.Db.AuthUsers.AddRange(
            new AuthUser { Id = "u-ada", Name = "Ada Lovelace", Email = "ada@example.com" },
            new AuthUser { Id = "u-bob", Name = "Bob Builder", Email = "bob@example.com" },
            new AuthUser { Id = "u-cy", Name = "Cy Twombly", Email = "cy@example.com" },
            new AuthUser { Id = "u-eve", Name = "Eve Other", Email = "eve@example.com" },
            new AuthUser { Id = "u-ban", Name = "Banned", Email = "ban@example.com", Banned = true });
        w.Db.AuthMembers.AddRange(
            new AuthMember { Id = "m1", UserId = "u-ada", OrganizationId = OrgA },
            new AuthMember { Id = "m2", UserId = "u-bob", OrganizationId = OrgA },
            new AuthMember { Id = "m3", UserId = "u-cy", OrganizationId = OrgA },
            new AuthMember { Id = "m4", UserId = "u-eve", OrganizationId = OrgB },
            new AuthMember { Id = "m5", UserId = "u-ban", OrganizationId = OrgA });
        var crew = new PersonnelGroup { Name = "Shift 1 crew", OrganizationId = OrgA };
        var other = new PersonnelGroup { Name = "Org B crew", OrganizationId = OrgB };
        w.Db.PersonnelGroups.AddRange(crew, other);
        w.Db.PersonnelGroupMembers.AddRange(
            new PersonnelGroupMember { PersonnelGroupId = crew.Id, UserId = "u-ada", UserName = "Ada Lovelace" },
            new PersonnelGroupMember { PersonnelGroupId = crew.Id, UserId = "u-bob", UserName = "Bob Builder" },
            new PersonnelGroupMember { PersonnelGroupId = other.Id, UserId = "u-eve", UserName = "Eve Other" });
        await w.Db.SaveChangesAsync();
    }

    private static async Task<TaskBoardTaskDto> PostAsync(TaskBoardController api, string title, string? assignee = null, string? description = null,
        string? assigneeUserId = null, string? status = null, DateTimeOffset? due = null)
    {
        var result = await api.Create(new UpsertTaskBoardTaskRequest
        {
            Title = title,
            Assignee = assignee,
            Description = description,
            AssigneeUserId = assigneeUserId,
            Status = status,
            DueAt = due
        }, default);
        return Assert.IsType<TaskBoardTaskDto>(Assert.IsType<CreatedAtActionResult>(result.Result).Value);
    }

    private static T Ok<T>(ActionResult<T> result) => Assert.IsType<T>(Assert.IsType<OkObjectResult>(result.Result).Value);

    private static async Task<IReadOnlyList<TaskBoardTaskDto>> ListAsync(TaskBoardController api, bool? blocked = null, string? mentions = null, string? assigneeUserId = null) =>
        Assert.IsAssignableFrom<IReadOnlyList<TaskBoardTaskDto>>(Assert.IsType<OkObjectResult>(
            (await api.List(null, null, null, null, null, null, null, "key", null, null, default, blocked, mentions, assigneeUserId)).Result).Value);

    private static int Status<T>(ActionResult<T> result) => Assert.IsAssignableFrom<ObjectResult>(result.Result).StatusCode ?? 200;

    private static ErrorCode Code<T>(ActionResult<T> result) => Assert.IsAssignableFrom<ApiError>(Assert.IsAssignableFrom<ObjectResult>(result.Result).Value).Code;

    // ------------------------------------------------------------------ dependencies (REST)

    [Fact]
    public async Task Blockers_AddListRefuseDoneAndCycles_ThenAllowDoneOnceTheBlockerIsDone()
    {
        var w = Create();
        var api = w.Api();
        var a = await PostAsync(api, "Replace bearing");
        var b = await PostAsync(api, "Order bearing");
        var c = await PostAsync(api, "Approve budget");

        var blocked = Ok(await api.AddBlocker(a.Id, new AddTaskBlockerRequest { Blocker = b.TaskKey }, default));
        Assert.True(blocked.IsBlocked);
        Assert.Equal(b.Id, Assert.Single(blocked.BlockedBy).Id);
        Assert.Equal(b.TaskKey, blocked.BlockedBy[0].Key);
        Assert.Equal(a.Id, Assert.Single(Ok(await api.Get(b.Id, default)).Blocks).Id);
        Ok(await api.AddBlocker(b.Id, new AddTaskBlockerRequest { BlockerId = c.Id }, default));

        // Refusals: self 400, duplicate 409, cycle (C waits for A: A -> B -> C -> A) 409, unknown 404.
        var self = await api.AddBlocker(a.Id, new AddTaskBlockerRequest { Blocker = a.Id.ToString() }, default);
        Assert.Equal((400, ErrorCode.InvalidInput), (Status(self), Code(self)));
        var duplicate = await api.AddBlocker(a.Id, new AddTaskBlockerRequest { Blocker = b.Id.ToString() }, default);
        Assert.Equal((409, ErrorCode.DuplicateEntity), (Status(duplicate), Code(duplicate)));
        var cycle = await api.AddBlocker(c.Id, new AddTaskBlockerRequest { Blocker = a.TaskKey }, default);
        Assert.Equal((409, ErrorCode.TaskDependencyCycle), (Status(cycle), Code(cycle)));
        var unknown = await api.AddBlocker(a.Id, new AddTaskBlockerRequest { Blocker = "TASK-999999" }, default);
        Assert.Equal(404, Status(unknown));
        Assert.Equal(400, Status(await api.AddBlocker(a.Id, new AddTaskBlockerRequest(), default)));

        // Done is refused with the open blockers named; other moves are allowed.
        var refused = await api.Move(a.Id, new MoveTaskBoardTaskRequest { Status = "Done" }, default);
        var error = Assert.IsType<TaskBlockedError>(Assert.IsType<ConflictObjectResult>(refused.Result).Value);
        Assert.Equal(ErrorCode.TaskBlocked, error.Code);
        Assert.Equal(b.TaskKey, Assert.Single(error.OpenBlockers).Key);
        Assert.Contains(b.TaskKey!, error.Message);
        Assert.Equal(TaskBoardStatuses.InProgress, Ok(await api.Move(a.Id, new MoveTaskBoardTaskRequest { Status = "InProgress" }, default)).Status);
        Assert.Equal(409, Status(await api.Update(a.Id, new UpsertTaskBoardTaskRequest { Status = "done" }, default)));

        // Filters.
        Assert.Equal(new[] { a.Id, b.Id }, (await ListAsync(api, blocked: true)).Select(t => t.Id));
        Assert.Equal(new[] { c.Id }, (await ListAsync(api, blocked: false)).Select(t => t.Id));

        // C done -> B unblocked and done -> A done.
        Ok(await api.Move(c.Id, new MoveTaskBoardTaskRequest { Status = "Done" }, default));
        Ok(await api.Move(b.Id, new MoveTaskBoardTaskRequest { Status = "Done" }, default));
        var finished = Ok(await api.Move(a.Id, new MoveTaskBoardTaskRequest { Status = "Done" }, default));
        Assert.False(finished.IsBlocked);
        Assert.Equal(TaskBoardStatuses.Done, Assert.Single(finished.BlockedBy).Status);

        // Unblock: 404 for a pair that does not exist; deleting a task removes its dependency rows.
        Assert.Equal(404, Status(await api.RemoveBlocker(c.Id, b.Id.ToString(), default)));
        Assert.Empty(Ok(await api.RemoveBlocker(a.Id, b.TaskKey!, default)).BlockedBy);
        Assert.IsType<NoContentResult>(await api.Delete(c.Id, default));
        Assert.Empty(await w.Db.TaskBoardTaskDependencies.IgnoreQueryFilters().ToListAsync());

        // Every saved change was announced to the organization's boards (and platform administrators), ids only.
        var changes = w.Hub.TestClients.TestClient.TaskBoardChanges;
        Assert.Equal(new[] { "created", "blockers", "updated", "deleted" }, changes.Select(c => c.Change).Distinct());
        Assert.Contains(changes, c => c.TaskId == a.Id && c.Change == "blockers" && c.RelatedTaskIds.SequenceEqual(new[] { b.Id }));
        // A blocker that changes status names the tasks waiting for it, so their Blocked badge refreshes (r9 C2).
        var blockerC = c.Id;
        Assert.Contains(changes, ch => ch.TaskId == blockerC && ch.Change == "updated" && ch.RelatedTaskIds.SequenceEqual(new[] { b.Id }));
        Assert.Contains(changes, ch => ch.TaskId == b.Id && ch.Change == "updated" && ch.RelatedTaskIds.SequenceEqual(new[] { a.Id }));
        Assert.Equal(TaskBoardChangeKinds.Deleted, changes[^1].Change);
        Assert.All(w.Hub.TestClients.Audiences, a => Assert.Equal("Groups:org:org-a,platform-admins", a));
    }

    [Fact]
    public async Task TenantIsolation_OrgACannotSeeLinkMentionOrOverviewOrgB()
    {
        var w = Create();
        await SeedPeopleAsync(w);
        var theirs = await PostAsync(w.Api(OrgB, "u-eve"), "Their task", assignee: "eve@example.com");
        var theirMachine = new Machine { Name = "Their press", OrganizationId = OrgB };
        var ourMachine = new Machine { Name = "Our press", OrganizationId = OrgA };
        w.Db.Machines.AddRange(theirMachine, ourMachine);
        await w.Db.SaveChangesAsync();

        var api = w.Api(OrgA, "u-ada");
        var ours = await PostAsync(api, "Our task", assignee: "eve@example.com",
            description: $"@[x](machine:{theirMachine.Id}) @[y](machine:{ourMachine.Id}) @[t](task:{theirs.Id}) @[e](user:u-eve) @[a](user:u-ada)");

        // Another organization's task is not found as a blocker, and its existence is not revealed.
        Assert.Equal(404, Status(await api.AddBlocker(ours.Id, new AddTaskBlockerRequest { Blocker = theirs.Id.ToString() }, default)));
        Assert.Equal(404, Status(await api.Get(theirs.Id, default)));
        // Only our machine and our member resolve; the rest stays plain text.
        Assert.Equal(new[] { ("machine", ourMachine.Id.ToString("D")), ("user", "u-ada") }, ours.Mentions.Select(m => (m.Kind, m.Id)));
        Assert.Equal(new[] { "machine", "task", "user" }, ours.UnresolvedMentions.Select(m => m.Kind));
        // An e-mail of another organization's user stays free text.
        Assert.Equal(("eve@example.com", (string?)null), (ours.Assignee, ours.AssigneeUserId));
        Assert.Empty(await ListAsync(api, mentions: $"machine:{theirMachine.Id}"));
        // The picker and the overview stay inside the tenant.
        var candidates = Assert.IsAssignableFrom<IReadOnlyList<TaskMentionCandidateDto>>(Assert.IsType<OkObjectResult>(
            (await api.MentionTargets("press", "machine,task", null, default)).Result).Value);
        Assert.Equal(new[] { "Our press" }, candidates.Select(c => c.Label));
        var overview = Ok(await api.Overview("organization", "status", null, null, default));
        Assert.Equal(1, overview.Totals.Total);

        // A dependency between organizations is refused even for a caller who sees both (platform scope).
        var platform = w.Api(null, "u-root", HeimdallRoles.SystemAdmin);
        var cross = await platform.AddBlocker(ours.Id, new AddTaskBlockerRequest { Blocker = theirs.Id.ToString() }, default);
        Assert.Equal((400, ErrorCode.CrossOrganizationReference), (Status(cross), Code(cross)));
    }

    // ------------------------------------------------------------------ assignee as a person

    [Fact]
    public async Task Assignee_ResolvesMembersByIdOrEmail_KeepsFreeText_AndRefusesForeignUserIds()
    {
        var w = Create();
        await SeedPeopleAsync(w);
        var api = w.Api(OrgA, "u-ada");

        var byEmail = await PostAsync(api, "a", assignee: "BOB@example.com");
        Assert.Equal(("Bob Builder", "u-bob"), (byEmail.Assignee, byEmail.AssigneeUserId));
        var byId = await PostAsync(api, "b", assignee: "u-cy");
        Assert.Equal(("Cy Twombly", "u-cy"), (byId.Assignee, byId.AssigneeUserId));
        var text = await PostAsync(api, "c", assignee: "Night shift");
        Assert.Equal(("Night shift", (string?)null), (text.Assignee, text.AssigneeUserId));
        var banned = await PostAsync(api, "d", assignee: "u-ban");
        Assert.Null(banned.AssigneeUserId);

        var explicitUser = Ok(await api.Update(text.Id, new UpsertTaskBoardTaskRequest { AssigneeUserId = "u-ada" }, default));
        Assert.Equal(("Ada Lovelace", "u-ada"), (explicitUser.Assignee, explicitUser.AssigneeUserId));
        Assert.Equal(400, Status(await api.Update(text.Id, new UpsertTaskBoardTaskRequest { AssigneeUserId = "u-eve" }, default)));
        // Free text replaces the user; empty unassigns.
        var retexted = Ok(await api.Update(text.Id, new UpsertTaskBoardTaskRequest { Assignee = "Contractor" }, default));
        Assert.Equal(("Contractor", (string?)null), (retexted.Assignee, retexted.AssigneeUserId));
        var cleared = Ok(await api.Update(byId.Id, new UpsertTaskBoardTaskRequest { AssigneeUserId = "" }, default));
        Assert.Equal(((string?)null, (string?)null), (cleared.Assignee, cleared.AssigneeUserId));

        Assert.Equal(new[] { byEmail.Id }, (await ListAsync(api, assigneeUserId: "u-bob")).Select(t => t.Id));
    }

    // ------------------------------------------------------------------ mentions and comments

    [Fact]
    public async Task Mentions_AreRewrittenOnSave_FoundByReverseLookup_AndOfferedByThePicker()
    {
        var w = Create();
        await SeedPeopleAsync(w);
        var press = new Machine { Name = "Press 1", DisplayName = "Line 1 press", OrganizationId = OrgA };
        var part = new HardwareComponent { Name = "Spindle bearing", OrganizationId = OrgA };
        var crew = await w.Db.PersonnelGroups.SingleAsync(g => g.Name == "Shift 1 crew");
        var line = new MachineGroup { Name = "Line 1", OrganizationId = OrgA };
        var fleet = new MachineGroup { Name = "Laser fleet" };
        var foreign = new MachineGroup { Name = "B line", OrganizationId = OrgB };
        w.Db.Machines.Add(press);
        w.Db.InventoryItems.Add(part);
        w.Db.MachineGroups.AddRange(line, fleet, foreign);
        var ticket = new MaintenanceTicket { Title = "Press leaks", Status = "Open", OrganizationId = OrgA };
        w.Db.MaintenanceTickets.Add(ticket);
        await w.Db.SaveChangesAsync();
        var api = w.Api(OrgA, "u-ada");
        var other = await PostAsync(api, "Other task");

        var description = $"Swap @[the bearing](part:{part.Id}) on @[P1](station:{press.Id}) for @[t](ticket:{ticket.Id}), "
                          + $"after @[o](task:{other.Id}); ask @[Bob](user:u-bob), @[crew](personnel-group:{crew.Id}), "
                          + $"@[l](machine-group:{line.Id}), @[f](machine-group:{fleet.Id}), @[b](machine-group:{foreign.Id}); "
                          + $"@[pc](client:{Guid.NewGuid()}) @[?](galaxy:1) @[twice](machine:{press.Id})";
        var task = await PostAsync(api, "Swap bearing", description: description);
        Assert.Equal(new[] { "part", "machine", "ticket", "task", "user", "personnel-group", "machine-group", "machine-group" },
            task.Mentions.Select(m => m.Kind));
        // Labels are the server's names, not the token's.
        Assert.Equal("Line 1 press", task.Mentions.Single(m => m.Kind == "machine").Label);
        Assert.Equal(ticket.TicketNumber, task.Mentions.Single(m => m.Kind == "ticket").Label);
        Assert.Equal($"/dashboard/tasks?task={other.Id}", task.Mentions.Single(m => m.Kind == "task").Url);
        Assert.Null(task.Mentions.Single(m => m.Kind == "machine").Url);
        Assert.Equal(new[] { "machine-group", "client", "galaxy" }, task.UnresolvedMentions.Select(m => m.Kind));

        Assert.Equal(new[] { task.Id }, (await ListAsync(api, mentions: $"machine:{press.Id}")).Select(t => t.Id));
        Assert.Equal(new[] { task.Id }, (await ListAsync(api, mentions: "user:u-bob")).Select(t => t.Id));
        Assert.Equal(400, Status(await api.List(null, null, null, null, null, null, null, null, null, null, default, mentions: "machine:nope")));

        // Editing the description rewrites the rows.
        var edited = Ok(await api.Update(task.Id, new UpsertTaskBoardTaskRequest { Description = $"Only @[p](machine:{press.Id})" }, default));
        Assert.Equal("machine", Assert.Single(edited.Mentions).Kind);
        Assert.Empty(await ListAsync(api, mentions: "user:u-bob"));
        Assert.Single(await w.Db.TaskBoardMentions.ToListAsync());

        // The picker: candidates with a ready token, across kinds; short queries answer nothing; unknown kinds 400.
        var candidates = Assert.IsAssignableFrom<IReadOnlyList<TaskMentionCandidateDto>>(Assert.IsType<OkObjectResult>(
            (await api.MentionTargets("line", "machine-group,personnel-group", null, default)).Result).Value);
        Assert.Equal(new[] { "Line 1" }, candidates.Select(c => c.Label));
        Assert.Equal($"@[Line 1](machine-group:{line.Id})", candidates[0].Token);
        var crewCandidates = Assert.IsAssignableFrom<IReadOnlyList<TaskMentionCandidateDto>>(Assert.IsType<OkObjectResult>(
            (await api.MentionTargets("shift", "team", 3, default)).Result).Value);
        Assert.Equal("personnel-group", Assert.Single(crewCandidates).Kind);
        Assert.Empty(Assert.IsAssignableFrom<IReadOnlyList<TaskMentionCandidateDto>>(Assert.IsType<OkObjectResult>(
            (await api.MentionTargets("l", null, null, default)).Result).Value));
        Assert.Equal(400, Status(await api.MentionTargets("line", "galaxy", null, default)));
    }

    [Fact]
    public async Task Comments_CarryMentions_AndOnlyTheAuthorOrAModeratorMayChangeThem()
    {
        var w = Create();
        await SeedPeopleAsync(w);
        var press = new Machine { Name = "Press 1", OrganizationId = OrgA };
        w.Db.Machines.Add(press);
        await w.Db.SaveChangesAsync();
        var ada = w.Api(OrgA, "u-ada");
        var task = await PostAsync(ada, "Check press");

        var created = Assert.IsType<TaskCommentDto>(Assert.IsType<ObjectResult>(
            (await ada.AddComment(task.Id, new UpsertTaskCommentRequest { Body = $"Seen on @[p](machine:{press.Id}), @[eve](user:u-eve)" }, default)).Result).Value);
        Assert.Equal(("u-ada", "u-ada", true), (created.AuthorUserId, created.AuthorName, created.CanEdit));
        Assert.Equal("machine", Assert.Single(created.Mentions).Kind);
        Assert.Equal("user", Assert.Single(created.UnresolvedMentions).Kind);
        Assert.Equal(1, Ok(await ada.Get(task.Id, default)).CommentCount);
        // A mention in a comment finds the task too.
        Assert.Equal(new[] { task.Id }, (await ListAsync(ada, mentions: $"machine:{press.Id}")).Select(t => t.Id));
        Assert.Equal(400, Status(await ada.AddComment(task.Id, new UpsertTaskCommentRequest { Body = "  " }, default)));

        var bob = w.Api(OrgA, "u-bob");
        var listed = Assert.IsAssignableFrom<IReadOnlyList<TaskCommentDto>>(Assert.IsType<OkObjectResult>((await bob.Comments(task.Id, default)).Result).Value);
        Assert.False(Assert.Single(listed).CanEdit);
        Assert.Equal(403, Status(await bob.EditComment(task.Id, created.Id, new UpsertTaskCommentRequest { Body = "mine now" }, default)));
        Assert.Equal(403, Assert.IsType<ObjectResult>(await bob.DeleteComment(task.Id, created.Id, default)).StatusCode);

        var edited = Ok(await ada.EditComment(task.Id, created.Id, new UpsertTaskCommentRequest { Body = "No mention any more" }, default));
        Assert.NotNull(edited.EditedAt);
        Assert.Empty(edited.Mentions);
        Assert.Empty(await ListAsync(ada, mentions: $"machine:{press.Id}"));

        var leader = w.Api(OrgA, "u-cy", HeimdallRoles.ShiftLeader);
        Assert.IsType<NoContentResult>(await leader.DeleteComment(task.Id, created.Id, default));
        Assert.Equal(0, Ok(await ada.Get(task.Id, default)).CommentCount);
        Assert.Equal(404, Status(await ada.EditComment(task.Id, created.Id, new UpsertTaskCommentRequest { Body = "x" }, default)));
        // Another organization does not see the task's comments.
        Assert.Equal(404, Status(await w.Api(OrgB, "u-eve").Comments(task.Id, default)));
    }

    /// <summary>
    /// Shared tasks (no organisation, created by a platform administrator) are read and commented on by every tenant,
    /// but changed only in the platform scope; a tenant's moderators moderate shared-task comments of their own
    /// organisation's people only (review r8 C3).
    /// </summary>
    [Fact]
    public async Task SharedTasks_AreReadOnlyForTenants_AndModeratedOnlyWithinTheAuthorsOrganisation()
    {
        var w = Create();
        await SeedPeopleAsync(w);
        // The world's context carries the scope of the controller made last: make one per call.
        TaskBoardController Platform() => w.Api(null, "u-admin", HeimdallRoles.SystemAdmin);
        TaskBoardController AdaLead() => w.Api(OrgA, "u-ada", HeimdallRoles.Technician, HeimdallRoles.ShiftLeader);
        TaskBoardController Eve() => w.Api(OrgB, "u-eve");
        var shared = await PostAsync(Platform(), "Plant-wide safety walk");
        var other = await PostAsync(Platform(), "Other shared task");
        Assert.Null(shared.OrganizationId);

        // Org A, even with every write role: reads it, but cannot edit, move, delete or re-link it.
        Assert.Equal(shared.Id, Ok(await AdaLead().Get(shared.Id, default)).Id);
        Assert.Equal(403, Status(await AdaLead().Update(shared.Id, new UpsertTaskBoardTaskRequest { Title = "renamed" }, default)));
        Assert.Equal(403, Status(await AdaLead().Move(shared.Id, new MoveTaskBoardTaskRequest { Status = TaskBoardStatuses.Done }, default)));
        Assert.Equal(403, Assert.IsType<ObjectResult>(await AdaLead().Delete(shared.Id, default)).StatusCode);
        Assert.Equal(403, Status(await AdaLead().AddBlocker(shared.Id, new AddTaskBlockerRequest { BlockerId = other.Id }, default)));
        Assert.Equal(403, Status(await AdaLead().RemoveBlocker(shared.Id, other.Id.ToString(), default)));
        var unchanged = Ok(await Platform().Get(shared.Id, default));
        Assert.Equal(("Plant-wide safety walk", TaskBoardStatuses.ToDo), (unchanged.Title, unchanged.Status));

        // Every tenant may comment; each author keeps their own comment.
        async Task<TaskCommentDto> CommentAsync(TaskBoardController api, string body) => Assert.IsType<TaskCommentDto>(Assert.IsType<ObjectResult>(
            (await api.AddComment(shared.Id, new UpsertTaskCommentRequest { Body = body }, default)).Result).Value);
        var eveComment = await CommentAsync(Eve(), "Org B checked line 4");
        var bobComment = await CommentAsync(w.Api(OrgA, "u-bob"), "Org A checked line 1");
        Assert.True(Ok(await Eve().EditComment(shared.Id, eveComment.Id, new UpsertTaskCommentRequest { Body = "Org B checked lines 4 and 5" }, default)).CanEdit);

        // Org A's shift leader moderates Bob (org A), not Eve (org B).
        var listed = Assert.IsAssignableFrom<IReadOnlyList<TaskCommentDto>>(Assert.IsType<OkObjectResult>((await AdaLead().Comments(shared.Id, default)).Result).Value);
        Assert.False(listed.Single(c => c.Id == eveComment.Id).CanEdit);
        Assert.True(listed.Single(c => c.Id == bobComment.Id).CanEdit);
        Assert.Equal(403, Status(await AdaLead().EditComment(shared.Id, eveComment.Id, new UpsertTaskCommentRequest { Body = "moderated" }, default)));
        Assert.Equal(403, Assert.IsType<ObjectResult>(await AdaLead().DeleteComment(shared.Id, eveComment.Id, default)).StatusCode);
        Assert.Equal("moderated", Ok(await AdaLead().EditComment(shared.Id, bobComment.Id, new UpsertTaskCommentRequest { Body = "moderated" }, default)).Body);

        // The platform scope changes the task and moderates every comment.
        Assert.Equal("Safety walk", Ok(await Platform().Update(shared.Id, new UpsertTaskBoardTaskRequest { Title = "Safety walk" }, default)).Title);
        Assert.IsType<NoContentResult>(await Platform().DeleteComment(shared.Id, eveComment.Id, default));
        Assert.IsType<NoContentResult>(await Platform().Delete(shared.Id, default));
    }

    // ------------------------------------------------------------------ overview

    [Fact]
    public async Task Overview_MineTeamOrganization_ByAssigneePersonnelGroupAndStatus()
    {
        var w = Create();
        await SeedPeopleAsync(w);
        var api = w.Api(OrgA, "u-ada");
        var now = DateTimeOffset.UtcNow;
        var mine = await PostAsync(api, "Mine late", assigneeUserId: "u-ada", due: now.AddDays(-1));
        // Legacy free-text row naming Ada by e-mail (written before people were resolved).
        w.Db.TaskBoardTasks.Add(new TaskBoardTask { Title = "Mine legacy", Assignee = "ADA@example.com", OrganizationId = OrgA, TaskKey = "TASK-LEGACY" });
        await w.Db.SaveChangesAsync();
        var bobs = await PostAsync(api, "Bob's", assignee: "u-bob", due: now.AddDays(1));
        await PostAsync(api, "Cy's", assignee: "u-cy");
        await PostAsync(api, "Nobody's");
        await PostAsync(w.Api(OrgB, "u-eve"), "Other org", assignee: "u-eve");
        api = w.Api(OrgA, "u-ada");
        Ok(await api.AddBlocker(bobs.Id, new AddTaskBlockerRequest { Blocker = mine.TaskKey }, default));

        var me = Ok(await api.Overview("mine", null, null, null, default));
        Assert.Equal(2, me.Totals.Total);
        Assert.Equal(("u-ada", "Ada Lovelace"), (me.Groups.Single().Key, me.Groups.Single().Label));
        Assert.Equal(1, me.Totals.Overdue);
        Assert.Equal("u-ada", Assert.Single(me.People).UserId);

        // Team: Ada shares the crew with Bob (Cy is in the organization but not in the crew).
        var team = Ok(await api.Overview("team", "assignee", null, null, default));
        Assert.Equal(new[] { "Ada Lovelace", "Bob Builder" }, team.Groups.Select(g => g.Label));
        Assert.Equal(new[] { "u-ada", "u-bob" }, team.People.Select(p => p.UserId));
        Assert.Equal((1, 1), (team.Totals.Blocked, team.Totals.DueSoon));

        var byGroup = Ok(await api.Overview("organization", "personnelGroup", null, null, default));
        Assert.Equal(new[] { "Shift 1 crew", TaskBoardOverviewBuilder.NoGroupLabel, TaskBoardOverviewBuilder.UnassignedLabel }, byGroup.Groups.Select(g => g.Label));
        Assert.Equal(3, byGroup.Groups[0].Counts.Total);
        Assert.Equal(5, byGroup.Totals.Total);
        Assert.Equal(1, byGroup.Totals.Unassigned);

        var byStatus = Ok(await api.Overview(null, "status", 2, 0, default));
        Assert.Equal(new[] { 5, 0, 0 }, byStatus.Groups.Select(g => g.Counts.Total));
        Assert.All(byStatus.Groups, g => Assert.Empty(g.OpenTasks));
        Assert.Equal(400, Status(await api.Overview("galaxy", null, null, null, default)));
        Assert.Equal(400, Status(await api.Overview(null, "colour", null, null, default)));

        // Org B sees only its own task.
        Assert.Equal(1, Ok(await w.Api(OrgB, "u-eve").Overview("organization", null, null, null, default)).Totals.Total);
    }

    // ------------------------------------------------------------------ Lua

    private static async Task<object?> RunAsync(ILuaPlantDataProvider provider, string code)
    {
        var result = await new LuaScriptEngine(provider, new LuaSandboxOptions { MaxExecutionTime = TimeSpan.FromSeconds(5) }).ExecuteAsync(code);
        Assert.True(result.Success, result.Error);
        return result.ReturnValue;
    }

    [Fact]
    public async Task Lua_InMemory_BlockUnblockCommentMentionOverview()
    {
        var provider = new InMemoryPlantDataProvider();
        var value = await RunAsync(provider, """
            local a = tasks.create({ title = 'Replace bearing' })
            local b = tasks.create({ title = 'Order bearing', assignee = 'ada' })
            local blocked = tasks.block(a.key, b.key)
            local dup = tasks.block(a.key, b.key)
            local cycle = tasks.block(b.key, a.id)
            local refused = tasks.move(a.key, 'Done')
            local blockers = tasks.blockers(a.key)
            local listed = tasks.list({ blocked = true })
            local token = tasks.mention('task', b.id)
            local named = tasks.mention('station', '00000000-0000-0000-0000-000000000001', 'Press 1')
            local unknown = tasks.mention('task', '00000000-0000-0000-0000-000000000009')
            local c = tasks.comment(a.key, 'Waiting for ' .. token)
            local comments = tasks.comments(a.key)
            local mentioning = tasks.list({ mentions = 'task:' .. b.id })
            tasks.move(b.key, 'Done')
            local done = tasks.move(a.key, 'Done')
            local unblocked = tasks.unblock(a.key, b.key)
            local missing = tasks.unblock(a.key, b.key)
            local overview = tasks.overview({ group_by = 'status' })
            return table.concat({
              tostring(blocked.is_blocked), blocked.blocked_by[1].key, tostring(dup), tostring(cycle), tostring(refused),
              tostring(#blockers), tostring(#listed), token, named, tostring(unknown), tostring(#c.mentions), comments[1].mentions[1].label,
              tostring(#mentioning), done.status, tostring(done.is_blocked), tostring(#unblocked.blocked_by), tostring(missing),
              tostring(overview.totals.total), overview.groups[3].label, tostring(tasks.overview({ scope = 'mine' })), tostring(tasks.list({ mentions = 'x' })[1])
            }, '|')
            """);
        var parts = Assert.IsType<string>(value).Split('|');
        var tasks = await provider.ListTasksAsync(new TaskBoardFilter { Text = "Order bearing" });
        var b = tasks.Single(t => t.Task.Title == "Order bearing").Task;
        Assert.Equal(new[]
        {
            "true", b.TaskKey!, "nil", "nil", "nil",
            "1", "1", $"@[{b.TaskKey}](task:{b.Id})", "@[Press 1](machine:00000000-0000-0000-0000-000000000001)", "nil", "1", b.TaskKey!,
            "1", "Done", "false", "0", "nil",
            "4", "Done", "nil", "nil"
        }, parts);
    }

    [Fact]
    public async Task Lua_DryRun_RecordsBlockAndCommentWrites_AndRefusesDoneOfABlockedTask()
    {
        var inner = new InMemoryPlantDataProvider();
        var a = (await inner.CreateTaskAsync(new TaskBoardDraft { Title = "A" }))!.Task;
        var b = (await inner.CreateTaskAsync(new TaskBoardDraft { Title = "B" }))!.Task;
        await inner.AddBlockerAsync(a.Id.ToString(), b.Id.ToString());
        var dry = new DryRunLuaPlantDataProvider(inner);

        var value = await RunAsync(dry, $$"""
            local refused = tasks.move('{{a.TaskKey}}', 'Done')
            local cycle = tasks.block('{{b.TaskKey}}', '{{a.TaskKey}}')
            local c = tasks.create({ title = 'C' })
            local blocked = tasks.block(c.id, '{{b.TaskKey}}')
            local unblocked = tasks.unblock('{{a.TaskKey}}', '{{b.TaskKey}}')
            local comment = tasks.comment('{{a.TaskKey}}', 'see ' .. tasks.mention('task', '{{b.Id}}'))
            return table.concat({ tostring(refused), tostring(cycle), tostring(blocked.is_blocked), tostring(#unblocked.blocked_by), tostring(#comment.mentions) }, '|')
            """);
        Assert.Equal("nil|nil|true|0|1", value);
        Assert.Equal(new[] { "tasks.move", "tasks.block", "tasks.create", "tasks.block", "tasks.unblock", "tasks.comment" }, dry.RecordedWrites.Select(r => r.Operation));
        Assert.Equal(new[] { false, false, true, true, true, true }, dry.RecordedWrites.Select(r => r.WouldSucceed));
        Assert.Equal("Cycle", dry.RecordedWrites[1].Arguments["refusal"]);
        // Nothing was applied.
        Assert.Single((await inner.GetTaskAsync(a.Id.ToString()))!.View.BlockedBy);
        Assert.Empty((await inner.ListCommentsAsync(a.Id.ToString()))!);

        var counting = new CountingLuaPlantDataProvider(inner);
        await RunAsync(counting, $"tasks.unblock('{a.TaskKey}', '{b.TaskKey}'); tasks.block('{a.TaskKey}', '{a.TaskKey}'); tasks.comment('{a.TaskKey}', 'hi'); tasks.comments('{a.TaskKey}')");
        Assert.Equal(2, counting.WritesApplied);
    }

    private static DbPlantDataProvider DbProvider(World w) => new(w.Db, null!, w.Repository, NullLogger<DbPlantDataProvider>.Instance,
        new LuaTaskBoardBridge(w.Db, w.Board, w.Links));

    [Fact]
    public async Task Lua_Db_BlockRefusesDoneAndForeignTasks_CommentsAndMentionsStayInTheTenant()
    {
        var w = Create();
        await SeedPeopleAsync(w);
        var theirs = await PostAsync(w.Api(OrgB, "u-eve"), "Their task");
        var press = new Machine { Name = "Press 1", OrganizationId = OrgA };
        var theirPress = new Machine { Name = "Their press", OrganizationId = OrgB };
        w.Db.Machines.AddRange(press, theirPress);
        await w.Db.SaveChangesAsync();
        w.Db.CurrentOrganizationId = OrgA;
        w.Db.EnforceWriteScope = true;
        w.Db.ChangeTracker.Clear();

        var value = await RunAsync(DbProvider(w), $$"""
            local a = tasks.create({ title = 'A', assignee = 'bob@example.com', description = 'on ' .. tasks.mention('machine', '{{press.Id}}') })
            local b = tasks.create({ title = 'B' })
            local blocked = tasks.block(a.key, b.key)
            local foreign = tasks.block(a.key, '{{theirs.Id}}')
            local refused = tasks.move(a.key, 'Done')
            local c = tasks.comment(a.key, 'also @[x](machine:{{theirPress.Id}})')
            local found = tasks.list({ mentions = 'machine:{{press.Id}}' })
            return table.concat({ a.assignee, a.assignee_user_id, a.mentions[1].label, tostring(blocked.is_blocked), tostring(foreign), tostring(refused),
              tostring(#c.mentions), tostring(#found), tostring(tasks.mention('machine', '{{theirPress.Id}}')),
              tostring(tasks.overview({ scope = 'team' })), tostring(tasks.overview().totals.total) }, '|')
            """);
        Assert.Equal("Bob Builder|u-bob|Press 1|true|nil|nil|0|1|nil|nil|2", value);
        Assert.DoesNotContain(w.Db.ChangeTracker.Entries(), e => e.State != EntityState.Unchanged);
        Assert.Equal(TaskBoardStatuses.ToDo, (await w.Db.TaskBoardTasks.AsNoTracking().SingleAsync(t => t.Title == "A")).Status);
    }

    // ------------------------------------------------------------------ PostgreSQL (migration and query translation)

    [PostgresFact]
    public async Task Postgres_MigratedSchema_TranslatesFiltersRelationsAndOverview_AndCascadesDeletes()
    {
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("task_relations", applyMigrations: true);
        await scratch.CreateAuthTablesAsync();
        await using var db = ScratchPostgresDatabase.Context(scratch.ConnectionString);
        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO auth."user" (id, name, email) VALUES ('u-ada', 'Ada', 'ada@example.com'), ('u-bob', 'Bob', 'bob@example.com');
            INSERT INTO auth.organization (id, name) VALUES ('org-a', 'A');
            INSERT INTO auth.member (id, organization_id, user_id, role) VALUES ('m1', 'org-a', 'u-ada', 'member'), ('m2', 'org-a', 'u-bob', 'member');
            """);
        var crew = new PersonnelGroup { Name = "Crew", OrganizationId = OrgA };
        db.PersonnelGroups.Add(crew);
        db.PersonnelGroupMembers.AddRange(new PersonnelGroupMember { PersonnelGroupId = crew.Id, UserId = "u-ada" }, new PersonnelGroupMember { PersonnelGroupId = crew.Id, UserId = "u-bob" });
        var press = new Machine { Name = "Press", OrganizationId = OrgA };
        db.Machines.Add(press);
        await db.SaveChangesAsync();
        db.CurrentOrganizationId = OrgA;

        var repository = new MaintenanceTicketRepository(db);
        var cache = new CacheService(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())), new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance);
        var links = new TicketTaskLinkService(db, repository, new ITaskTrackerProvider[] { new HeimdallTaskBoardProvider(db) }, new TestHubContext(), cache);
        var board = new TaskBoardService(db, links);
        var api = new TaskBoardController(db, board).As(TestSupport.Caller(OrgA, "u-ada", HeimdallRoles.Technician));
        api.HttpContext.Items[Heimdall.Backend.Api.Security.TenantScopeMiddleware.ScopeItemKey] = OrgA;

        var a = await PostAsync(api, "A", assignee: "ADA@example.com", description: $"@[p](machine:{press.Id}) @[b](user:u-bob)");
        var b = await PostAsync(api, "B", assignee: "u-bob");
        var c = await PostAsync(api, "C");
        Ok(await api.AddBlocker(a.Id, new AddTaskBlockerRequest { Blocker = b.TaskKey }, default));
        Ok(await api.AddBlocker(b.Id, new AddTaskBlockerRequest { Blocker = c.TaskKey }, default));
        Assert.Equal(409, Status(await api.AddBlocker(c.Id, new AddTaskBlockerRequest { Blocker = a.TaskKey }, default)));
        await api.AddComment(c.Id, new UpsertTaskCommentRequest { Body = $"@[p](machine:{press.Id})" }, default);

        Assert.Equal("u-ada", a.AssigneeUserId);
        Assert.Equal(new[] { a.Id, b.Id }, (await ListAsync(api, blocked: true)).Select(t => t.Id));
        Assert.Equal(new[] { a.Id, c.Id }, (await ListAsync(api, mentions: $"machine:{press.Id}")).Select(t => t.Id));
        Assert.Equal(new[] { b.Id }, (await ListAsync(api, assigneeUserId: "u-bob")).Select(t => t.Id));
        var listed = await ListAsync(api);
        Assert.Equal(1, listed.Single(t => t.Id == c.Id).CommentCount);
        Assert.Equal(2, listed.Single(t => t.Id == a.Id).Mentions.Count);

        var team = Ok(await api.Overview("team", "personnelGroup", null, null, default));
        // A waits for B and B for C: both of the crew's tasks are blocked.
        Assert.Equal(("Crew", 2, 2), (team.Groups[0].Label, team.Groups[0].Counts.Total, team.Groups[0].Counts.Blocked));
        Assert.Equal(1, Ok(await api.Overview("mine", "assignee", null, null, default)).Totals.Total);
        var candidates = Assert.IsAssignableFrom<IReadOnlyList<TaskMentionCandidateDto>>(Assert.IsType<OkObjectResult>(
            (await api.MentionTargets("bo", "user", null, default)).Result).Value);
        Assert.Equal("u-bob", Assert.Single(candidates).Id);

        // The database cascades a task's dependency, comment and mention rows (the service removes them as well).
        await db.Database.ExecuteSqlRawAsync("DELETE FROM backend.task_board_tasks WHERE id = {0}", c.Id);
        Assert.Equal(1, await db.TaskBoardTaskDependencies.CountAsync());
        Assert.Equal(0, await db.TaskBoardComments.CountAsync());
        Assert.Equal(2, await db.TaskBoardMentions.CountAsync());
    }
}
