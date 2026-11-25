using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.TaskTracking;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Lua.Sandbox;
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
/// Task board priority / severity (vocabulary, defaults, inheritance from tickets), sorted and filtered listings, and
/// the Lua <c>tasks</c> API on the in-memory provider, the dry-run / counting decorators and the database provider
/// (where moving a task to Done closes its Resolved ticket through the board's own path).
/// </summary>
public class TaskBoardPriorityAndLuaTests
{
    // ------------------------------------------------------------------ vocabulary and rules

    [Fact]
    public void PriorityAndSeverity_Normalize_Rank_AndDefault()
    {
        Assert.Equal("High", TaskBoardPriorities.Normalize(" high "));
        Assert.Equal("Critical", TaskBoardPriorities.Normalize("CRITICAL"));
        Assert.Null(TaskBoardPriorities.Normalize("urgent"));
        Assert.Equal("Medium", TaskBoardPriorities.NormalizeOrDefault("Urgent"));
        Assert.Equal(new[] { 1, 2, 3, 4, 0 }, new[] { "Low", "Medium", "High", "Critical", "?" }.Select(TaskBoardPriorities.Rank));

        Assert.Equal("Major", TaskBoardSeverities.Normalize("major"));
        Assert.Null(TaskBoardSeverities.Normalize("High"));
        Assert.Equal(new[] { 1, 2, 3, 4 }, TaskBoardSeverities.All.Select(TaskBoardSeverities.Rank));

        var task = new TaskBoardTask();
        Assert.Equal("Medium", task.Priority);
        Assert.Equal("Moderate", task.Severity);

        Assert.Equal(TaskBoardSort.Status, TaskBoardSort.Normalize("State"));
        Assert.Equal(TaskBoardSort.Due, TaskBoardSort.Normalize("due_at"));
        Assert.Null(TaskBoardSort.Normalize("colour"));
    }

    [Fact]
    public void NewTask_Defaults_InheritsTicketPriority_AndRejectsUnknownValues()
    {
        var now = DateTimeOffset.UtcNow;
        var plain = TaskBoardRules.NewTask(new TaskBoardDraft { Title = " Grease axis " }, now, "me", out var error)!;
        Assert.Null(error);
        Assert.Equal(("Grease axis", "Medium", "Moderate", "ToDo"), (plain.Title, plain.Priority, plain.Severity, plain.Status));

        var fromTicket = TaskBoardRules.NewTask(new TaskBoardDraft { Title = "x" }, now, null, out _, ticketPriority: "high", ticketIsLineStop: true)!;
        Assert.Equal(("High", "Critical"), (fromTicket.Priority, fromTicket.Severity));
        var overridden = TaskBoardRules.NewTask(new TaskBoardDraft { Title = "x", Priority = "low", Severity = "minor" }, now, null, out _, "Critical", true)!;
        Assert.Equal(("Low", "Minor"), (overridden.Priority, overridden.Severity));

        Assert.Null(TaskBoardRules.NewTask(new TaskBoardDraft { Title = "x", Priority = "urgent" }, now, null, out error));
        Assert.Contains("Unknown priority", error);
        Assert.Null(TaskBoardRules.NewTask(new TaskBoardDraft { Title = "x", Severity = "High" }, now, null, out error));
        Assert.Contains("Unknown severity", error);
        Assert.Null(TaskBoardRules.NewTask(new TaskBoardDraft { Title = "  " }, now, null, out error));

        var done = TaskBoardRules.NewTask(new TaskBoardDraft { Title = "x", Status = "done" }, now, null, out _)!;
        Assert.Equal(now, done.CompletedAt);
    }

    [Fact]
    public void Apply_ValidatesEverythingBeforeChangingAnything()
    {
        var task = new TaskBoardTask { Title = "Old", Priority = "Low" };
        var error = TaskBoardRules.Apply(task, new TaskBoardChanges { Title = "New", Priority = "High", Severity = "bad" }, DateTimeOffset.UtcNow);
        Assert.Contains("Unknown severity", error);
        Assert.Equal(("Old", "Low"), (task.Title, task.Priority));

        Assert.Null(TaskBoardRules.Apply(task, new TaskBoardChanges { Priority = "critical", Severity = "major", Assignee = "  ", Status = "Done" }, DateTimeOffset.UtcNow));
        Assert.Equal(("Critical", "Major", null, "Done"), (task.Priority, task.Severity, task.Assignee, task.Status));
        Assert.NotNull(task.CompletedAt);
    }

    // ------------------------------------------------------------------ REST: sorting, filters, defaults

    private sealed class World
    {
        public required AppDbContext Db { get; init; }
        public required MaintenanceTicketRepository Repository { get; init; }
        public required TicketTaskLinkService Links { get; init; }
        public required TaskBoardService Board { get; init; }
        public required TaskBoardController Api { get; init; }
        public required TicketTaskLinkController LinkApi { get; init; }
    }

    private static World Create(string? organization = null)
    {
        var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase("task-board-" + Guid.NewGuid().ToString("N")).Options)
        {
            CurrentOrganizationId = organization
        };
        var repository = new MaintenanceTicketRepository(db);
        var cache = new CacheService(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())), new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance);
        var links = new TicketTaskLinkService(db, repository, new ITaskTrackerProvider[] { new HeimdallTaskBoardProvider(db) }, new TestHubContext(), cache);
        var board = new TaskBoardService(db, links);
        var user = TestSupport.Caller(organization, "tech-1", "technician");
        return new World
        {
            Db = db,
            Repository = repository,
            Links = links,
            Board = board,
            Api = new TaskBoardController(db, board).As(user),
            LinkApi = new TicketTaskLinkController(links).As(user)
        };
    }

    private static async Task<TaskBoardTaskDto> PostAsync(World w, string title, string? priority = null, string? severity = null, string? status = null, DateTimeOffset? due = null)
    {
        var result = await w.Api.Create(new UpsertTaskBoardTaskRequest { Title = title, Priority = priority, Severity = severity, Status = status, DueAt = due }, default);
        return Assert.IsType<TaskBoardTaskDto>(Assert.IsType<CreatedAtActionResult>(result.Result).Value);
    }

    private static async Task<string[]> TitlesAsync(World w, string? sort = null, string? dir = null, string? priority = null, string? severity = null, bool? linked = null)
    {
        var result = await w.Api.List(null, null, null, priority, severity, linked, null, sort, dir, null, default);
        return Assert.IsAssignableFrom<IReadOnlyList<TaskBoardTaskDto>>(Assert.IsType<OkObjectResult>(result.Result).Value).Select(t => t.Title).ToArray();
    }

    [Fact]
    public async Task Create_DefaultsAndNormalizes_PriorityAndSeverity()
    {
        var w = Create();
        var plain = await PostAsync(w, "Plain");
        Assert.Equal(("Medium", "Moderate"), (plain.Priority, plain.Severity));
        var explicitValues = await PostAsync(w, "Explicit", "critical", "MAJOR");
        Assert.Equal(("Critical", "Major"), (explicitValues.Priority, explicitValues.Severity));

        var bad = await w.Api.Create(new UpsertTaskBoardTaskRequest { Title = "x", Priority = "urgent" }, default);
        Assert.Equal(400, Assert.IsType<ObjectResult>(bad.Result).StatusCode);

        var edited = Assert.IsType<TaskBoardTaskDto>(Assert.IsType<OkObjectResult>(
            (await w.Api.Update(plain.Id, new UpsertTaskBoardTaskRequest { Priority = "low", Severity = "minor" }, default)).Result).Value);
        Assert.Equal(("Low", "Minor", "Plain"), (edited.Priority, edited.Severity, edited.Title));
        var refused = await w.Api.Update(plain.Id, new UpsertTaskBoardTaskRequest { Severity = "High" }, default);
        Assert.Equal(400, Assert.IsType<ObjectResult>(refused.Result).StatusCode);
    }

    [Fact]
    public async Task List_SortsByPrioritySeverityStatusAndDue_WithStableTieBreaks()
    {
        var w = Create();
        var now = DateTimeOffset.UtcNow;
        await PostAsync(w, "A low minor todo", "Low", "Minor", "ToDo", now.AddDays(3));
        await PostAsync(w, "B critical moderate done", "Critical", "Moderate", "Done");
        await PostAsync(w, "C high critical progress", "High", "Critical", "InProgress", now.AddDays(1));
        await PostAsync(w, "D high major todo", "High", "Major", "ToDo", now.AddDays(2));

        Assert.Equal(new[] { "B critical moderate done", "C high critical progress", "D high major todo", "A low minor todo" }, await TitlesAsync(w, "priority"));
        // Ascending flips only the primary key; ties stay most severe first.
        Assert.Equal(new[] { "A low minor todo", "C high critical progress", "D high major todo", "B critical moderate done" }, await TitlesAsync(w, "priority", "asc"));
        Assert.Equal(new[] { "C high critical progress", "D high major todo", "B critical moderate done", "A low minor todo" }, await TitlesAsync(w, "severity"));
        // State: To do, In progress, Done; within a state the higher priority first.
        Assert.Equal(new[] { "D high major todo", "A low minor todo", "C high critical progress", "B critical moderate done" }, await TitlesAsync(w, "state"));
        // Due: soonest first, undated last in both directions.
        Assert.Equal(new[] { "C high critical progress", "D high major todo", "A low minor todo", "B critical moderate done" }, await TitlesAsync(w, "due"));
        Assert.Equal(new[] { "A low minor todo", "D high major todo", "C high critical progress", "B critical moderate done" }, await TitlesAsync(w, "due", "desc"));
        // Manual: column order, then drag order (creation order here).
        Assert.Equal(new[] { "A low minor todo", "D high major todo", "C high critical progress", "B critical moderate done" }, await TitlesAsync(w));

        Assert.Equal(new[] { "C high critical progress", "D high major todo" }, await TitlesAsync(w, "key", priority: "high"));
        Assert.Equal(new[] { "A low minor todo" }, await TitlesAsync(w, severity: "minor"));
        Assert.Equal(400, Assert.IsType<BadRequestObjectResult>((await w.Api.List(null, null, null, null, null, null, null, "colour", null, null, default)).Result).StatusCode);
        Assert.Equal(400, Assert.IsType<BadRequestObjectResult>((await w.Api.List(null, null, null, "urgent", null, null, null, null, null, null, default)).Result).StatusCode);
    }

    [Fact]
    public async Task List_FiltersLinkedTasks_AndTicketTasksInheritPriority()
    {
        var w = Create();
        var ticket = new MaintenanceTicket { Title = "Line 2 down", Status = "InProgress", Priority = "Critical", IsLineStop = true };
        w.Db.MaintenanceTickets.Add(ticket);
        await w.Db.SaveChangesAsync();
        await PostAsync(w, "Free task");
        var created = Assert.IsType<TicketTaskLinkDto>(Assert.IsType<ObjectResult>(
            (await w.LinkApi.Create(ticket.Id, new CreateLinkedTaskRequest { Title = "Replace drive" }, default)).Result).Value);
        var task = await w.Db.TaskBoardTasks.AsNoTracking().SingleAsync(t => t.Id.ToString() == created.ExternalId);
        Assert.Equal(("Critical", "Critical"), (task.Priority, task.Severity));

        Assert.Equal(new[] { "Replace drive" }, await TitlesAsync(w, linked: true));
        Assert.Equal(new[] { "Free task" }, await TitlesAsync(w, linked: false));

        var overridden = Assert.IsType<TicketTaskLinkDto>(Assert.IsType<ObjectResult>(
            (await w.LinkApi.Create(ticket.Id, new CreateLinkedTaskRequest { Title = "Paperwork", Priority = "Low", Severity = "Minor" }, default)).Result).Value);
        var paperwork = await w.Db.TaskBoardTasks.AsNoTracking().SingleAsync(t => t.Id.ToString() == overridden.ExternalId);
        Assert.Equal(("Low", "Minor"), (paperwork.Priority, paperwork.Severity));
    }

    // ------------------------------------------------------------------ Lua on the in-memory provider

    private static async Task<object?> RunAsync(ILuaPlantDataProvider provider, string code)
    {
        var result = await new LuaScriptEngine(provider, new LuaSandboxOptions { MaxExecutionTime = TimeSpan.FromSeconds(5) }).ExecuteAsync(code);
        Assert.True(result.Success, result.Error);
        return result.ReturnValue;
    }

    [Fact]
    public async Task Lua_InMemory_CreateListSortGetUpdateAssign()
    {
        var provider = new InMemoryPlantDataProvider();
        var value = await RunAsync(provider, """
            local t = tasks.create({ title = 'Check belt tension', priority = 'critical', severity = 'major', assignee = 'ada', due_at = '2026-12-01' })
            local by_key = tasks.get(t.key)
            local updated = tasks.update(t.id, { title = 'Check belt tension (line 1)', severity = 'minor', due_at = false })
            local assigned = tasks.assign(t.key, 'grace')
            local unassigned = tasks.assign(t.key, nil)
            local sorted = tasks.list({ sort = 'priority' })
            local asc = tasks.list({ sort = 'priority', desc = false, limit = 1 })
            local critical = tasks.list({ priority = 'Critical' })
            local none = tasks.list({ priority = 'urgent' })
            return table.concat({
              t.priority, t.severity, tostring(t.priority_rank), by_key.id == t.id and 'same' or 'other',
              updated.title, updated.severity, tostring(updated.due_at), assigned.assignee, tostring(unassigned.assignee),
              sorted[1].key, asc[1].priority, tostring(#asc), tostring(#critical), tostring(#none),
              tostring(tasks.get('TASK-999999')), tostring(tasks.update('nope', { title = 'x' })),
              tostring(tasks.create({ title = 'x', priority = 'urgent' })), tostring(tasks.create({})),
              tostring(tasks.move(t.id, 'sideways'))
            }, '|')
            """);
        var parts = Assert.IsType<string>(value).Split('|');
        Assert.Equal(new[]
        {
            "Critical", "Major", "4", "same",
            "Check belt tension (line 1)", "Minor", "nil", "grace", "nil",
            "TASK-000003", "Low", "1", "1", "0",
            "nil", "nil", "nil", "nil", "nil"
        }, parts);
    }

    [Fact]
    public async Task Lua_InMemory_TicketLinks_AndDoneClosesTheResolvedTicket()
    {
        var provider = new InMemoryPlantDataProvider();
        var ticket = await provider.CreateTicketAsync(new MaintenanceTicket { Title = "Leak", Status = "Resolved", Priority = "High", TicketNumber = "TKT-000077" });
        provider.AddExternalLink(new TicketTaskLink
        {
            MaintenanceTicketId = ticket.Id,
            Provider = TaskTrackerProviders.Jira,
            ExternalKey = "MAINT-9",
            Status = "Done",
            StatusCategory = TaskStatusCategories.Done,
            BlocksClosure = true,
            CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5)
        });

        var value = await RunAsync(provider, $$"""
            local t = tasks.create({ title = 'Replace seal', ticket_id = 'TKT-000077' })
            local loose = tasks.create({ title = 'Order spare seal' })
            local linked = tasks.link('{{ticket.Id}}', loose.key, { blocks_closure = false })
            local dup = tasks.link('{{ticket.Id}}', loose.key)
            local before = tasks.links('{{ticket.Id}}')
            local for_ticket = tasks.list({ ticket_id = 'TKT-000077', sort = 'key' })
            local moved = tasks.move(t.key, 'done')
            return table.concat({
              t.priority, t.tickets[1].number, tostring(t.tickets[1].blocks_closure),
              tostring(linked.blocks_closure), tostring(dup), tostring(#before), before[1].provider, before[1].key, tostring(before[1].is_done),
              tostring(#for_ticket), moved.status, moved.tickets[1].status,
              tostring(tasks.links('nope')), tostring(tasks.link('nope', t.key))
            }, '|')
            """);
        Assert.Equal(new[] { "High", "TKT-000077", "true", "false", "nil", "3", "jira", "MAINT-9", "true", "2", "Done", "Closed", "nil", "nil" },
            Assert.IsType<string>(value).Split('|'));
        Assert.Equal("Closed", (await provider.GetTicketAsync(ticket.Id))!.Status);
    }

    [Fact]
    public async Task Lua_DryRun_RecordsTaskWritesWithoutApplying_AndCountingCountsThem()
    {
        var inner = new InMemoryPlantDataProvider();
        var dry = new DryRunLuaPlantDataProvider(inner);
        var value = await RunAsync(dry, """
            local t = tasks.create({ title = 'Dry task', severity = 'major' })
            local again = tasks.get(t.id)
            local moved = tasks.move('TASK-000001', 'Done')
            local missing = tasks.move('TASK-424242', 'Done')
            return table.concat({ again.title, moved.status, tostring(missing) }, '|')
            """);
        Assert.Equal("Dry task|Done|nil", value);
        Assert.Equal(new[] { "tasks.create", "tasks.move", "tasks.move" }, dry.RecordedWrites.Select(w => w.Operation));
        Assert.Equal(new[] { true, true, false }, dry.RecordedWrites.Select(w => w.WouldSucceed));
        Assert.Equal(2, (await inner.ListTasksAsync(new TaskBoardFilter())).Count);
        Assert.Equal(TaskBoardStatuses.InProgress, (await inner.GetTaskAsync("TASK-000001"))!.Task.Status);

        var counting = new CountingLuaPlantDataProvider(inner);
        await RunAsync(counting, "tasks.create({ title = 'Real' }); tasks.assign('TASK-000002', 'ada'); tasks.move('nope', 'Done'); tasks.list({})");
        Assert.Equal(2, counting.WritesApplied);
    }

    [Fact]
    public async Task ExampleScript_RaisesThePriorityOfOverdueHighImpactTasks()
    {
        var provider = new InMemoryPlantDataProvider();
        var overdue = await provider.CreateTaskAsync(new TaskBoardDraft { Title = "Late", Priority = "Medium", Severity = "Major", DueAt = DateTimeOffset.UtcNow.AddDays(-1) });
        var minor = await provider.CreateTaskAsync(new TaskBoardDraft { Title = "Late but minor", Priority = "Low", Severity = "Minor", DueAt = DateTimeOffset.UtcNow.AddDays(-1) });
        var script = LuaSampleScripts.All().Single(s => s.Name == "Overdue Task Escalation");

        var result = await new LuaScriptEngine(provider).ExecuteScriptRecordAsync(script);

        Assert.True(result.Success, result.Error);
        Assert.Equal("Raised the priority of 1 overdue task(s)", result.ReturnValue);
        Assert.Equal("High", (await provider.GetTaskAsync(overdue!.Task.Id.ToString()))!.Task.Priority);
        Assert.Equal("Low", (await provider.GetTaskAsync(minor!.Task.Id.ToString()))!.Task.Priority);
    }

    // ------------------------------------------------------------------ Lua on the database provider

    private static DbPlantDataProvider DbProvider(World w) => new(w.Db, null!, w.Repository, NullLogger<DbPlantDataProvider>.Instance,
        new LuaTaskBoardBridge(w.Db, w.Board, w.Links));

    /// <summary>Refuses the save that would insert a ticket link (what a concurrent change or the write scope does).</summary>
    private static void RefuseLinkInserts(AppDbContext db) =>
        db.SavingChanges += (_, _) =>
        {
            if (db.ChangeTracker.Entries<TicketTaskLink>().Any(e => e.State == EntityState.Added))
            {
                throw new DbUpdateException("link refused");
            }
        };

    [Fact]
    public async Task Lua_Db_CreateForATicket_LeavesNoTaskBehind_WhenTheLinkIsRefused()
    {
        var w = Create();
        var ticket = new MaintenanceTicket { Title = "Gripper timeout", Status = "Open", Priority = "Low" };
        w.Db.MaintenanceTickets.Add(ticket);
        await w.Db.SaveChangesAsync();
        RefuseLinkInserts(w.Db);
        var bridge = new LuaTaskBoardBridge(w.Db, w.Board, w.Links);

        Assert.Null(await bridge.CreateTaskAsync(new TaskBoardDraft { Title = "Order gripper", TicketId = ticket.Id.ToString() }));

        Assert.Empty(await w.Db.TaskBoardTasks.AsNoTracking().ToListAsync());
        Assert.Empty(await w.Db.TicketTaskLinks.AsNoTracking().ToListAsync());
        Assert.DoesNotContain(w.Db.ChangeTracker.Entries(), e => e.Entity is TaskBoardTask or TicketTaskLink);
        // A task without a ticket is not affected.
        Assert.NotNull(await bridge.CreateTaskAsync(new TaskBoardDraft { Title = "Standalone" }));
        Assert.Single(await w.Db.TaskBoardTasks.AsNoTracking().ToListAsync());
    }

    [PostgresFact]
    public async Task Postgres_Lua_CreateForATicket_RollsTheTaskBack_WhenTheLinkIsRefused()
    {
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("lua_task_atomic");
        await using var db = ScratchPostgresDatabase.Context(scratch.ConnectionString);
        var repository = new MaintenanceTicketRepository(db);
        var cache = new CacheService(new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions())), new MemoryCache(new MemoryCacheOptions()), NullLogger<CacheService>.Instance);
        var links = new TicketTaskLinkService(db, repository, new ITaskTrackerProvider[] { new HeimdallTaskBoardProvider(db) }, new TestHubContext(), cache);
        var bridge = new LuaTaskBoardBridge(db, new TaskBoardService(db, links), links);
        var ticket = new MaintenanceTicket { Title = "Gripper timeout", Status = "Open", Priority = "Low" };
        db.MaintenanceTickets.Add(ticket);
        await db.SaveChangesAsync();

        // Accepted: both rows.
        var created = await bridge.CreateTaskAsync(new TaskBoardDraft { Title = "Order gripper", TicketId = ticket.Id.ToString() });
        Assert.NotNull(created);
        Assert.Equal(1, await db.TaskBoardTasks.AsNoTracking().CountAsync());
        Assert.Equal(1, await db.TicketTaskLinks.AsNoTracking().CountAsync());

        // Refused: the transaction takes the task with it.
        RefuseLinkInserts(db);
        Assert.Null(await bridge.CreateTaskAsync(new TaskBoardDraft { Title = "Second", TicketId = ticket.Id.ToString() }));
        Assert.Equal(1, await db.TaskBoardTasks.AsNoTracking().CountAsync());
        Assert.Equal(1, await db.TicketTaskLinks.AsNoTracking().CountAsync());
        Assert.Null(db.Database.CurrentTransaction);
    }

    [Fact]
    public async Task Lua_Db_MoveToDone_ClosesTheResolvedTicket_ThroughTheBoardPath()
    {
        var w = Create();
        var ticket = new MaintenanceTicket { Title = "Gripper timeout", Status = "Resolved", Priority = "Low" };
        w.Db.MaintenanceTickets.Add(ticket);
        await w.Db.SaveChangesAsync();
        var number = ticket.TicketNumber!;

        var value = await RunAsync(DbProvider(w), $$"""
            local t = tasks.create({ title = 'Order gripper', ticket_id = '{{number}}', severity = 'major' })
            local links = tasks.links('{{ticket.Id}}')
            local moved = tasks.move(t.key, 'Done')
            return table.concat({ t.priority, t.severity, t.tickets[1].number, tostring(#links), links[1].status_category, moved.tickets[1].status,
              tostring(tasks.get('TASK-999999')), tostring(tasks.move('TASK-999999', 'Done')), tostring(tasks.create({ title = 'x', ticket_id = 'TKT-999999' })) }, '|')
            """);
        Assert.Equal($"Low|Major|{number}|1|ToDo|Closed|nil|nil|nil", value);

        var stored = await w.Db.MaintenanceTickets.AsNoTracking().SingleAsync();
        Assert.Equal("Closed", stored.Status);
        Assert.Contains("Auto-closed: linked tasks done", stored.ChangeHistory);
        Assert.Equal(TaskStatusCategories.Done, (await w.Db.TicketTaskLinks.AsNoTracking().SingleAsync()).StatusCategory);
    }

    [Fact]
    public async Task Lua_Db_IsTenantScoped_AndRefusedWritesLeaveNothingPending()
    {
        var w = Create();
        w.Db.TaskBoardTasks.AddRange(
            new TaskBoardTask { Title = "Ours", OrganizationId = "org-a", Priority = "High" },
            new TaskBoardTask { Title = "Theirs", OrganizationId = "org-b", Priority = "Critical" });
        await w.Db.SaveChangesAsync();
        var theirs = await w.Db.TaskBoardTasks.AsNoTracking().SingleAsync(t => t.Title == "Theirs");
        w.Db.CurrentOrganizationId = "org-a";
        w.Db.EnforceWriteScope = true;
        w.Db.ChangeTracker.Clear();

        var value = await RunAsync(DbProvider(w), $$"""
            local all = tasks.list({ sort = 'priority' })
            local mine = tasks.create({ title = 'Script task' })
            return table.concat({ tostring(#all), all[1].title, tostring(tasks.get('{{theirs.Id}}')),
              tostring(tasks.update('{{theirs.Id}}', { title = 'hijack' })), mine.title }, '|')
            """);
        Assert.Equal("1|Ours|nil|nil|Script task", value);
        var created = await w.Db.TaskBoardTasks.AsNoTracking().SingleAsync(t => t.Title == "Script task");
        Assert.Equal("org-a", created.OrganizationId);
        Assert.Equal("Theirs", (await w.Db.TaskBoardTasks.IgnoreQueryFilters().AsNoTracking().SingleAsync(t => t.Id == theirs.Id)).Title);

        // A shared (organization-less) task is visible to the tenant script but outside its write scope: refused, nothing left pending.
        w.Db.CurrentOrganizationId = null;
        w.Db.EnforceWriteScope = false;
        w.Db.TaskBoardTasks.Add(new TaskBoardTask { Title = "Shared" });
        await w.Db.SaveChangesAsync();
        w.Db.ChangeTracker.Clear();
        w.Db.CurrentOrganizationId = "org-a";
        w.Db.EnforceWriteScope = true;
        var refused = await RunAsync(DbProvider(w), "local s = tasks.list({ text = 'shared' })[1]; return tostring(tasks.move(s.id, 'Done'))");
        Assert.Equal("nil", refused);
        Assert.DoesNotContain(w.Db.ChangeTracker.Entries(), e => e.State != EntityState.Unchanged);
    }

    // ------------------------------------------------------------------ PostgreSQL (query translation)

    [PostgresFact]
    public async Task Postgres_SortedAndFilteredListing_Translates()
    {
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("task_board_sort");
        await using var db = ScratchPostgresDatabase.Context(scratch.ConnectionString);
        var now = DateTimeOffset.UtcNow;
        var a = new TaskBoardTask { Title = "A", Priority = "Low", Severity = "Minor", DueAt = now.AddDays(3), CreatedAt = now.AddMinutes(1), Assignee = "Ada" };
        var b = new TaskBoardTask { Title = "B", Priority = "Critical", Severity = "Moderate", Status = "Done", CreatedAt = now.AddMinutes(2) };
        var c = new TaskBoardTask { Title = "C", Priority = "High", Severity = "Critical", Status = "InProgress", DueAt = now.AddDays(1), CreatedAt = now.AddMinutes(3) };
        db.TaskBoardTasks.AddRange(a, b, c);
        var ticket = new MaintenanceTicket { Title = "t", Status = "Open" };
        db.MaintenanceTickets.Add(ticket);
        await db.SaveChangesAsync();
        db.TicketTaskLinks.Add(new TicketTaskLink { MaintenanceTicketId = ticket.Id, ExternalKey = c.TaskKey!, ExternalId = c.Id.ToString(), StatusCategory = TaskStatusCategories.InProgress });
        await db.SaveChangesAsync();

        async Task<string[]> Titles(TaskBoardFilter f) =>
            (await TaskBoardQueries.Apply(db.TaskBoardTasks.AsNoTracking(), f, db.TicketTaskLinks.AsNoTracking()).ToListAsync()).Select(t => t.Title).ToArray();

        Assert.Equal(new[] { "B", "C", "A" }, await Titles(new TaskBoardFilter { Sort = "priority" }));
        Assert.Equal(new[] { "C", "B", "A" }, await Titles(new TaskBoardFilter { Sort = "severity" }));
        Assert.Equal(new[] { "A", "C", "B" }, await Titles(new TaskBoardFilter { Sort = "status" }));
        Assert.Equal(new[] { "A", "C", "B" }, await Titles(new TaskBoardFilter { Sort = "due", Descending = true }));
        Assert.Equal(new[] { "C" }, await Titles(new TaskBoardFilter { Linked = true }));
        Assert.Equal(new[] { "A", "B" }, await Titles(new TaskBoardFilter { Linked = false, Sort = "title" }));
        Assert.Equal(new[] { "C" }, await Titles(new TaskBoardFilter { TicketId = ticket.Id }));
        Assert.Equal(new[] { "A" }, await Titles(new TaskBoardFilter { Assignee = "ADA", Text = "a" }));
        Assert.Equal(new[] { "C" }, await Titles(new TaskBoardFilter { Priority = "High", Limit = 5 }));
    }
}
