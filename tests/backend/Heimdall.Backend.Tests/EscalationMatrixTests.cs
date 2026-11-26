using System.Reflection;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services.Escalations;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Infrastructure.Services.Escalations;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Escalations;
using Heimdall.Shared.Lua.Bridge;
using Heimdall.Shared.Lua.Core;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Escalation matrix: validation, threshold evaluation (line-stop override, disabled cells), versioned saves with
/// conflicts / restore / audit, the runner (levels, idempotency, close on resolve, Pending, lease across instances),
/// manual and rule escalations onto levels, the endpoints (RBAC, tenant scope) and the Lua reads.
/// </summary>
public class EscalationMatrixTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 15, 8, 0, 0, TimeSpan.Zero);

    // ---------------------------------------------------------------- validation

    [Fact]
    public void DefaultMatrix_IsValid_WithFourLevelsAndFiveRows()
    {
        var matrix = EscalationMatrixDefaults.Create();
        var validation = EscalationMatrixValidator.Validate(matrix);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors.Select(e => e.Message)));
        Assert.Equal(4, matrix.Levels.Count);
        Assert.Equal(EscalationRowKeys.All, matrix.Rows.Select(r => r.Key));
    }

    [Fact]
    public void Validation_RequiresStrictlyIncreasingThresholdsAlongARow_IgnoringDisabledCells()
    {
        var matrix = EscalationMatrixDefaults.Create();
        var critical = matrix.Row(EscalationRowKeys.Critical)!;
        critical.Cells[2].ThresholdMinutes = 30; // L3 == L2
        var errors = EscalationMatrixValidator.Validate(matrix).Errors;
        var error = Assert.Single(errors);
        Assert.Equal("rows.Critical.cells.l3.thresholdMinutes", error.Path);
        Assert.Contains("later than L2", error.Message);

        critical.Cells[2].Enabled = false; // a disabled cell does not count
        critical.Cells[3].ThresholdMinutes = 45;
        Assert.True(EscalationMatrixValidator.Validate(matrix).IsValid);
    }

    [Fact]
    public void Validation_ChecksLevelsTargetsAndHandover()
    {
        var matrix = EscalationMatrixDefaults.Create();
        matrix.Levels[1].Name = " shift LEAD "; // duplicate of L1, case and spaces ignored
        var high = matrix.Row(EscalationRowKeys.High)!;
        high.Cells[0].Target = new EscalationTargetDefinition { Kind = EscalationTargetKinds.Role, Value = "wizard" };
        high.Cells[1].Target = new EscalationTargetDefinition { Kind = EscalationTargetKinds.PersonnelGroup, Value = "" };
        high.Cells[2].Handover = "Shout";
        high.Cells[2].ThresholdMinutes = EscalationMatrixRules.MaxThresholdMinutes + 1;

        var paths = EscalationMatrixValidator.Validate(matrix).Errors.Select(e => e.Path).ToList();
        Assert.Contains("levels[1].name", paths);
        Assert.Contains("rows.High.cells.l1.target.value", paths);
        Assert.Contains("rows.High.cells.l2.target.value", paths);
        Assert.Contains("rows.High.cells.l3.handover", paths);
        Assert.Contains("rows.High.cells.l3.thresholdMinutes", paths);

        var six = EscalationMatrixDefaults.Create();
        for (var i = 5; i <= 6; i++) six.Levels.Add(new EscalationLevelDefinition { Id = $"l{i}", Name = $"Level {i}" });
        Assert.Contains(EscalationMatrixValidator.Validate(six.Normalize()).Errors, e => e.Path == "levels" && e.Message.Contains("At most 5"));
    }

    [Fact]
    public void Validation_ReportsMissingAndUnknownRows_AndWarnsAboutSlowLineStops()
    {
        var matrix = EscalationMatrixDefaults.Create();
        matrix.Rows.RemoveAll(r => r.Key == EscalationRowKeys.Low);
        matrix.Rows.Add(new EscalationRowDefinition { Key = "Cosmetic" });
        var validation = EscalationMatrixValidator.Validate(matrix);
        Assert.Contains(validation.Errors, e => e.Path == "rows.Low");
        Assert.Contains(validation.Errors, e => e.Path == "rows.Cosmetic");

        // Normalize adds the missing row (disabled); the line-stop warning is a warning, not an error.
        var fixedUp = EscalationMatrixDefaults.Create();
        fixedUp.Rows.RemoveAll(r => r.Key == EscalationRowKeys.Low);
        fixedUp.Row(EscalationRowKeys.LineStop)!.Cells[0].ThresholdMinutes = 14;
        fixedUp.Row(EscalationRowKeys.LineStop)!.Cells[1].ThresholdMinutes = 40; // later than Critical L2 (30)
        fixedUp.Row(EscalationRowKeys.LineStop)!.Cells[2].ThresholdMinutes = 45;
        var normalized = EscalationMatrixValidator.Validate(fixedUp.Normalize());
        Assert.True(normalized.IsValid, string.Join("; ", normalized.Errors.Select(e => e.Message)));
        Assert.False(fixedUp.Row(EscalationRowKeys.Low)!.Enabled);
        Assert.Contains(normalized.Warnings, w => w.Path == "rows.LineStop.cells.l2.thresholdMinutes");
    }

    // ---------------------------------------------------------------- evaluation

    [Fact]
    public void Evaluate_LineStopOverridesPriority_UnlessTheLineStopRowIsDisabled()
    {
        var matrix = EscalationMatrixDefaults.Create();
        var ladder = EscalationMatrixEvaluator.Evaluate(matrix, "Low", isLineStop: true, T0, T0.AddMinutes(16));
        Assert.Equal(EscalationRowKeys.LineStop, ladder.RowKey);
        Assert.Equal(2, ladder.DueLevel); // 5 and 15 passed
        Assert.Equal(3, ladder.NextAbove(2)!.Level);
        Assert.Equal(T0.AddMinutes(30), ladder.NextAbove(2)!.DueAt);

        matrix.Row(EscalationRowKeys.LineStop)!.Enabled = false;
        var priority = EscalationMatrixEvaluator.Evaluate(matrix, "Low", isLineStop: true, T0, T0.AddMinutes(16));
        Assert.Equal(EscalationRowKeys.Low, priority.RowKey);
        Assert.Equal(0, priority.DueLevel);
    }

    [Fact]
    public void Evaluate_SkipsDisabledCells_AndUnknownPrioritiesUseMedium()
    {
        var matrix = EscalationMatrixDefaults.Create();
        var high = EscalationMatrixEvaluator.Evaluate(matrix, "HIGH", false, T0, T0.AddDays(2));
        Assert.Equal(3, high.DueLevel); // L4 is disabled for High
        Assert.Null(high.NextAbove(3));

        var odd = EscalationMatrixEvaluator.Evaluate(matrix, "urgent-ish", false, T0, T0.AddMinutes(119));
        Assert.Equal(EscalationRowKeys.Medium, odd.RowKey);
        Assert.Equal(0, odd.DueLevel);
        Assert.Equal(1, odd.NextAbove(0)!.Level);
    }

    [Fact]
    public void DefaultManualLevel_MapsLegacyKeywordsOntoLevels()
    {
        var matrix = EscalationMatrixDefaults.Create();
        Assert.Equal(2, EscalationMatrixEvaluator.DefaultManualLevel(matrix, EscalationRowKeys.High, 0, "DedicatedEngineer"));
        Assert.Equal(3, EscalationMatrixEvaluator.DefaultManualLevel(matrix, EscalationRowKeys.High, 0, "Management"));
        Assert.Equal(1, EscalationMatrixEvaluator.DefaultManualLevel(matrix, EscalationRowKeys.High, 0, "OEM hotline"));
        Assert.Equal(4, EscalationMatrixEvaluator.DefaultManualLevel(matrix, EscalationRowKeys.High, 4, null)); // capped at the top
    }

    // ---------------------------------------------------------------- host

    private sealed class Host : IAsyncDisposable
    {
        public required ServiceProvider Provider { get; init; }
        public required string DbName { get; init; }
        public ManualClock Clock { get; } = new(T0);
        public TestHubContext Hub { get; } = new();

        public AppDbContext Db(string? tenant = null) =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(DbName).Options) { CurrentOrganizationId = tenant };

        public TicketEscalationRunner Runner(string instance = "inst-a") =>
            new(Provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(new TicketEscalationRunnerOptions { InstanceId = instance, TickSeconds = 30 }),
                NullLogger<TicketEscalationRunner>.Instance, Hub, Clock);

        public TicketEscalationService Service(AppDbContext db) => new(db, Clock);

        public async Task<MaintenanceTicket> AddTicketAsync(string priority = "Critical", bool lineStop = false, string status = "Open",
            string? org = "org-a", TimeSpan? age = null, Guid? machineId = null)
        {
            var ticket = new MaintenanceTicket
            {
                Title = $"{priority} ticket",
                Priority = priority,
                IsLineStop = lineStop,
                Status = status,
                OrganizationId = org,
                CreatedAt = Clock.GetUtcNow() - (age ?? TimeSpan.Zero),
                MachineId = machineId
            };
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

        public async Task<List<TicketEscalationEvent>> EventsAsync(Guid id)
        {
            await using var db = Db();
            return await db.TicketEscalationEvents.AsNoTracking().Where(e => e.TicketId == id).OrderBy(e => e.OccurredAt).ToListAsync();
        }

        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    private static Host NewHost()
    {
        var dbName = $"escalation-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        return new Host { Provider = services.BuildServiceProvider(), DbName = dbName };
    }

    // ---------------------------------------------------------------- runner

    [Fact]
    public async Task Runner_RaisesToTheDueLevel_Once_ThenFollowsTheClock()
    {
        await using var host = NewHost();
        var ticket = await host.AddTicketAsync("Critical", age: TimeSpan.FromMinutes(35));
        var runner = host.Runner();

        var first = await runner.TickAsync();
        Assert.True(first.Leader);
        Assert.Equal(1, first.Escalated);

        var raised = await host.TicketAsync(ticket.Id);
        Assert.True(raised.IsEscalated);
        Assert.Equal(2, raised.EscalationLevel); // Critical: L1 15 min, L2 30 min
        Assert.Equal(T0, raised.EscalationLevelReachedAt);
        Assert.Equal(TicketEscalationSources.MatrixActor, raised.EscalatedBy);
        Assert.Equal(EscalationHandoverState.HandOff, raised.EscalationHandoverState);
        Assert.Contains("Matrix: Critical L2 after 30 min (passed L1 unattended)", raised.EscalationReason);
        var entry = Assert.Single(await host.EventsAsync(ticket.Id));
        Assert.Equal((TicketEscalationSources.Matrix, TicketEscalationActions.Escalated, 2, 30), (entry.Source, entry.Action, entry.Level, entry.ThresholdMinutes!.Value));
        Assert.Equal("org-a", entry.OrganizationId);

        // Idempotent: nothing new is due.
        Assert.Equal(0, (await runner.TickAsync()).Escalated);
        Assert.Single(await host.EventsAsync(ticket.Id));

        host.Clock.Advance(TimeSpan.FromMinutes(30)); // 65 min: L3 (60)
        Assert.Equal(1, (await runner.TickAsync()).Escalated);
        Assert.Equal(3, (await host.TicketAsync(ticket.Id)).EscalationLevel);
        Assert.Equal(2, (await host.EventsAsync(ticket.Id)).Count);
        Assert.Contains(host.Hub.TestClients.Audiences, a => a.Contains("org:org-a"));
    }

    [Fact]
    public async Task Runner_ClosesTheEscalationOfAResolvedTicket_AndDoesNotReescalateClosedLevels()
    {
        await using var host = NewHost();
        var ticket = await host.AddTicketAsync("High", age: TimeSpan.FromMinutes(31));
        var runner = host.Runner();
        await runner.TickAsync();
        Assert.Equal(1, (await host.TicketAsync(ticket.Id)).EscalationLevel);

        await using (var db = host.Db())
        {
            var tracked = await db.MaintenanceTickets.SingleAsync(t => t.Id == ticket.Id);
            tracked.Status = "Resolved";
            await db.SaveChangesAsync();
        }
        var round = await runner.TickAsync();
        Assert.Equal(1, round.Closed);
        var resolved = await host.TicketAsync(ticket.Id);
        Assert.False(resolved.IsEscalated);
        Assert.Equal(1, resolved.EscalationLevel); // the reached level is kept
        Assert.Equal(TicketEscalationSources.MatrixActor, resolved.EscalationClosedBy);
        Assert.Equal(TicketEscalationActions.Closed, (await host.EventsAsync(ticket.Id)).Last().Action);
        Assert.Equal(0, (await runner.TickAsync()).Closed);

        // Manually de-escalated but still open: no new matrix event until the next level is due.
        var other = await host.AddTicketAsync("High", age: TimeSpan.FromMinutes(31));
        await runner.TickAsync();
        await using (var db = host.Db()) await host.Service(db).DeescalateAsync(other.Id, "lead", "handled on the phone");
        Assert.Equal(0, (await runner.TickAsync()).Escalated);
        Assert.False((await host.TicketAsync(other.Id)).IsEscalated);
        host.Clock.Advance(TimeSpan.FromMinutes(90)); // 121 min: High L2 (120)
        Assert.Equal(1, (await runner.TickAsync()).Escalated);
        Assert.Equal(2, (await host.TicketAsync(other.Id)).EscalationLevel);
    }

    [Fact]
    public async Task Runner_AfterAManualEscalationBelowAnAnnouncedLevel_SkipsThatLevel_AndMovesOnToTheNextDueOne()
    {
        await using var host = NewHost();
        var ticket = await host.AddTicketAsync("Critical", age: TimeSpan.FromMinutes(35)); // L1 15, L2 30, L3 60, L4 120
        var runner = host.Runner();
        Assert.Equal(1, (await runner.TickAsync()).Escalated);
        Assert.Equal(2, (await host.TicketAsync(ticket.Id)).EscalationLevel);

        // A person hands the ticket back to the L1 target.
        await using (var db = host.Db()) await host.Service(db).EscalateAsync(ticket.Id, 1, "back to the cell lead", "lead-1");
        Assert.Equal(1, (await host.TicketAsync(ticket.Id)).EscalationLevel);

        // L2 is due above L1 but was announced already: nothing happens, round after round.
        for (var i = 0; i < 3; i++)
        {
            var round = await runner.TickAsync();
            Assert.Equal((0, 0), (round.Escalated, round.Closed));
        }
        Assert.Equal(1, (await host.TicketAsync(ticket.Id)).EscalationLevel);
        Assert.Equal(2, (await host.EventsAsync(ticket.Id)).Count);

        host.Clock.Advance(TimeSpan.FromMinutes(30)); // 65 min: L3 is due and new
        Assert.Equal(1, (await runner.TickAsync()).Escalated);
        var raised = await host.TicketAsync(ticket.Id);
        Assert.Equal(3, raised.EscalationLevel);
        Assert.DoesNotContain("passed L2", raised.EscalationReason); // L2 was not passed unattended, it was announced
        Assert.Equal(new[] { 2, 3 }, (await host.EventsAsync(ticket.Id)).Where(e => e.Source == TicketEscalationSources.Matrix).Select(e => e.Level));
    }

    [Fact]
    public async Task Runner_PagesThroughEveryCandidate_NewTicketsDoNotStarve()
    {
        await using var host = NewHost();
        var tickets = new List<MaintenanceTicket>();
        // Seven tickets old enough for L1, two of them created at the same instant, and a page size of three.
        for (var i = 0; i < 7; i++) tickets.Add(await host.AddTicketAsync("Critical", age: TimeSpan.FromMinutes(i is 3 or 4 ? 20 : 16 + i)));
        var runner = new TicketEscalationRunner(host.Provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new TicketEscalationRunnerOptions { InstanceId = "inst-a", TickSeconds = 30, BatchSize = 3 }),
            NullLogger<TicketEscalationRunner>.Instance, host.Hub, host.Clock);

        var round = await runner.TickAsync();
        Assert.Equal((true, 7, 7), (round.Leader, round.Evaluated, round.Escalated));
        foreach (var t in tickets) Assert.Equal(1, (await host.TicketAsync(t.Id)).EscalationLevel);
        Assert.Equal(0, (await runner.TickAsync()).Escalated);
    }

    /// <summary>A clock that moves on by a fixed step every time it is read: a round that takes "long".</summary>
    private sealed class SteppingClock : TimeProvider
    {
        private readonly TimeSpan _step;
        private DateTimeOffset _now;
        public SteppingClock(DateTimeOffset start, TimeSpan step) { _now = start; _step = step; }
        private int _reads;
        public bool Frozen { get; set; }
        /// <summary>Called with the number of the read (1-based) before it returns.</summary>
        public Action<int>? OnRead { get; set; }
        public override DateTimeOffset GetUtcNow()
        {
            var value = _now;
            if (!Frozen) _now += _step;
            OnRead?.Invoke(++_reads);
            return value;
        }
        public DateTimeOffset Peek => _now;
    }

    [Fact]
    public async Task Runner_RenewsItsLeaseDuringALongRound_AndStopsWhenAnotherInstanceTookOver()
    {
        await using var host = NewHost();
        for (var i = 0; i < 6; i++) await host.AddTicketAsync("Critical", age: TimeSpan.FromMinutes(20 + i));
        var scopes = host.Provider.GetRequiredService<IServiceScopeFactory>();
        var options = new TicketEscalationRunnerOptions { InstanceId = "inst-a", TickSeconds = 30, BatchSize = 2 };

        // Every look at the clock costs 20 s; the lease lasts 90 s, so the round outlives several leases.
        var clock = new SteppingClock(T0, TimeSpan.FromSeconds(20));
        var runner = new TicketEscalationRunner(scopes, Options.Create(options), NullLogger<TicketEscalationRunner>.Instance, host.Hub, clock);
        var round = await runner.TickAsync();
        Assert.Equal((true, 6, 6), (round.Leader, round.Evaluated, round.Escalated));
        clock.Frozen = true;
        await using (var db = host.Db())
        {
            var lease = await db.EscalationRunnerLeases.AsNoTracking().SingleAsync();
            Assert.Equal("inst-a", lease.LeaseOwner);
            Assert.True(lease.LeaseExpiresAt > T0 + options.LeaseDuration, "the lease was renewed after the first claim");
            Assert.True(lease.LeaseExpiresAt > clock.Peek - TimeSpan.FromSeconds(60), "and is still held when the round ends");
        }

        // Another instance takes the lease over while this one is in the middle of a round: it stops.
        await using var second = NewHost();
        for (var i = 0; i < 6; i++) await second.AddTicketAsync("Critical", age: TimeSpan.FromMinutes(20 + i));
        var slow = new SteppingClock(T0, TimeSpan.FromSeconds(20));
        var victim = new TicketEscalationRunner(second.Provider.GetRequiredService<IServiceScopeFactory>(), Options.Create(options),
            NullLogger<TicketEscalationRunner>.Instance, null, slow);
        slow.OnRead = reads =>
        {
            if (reads != 4) return; // after the round's own claim, before its first renewal
            using var db = second.Db();
            var lease = db.EscalationRunnerLeases.Single();
            lease.LeaseOwner = "inst-b";
            lease.LeaseExpiresAt = T0.AddHours(6);
            lease.Version = Guid.NewGuid();
            db.SaveChanges();
        };
        var stolen = await victim.TickAsync();
        Assert.False(stolen.Leader);
        Assert.True(stolen.Escalated < 6, $"the round stopped before the last ticket ({stolen.Escalated} raised)");
        await using (var db = second.Db())
        {
            var lease = await db.EscalationRunnerLeases.AsNoTracking().SingleAsync();
            Assert.Equal("inst-b", lease.LeaseOwner);   // not taken back, and no heartbeat written over it
            Assert.Null(lease.LastRunAt);
        }
    }

    [Fact]
    public async Task Runner_SuspendsPendingTickets_WhenTheMatrixSaysSo()
    {
        await using var host = NewHost();
        var pending = await host.AddTicketAsync("Critical", status: "Pending", age: TimeSpan.FromHours(3));
        var runner = host.Runner();
        Assert.Equal(0, (await runner.TickAsync()).Escalated);

        var matrix = EscalationMatrixDefaults.Create();
        matrix.SuspendWhilePending = false;
        await using (var db = host.Db()) await host.Service(db).SaveAsync("org-a", matrix, 0, "count pending tickets too", "manager-1");
        Assert.Equal(1, (await runner.TickAsync()).Escalated);
        Assert.Equal(4, (await host.TicketAsync(pending.Id)).EscalationLevel);
    }

    [Fact]
    public async Task Runner_Lease_OnlyOneInstanceRunsARound_UntilTheLeaseLapses()
    {
        await using var host = NewHost();
        var ticket = await host.AddTicketAsync("Critical", age: TimeSpan.FromMinutes(20));
        var a = host.Runner("inst-a");
        var b = host.Runner("inst-b");

        Assert.True((await a.TickAsync()).Leader);
        Assert.False((await b.TickAsync()).Leader); // a holds the lease
        Assert.Single(await host.EventsAsync(ticket.Id));

        host.Clock.Advance(TimeSpan.FromSeconds(30));
        Assert.True((await a.TickAsync()).Leader); // renews its own lease
        Assert.False((await b.TickAsync()).Leader);

        host.Clock.Advance(TimeSpan.FromMinutes(5)); // a died: its lease lapsed
        Assert.True((await b.TickAsync()).Leader);
        Assert.False((await a.TickAsync()).Leader);

        await using var db = host.Db();
        var lease = await db.EscalationRunnerLeases.SingleAsync();
        Assert.Equal("inst-b", lease.LeaseOwner);
        Assert.Equal(host.Clock.GetUtcNow(), lease.LastRunAt);

        await b.ReleaseLeaseAsync();
        Assert.True((await a.TickAsync()).Leader); // released on shutdown: taken over at once
    }

    [Fact]
    public async Task Runner_UsesEachOrganizationsMatrix_AndThePlatformDefaultOtherwise()
    {
        await using var host = NewHost();
        var strict = EscalationMatrixDefaults.Create();
        strict.Row(EscalationRowKeys.Low)!.Cells[0].ThresholdMinutes = 1;
        await using (var db = host.Db()) await host.Service(db).SaveAsync("org-a", strict, 0, "tighter low priority", "manager-a");

        var a = await host.AddTicketAsync("Low", org: "org-a", age: TimeSpan.FromMinutes(2));
        var b = await host.AddTicketAsync("Low", org: "org-b", age: TimeSpan.FromMinutes(2));
        await host.Runner().TickAsync();
        Assert.Equal(1, (await host.TicketAsync(a.Id)).EscalationLevel);
        Assert.Equal(0, (await host.TicketAsync(b.Id)).EscalationLevel);
        Assert.Equal(1, (await host.EventsAsync(a.Id)).Single().MatrixVersion);
    }

    // ---------------------------------------------------------------- versions

    [Fact]
    public async Task Save_IsVersioned_AuditedAndConflictChecked_AndRestoreAppendsAVersion()
    {
        await using var host = NewHost();
        await using var db = host.Db();
        var service = host.Service(db);

        var inherited = await service.GetMatrixAsync("org-a");
        Assert.True(inherited.Inherited);
        Assert.Equal("built-in", inherited.InheritedFrom);
        Assert.Equal(0, inherited.Version);

        var edited = inherited.Definition.Clone();
        edited.Levels[0].Name = "Line lead";
        var v1 = await service.SaveAsync("org-a", edited, 0, "rename L1", "manager-1");
        Assert.Equal(1, v1.Version);
        Assert.False(v1.Inherited);
        Assert.Equal("manager-1", v1.UpdatedBy);

        // A second editor that loaded version 0 is refused instead of overwriting version 1.
        var stale = await Assert.ThrowsAsync<EscalationMatrixConflictException>(() => service.SaveAsync("org-a", EscalationMatrixDefaults.Create(), 0, "other edit", "manager-2"));
        Assert.Equal(1, stale.CurrentVersion);

        var broken = EscalationMatrixDefaults.Create();
        broken.Row(EscalationRowKeys.High)!.Cells[1].ThresholdMinutes = 5;
        await Assert.ThrowsAsync<EscalationMatrixValidationException>(() => service.SaveAsync("org-a", broken, 1, "bad", "manager-1"));

        var restored = await service.RestoreAsync("org-a", 0, 1, null, "manager-2");
        Assert.Equal(2, restored!.Version);
        Assert.Equal("Shift lead", restored.Definition.Levels[0].Name);

        var versions = await service.ListVersionsAsync("org-a");
        Assert.Equal(new[] { 2, 1 }, versions.Select(v => v.Version));
        Assert.True(versions[0].Current);
        Assert.Equal(0, versions[0].RestoredFromVersion);
        Assert.Equal("Restored version 0", versions[0].ChangeNote);
        Assert.Equal("Line lead", (await service.GetVersionAsync("org-a", 1))!.Definition.Levels[0].Name);

        var audit = await db.AuditLogs.AsNoTracking().Where(a => a.EntityType == "EscalationMatrix").OrderBy(a => a.Timestamp).ToListAsync();
        Assert.Equal(new[] { "org-a:v1", "org-a:v2" }, audit.Select(a => a.EntityId));
        Assert.Equal("RESTORE", audit[1].Action);

        // Other organizations still inherit (now the platform default once that exists).
        await service.SaveAsync(TicketEscalationService.PlatformKey, EscalationMatrixDefaults.Create(), 0, "platform baseline", "admin");
        var other = await service.GetMatrixAsync("org-b");
        Assert.Equal(("platform", 1), (other.InheritedFrom, other.Version));
    }

    [Fact]
    public async Task Save_RefusesUnknownGroupsAndUsers()
    {
        await using var host = NewHost();
        await using var db = host.Db();
        var group = new PersonnelGroup { Name = "Line 3 maintenance", OrganizationId = "org-a" };
        var foreign = new PersonnelGroup { Name = "Other plant", OrganizationId = "org-b" };
        db.PersonnelGroups.AddRange(group, foreign);
        db.AuthUsers.Add(new AuthUser { Id = "u-anna", Name = "Anna", Email = "anna@plant" });
        await db.SaveChangesAsync();

        var matrix = EscalationMatrixDefaults.Create();
        matrix.Row(EscalationRowKeys.High)!.Cells[0].Target = new EscalationTargetDefinition { Kind = EscalationTargetKinds.PersonnelGroup, Value = group.Id.ToString(), Label = group.Name };
        matrix.Row(EscalationRowKeys.High)!.Cells[1].Target = new EscalationTargetDefinition { Kind = EscalationTargetKinds.User, Value = "u-anna" };
        Assert.True((await host.Service(db).ValidateAsync(matrix, "org-a")).IsValid);

        matrix.Row(EscalationRowKeys.High)!.Cells[0].Target.Value = foreign.Id.ToString();
        matrix.Row(EscalationRowKeys.High)!.Cells[1].Target.Value = "u-ghost";
        var errors = (await Assert.ThrowsAsync<EscalationMatrixValidationException>(() => host.Service(db).SaveAsync("org-a", matrix, 0, "x", "m"))).Validation.Errors;
        Assert.Contains(errors, e => e.Path == "rows.High.cells.l1.target.value" && e.Message.Contains("group"));
        Assert.Contains(errors, e => e.Path == "rows.High.cells.l2.target.value" && e.Message.Contains("user"));
    }

    [Fact]
    public async Task Validate_ReportsIncompleteBodies_InsteadOfFailingOnNulls()
    {
        // POST escalations/matrix/validate (any signed-in user) and PUT matrix answered 500 for these bodies.
        await using var host = NewHost();
        await using var db = host.Db();

        // An enabled user cell without a value.
        var matrix = EscalationMatrixDefaults.Create();
        matrix.Row(EscalationRowKeys.High)!.Cells[0].Target = new EscalationTargetDefinition { Kind = EscalationTargetKinds.User, Value = null };
        var missingUser = await host.Service(db).ValidateAsync(matrix, "org-a");
        Assert.Contains(missingUser.Errors, e => e.Path == "rows.High.cells.l1.target.value");
        await Assert.ThrowsAsync<EscalationMatrixValidationException>(() => host.Service(db).SaveAsync("org-a", matrix, 0, "x", "m"));

        // JSON nulls where lists, cells, targets and keys belong.
        foreach (var json in new[]
                 {
                     "{\"levels\":null,\"rows\":null}",
                     "{\"levels\":[null,{\"id\":null,\"name\":null}],\"rows\":[null,{\"key\":null,\"cells\":null},{\"key\":\"High\",\"cells\":[null,{\"levelId\":null,\"target\":null,\"handover\":null}]}]}",
                     "{\"levels\":[{\"id\":\"l1\",\"name\":\"One\"}],\"rows\":[{\"key\":\"High\",\"enabled\":true,\"cells\":[{\"levelId\":\"l1\",\"enabled\":true,\"target\":{\"kind\":null}}]}]}"
                 })
        {
            var definition = EscalationMatrixJson.Deserialize(json);
            Assert.NotNull(definition);
            Assert.False((await host.Service(db).ValidateAsync(definition, "org-a")).IsValid);
            Assert.False(EscalationMatrixValidator.Validate(definition!.Clone().Normalize()).IsValid);
        }
    }

    // ---------------------------------------------------------------- manual and rule escalation

    [Fact]
    public async Task ManualEscalation_LandsOnTheChosenLevel_WithTheLevelsTargetOrAnOverride()
    {
        await using var host = NewHost();
        await using var db = host.Db();
        var group = new PersonnelGroup { Name = "Robotics crew", OrganizationId = "org-a", Members = { new PersonnelGroupMember { UserId = "u-1", UserName = "Bence" } } };
        db.PersonnelGroups.Add(group);
        db.AuthUsers.AddRange(new AuthUser { Id = "u-m", Name = "Marta Manager", Email = "m@x", Role = "manager" }, new AuthUser { Id = "u-t", Name = "Tom Tech", Email = "t@x", Role = "technician" });
        db.AuthMembers.AddRange(new AuthMember { Id = "m1", OrganizationId = "org-a", UserId = "u-m" }, new AuthMember { Id = "m2", OrganizationId = "org-a", UserId = "u-t" });
        await db.SaveChangesAsync();
        var ticket = await host.AddTicketAsync("Medium");

        var service = host.Service(db);
        var escalated = await service.EscalateAsync(ticket.Id, 3, "line down soon", "lead-1");
        Assert.Equal(3, escalated!.EscalationLevel);
        Assert.Equal("Manager", escalated.EscalationTarget);
        Assert.Equal(EscalationHandoverState.ParallelWork, escalated.EscalationHandoverState);
        var state = await service.GetTicketStateAsync(ticket.Id);
        Assert.Equal(TicketEscalationSources.Manual, state!.Source);
        Assert.Equal(new[] { "Marta Manager" }, state.History.Single().Recipients.Select(r => r.Name));
        Assert.True(state.Ladder[2].Current);
        Assert.True(state.Ladder[0].Reached);
        Assert.Null(state.NextLevel); // Medium L4 is disabled

        var overridden = await service.EscalateAsync(ticket.Id, 2, null, "lead-1", EscalationHandoverState.Notification,
            new EscalationTargetDefinition { Kind = EscalationTargetKinds.PersonnelGroup, Value = group.Id.ToString() });
        Assert.Equal(2, overridden!.EscalationLevel); // manual may set a lower level; the matrix raises it again when due
        Assert.Equal("Robotics crew", overridden.EscalationTarget);
        var recipients = TicketEscalationState.ParseRecipients((await host.EventsAsync(ticket.Id)).Last().RecipientsJson);
        Assert.Equal(new[] { "Bence" }, recipients.Select(r => r.Name).ToArray());
    }

    [Fact]
    public async Task LegacyEscalateEndpoints_RecordTheCaller_NotANameFromTheBody()
    {
        // POST tickets/{id}/escalate, /deescalate and POST tickets took the actor from the body: any ticket user
        // could write the escalation history in a colleague's name, or as "System:..." (recorded as a rule).
        await using var host = NewHost();
        await using var db = host.Db();
        var repository = new MaintenanceTicketRepository(db);
        MaintenanceTicketController As(System.Security.Claims.ClaimsPrincipal user) =>
            new MaintenanceTicketController(repository, host.Hub, new NoCache(), escalations: host.Service(db)).As(user);
        var technician = TestSupport.Caller(null, "tech-1", HeimdallRoles.Technician);
        var ticket = await host.AddTicketAsync("Low", org: null);

        Assert.IsType<OkObjectResult>(await As(technician).EscalateTicket(ticket.Id, new EscalateTicketRequest("urgent", "System:EscalationMatrix")));
        Assert.IsType<OkObjectResult>(await As(technician).EscalateTicket(ticket.Id, new EscalateTicketRequest("urgent", "Marta Manager", Level: 3)));
        Assert.IsType<OkObjectResult>(await As(technician).DeescalateTicket(ticket.Id, new DeescalateTicketRequest("Marta Manager", "fine")));
        var events = await host.EventsAsync(ticket.Id);
        Assert.Equal(3, events.Count);
        Assert.All(events, e => Assert.Equal("tech-1", e.Actor));
        Assert.Equal("tech-1", (await host.TicketAsync(ticket.Id)).EscalationClosedBy);

        // A ticket that arrives escalated: the caller escalated it, whatever the body says (no "Rule" source).
        var created = Assert.IsType<MaintenanceTicket>(Assert.IsType<CreatedAtActionResult>((await As(technician).CreateTicket(
            new CreateTicketRequest { Title = "Leak", Priority = "Low", IsEscalated = true, EscalatedBy = "System:AutoCollisionRule" })).Result).Value);
        var arrival = Assert.Single(await host.EventsAsync(created.Id));
        Assert.Equal((TicketEscalationSources.Manual, "tech-1"), (arrival.Source, arrival.Actor));

        // Platform administrators (integrations acting for someone) may still name the actor.
        Assert.IsType<OkObjectResult>(await As(TestSupport.PlatformAdmin("root")).EscalateTicket(ticket.Id, new EscalateTicketRequest("import", "Shift lead A", Level: 2)));
        Assert.Single(await host.EventsAsync(ticket.Id), e => e.Actor == "Shift lead A");
    }

    [Fact]
    public async Task EntityPut_DoesNotChangeTheEscalationState()
    {
        // The BFF edits a ticket by PUTting the copy it read before (toBackendTicketPayload). The repository used to
        // take the escalation fields from that body: an edit racing the runner de-escalated the ticket without a
        // history event, and every edit after an escalation reset its target, actor and time.
        await using var host = NewHost();
        var ticket = await host.AddTicketAsync("Critical", age: TimeSpan.FromMinutes(35), org: null);
        var stale = await host.TicketAsync(ticket.Id); // read before the runner's round
        Assert.Equal(1, (await host.Runner().TickAsync()).Escalated);
        var raised = await host.TicketAsync(ticket.Id);
        Assert.True(raised.IsEscalated);

        await using (var db = host.Db())
        {
            var controller = new MaintenanceTicketController(new MaintenanceTicketRepository(db), host.Hub, new NoCache())
                .As(TestSupport.Caller(null, "tech-1", HeimdallRoles.Technician));
            stale.Title = "Renamed";
            stale.EscalatedBy = "Somebody else";
            stale.EscalationTarget = "DedicatedEngineer";
            Assert.IsType<NoContentResult>(await controller.UpdateTicket(ticket.Id, TestSupport.Body<UpdateTicketRequest>(stale)));
        }

        var stored = await host.TicketAsync(ticket.Id);
        Assert.Equal("Renamed", stored.Title);
        Assert.Equal(
            (raised.IsEscalated, raised.EscalationLevel, raised.EscalatedAt, raised.EscalatedBy, raised.EscalationTarget, raised.EscalationReason, raised.EscalationHandoverState),
            (stored.IsEscalated, stored.EscalationLevel, stored.EscalatedAt, stored.EscalatedBy, stored.EscalationTarget, stored.EscalationReason, stored.EscalationHandoverState));
        Assert.Single(await host.EventsAsync(ticket.Id));

        // The other direction: a body that claims an escalation opens none.
        var plain = await host.AddTicketAsync("Low", org: null);
        await using (var db = host.Db())
        {
            var body = await host.TicketAsync(plain.Id);
            body.IsEscalated = true;
            body.EscalatedBy = "System:EscalationMatrix";
            body.EscalatedAt = DateTimeOffset.UtcNow;
            await new MaintenanceTicketRepository(db).UpdateAsync(body);
        }
        var untouched = await host.TicketAsync(plain.Id);
        Assert.False(untouched.IsEscalated);
        Assert.Null(untouched.EscalatedBy);
        Assert.Empty(await host.EventsAsync(plain.Id));
    }

    [Fact]
    public async Task LegacyEscalateEndpoint_AndTheCollisionRule_MapOntoLevels()
    {
        await using var host = NewHost();
        await using var db = host.Db();
        var repository = new MaintenanceTicketRepository(db);
        var controller = new MaintenanceTicketController(repository, host.Hub, new NoCache(), escalations: host.Service(db));

        var robot = new Machine { Id = Guid.NewGuid(), Name = "KUKA-R2" };
        db.Machines.Add(robot);
        await db.SaveChangesAsync();
        var created = Assert.IsType<MaintenanceTicket>(Assert.IsType<CreatedAtActionResult>(
            (await controller.CreateTicket(new CreateTicketRequest { Title = "Robot collision on axis 2", MachineId = robot.Id, Priority = "High" })).Result).Value);
        Assert.Equal(2, created.EscalationLevel); // the dedicated-engineer level
        var rule = Assert.Single(await host.EventsAsync(created.Id));
        Assert.Equal((TicketEscalationSources.Rule, "System:AutoCollisionRule"), (rule.Source, rule.Actor));
        Assert.Equal(EscalationHandoverState.HandOff, rule.Handover);

        var plain = await repository.CreateAsync(new MaintenanceTicket { Title = "Leak", Priority = "Low", EscalationLevel = 4 });
        Assert.Equal(0, plain.EscalationLevel); // server-owned, never from the body

        var ok = Assert.IsType<OkObjectResult>(await controller.EscalateTicket(plain.Id, new EscalateTicketRequest("needs management", "lead", Target: "Management")));
        Assert.Equal(3, Assert.IsType<MaintenanceTicket>(ok.Value).EscalationLevel);
        var withLevel = Assert.IsType<OkObjectResult>(await controller.EscalateTicket(plain.Id, new EscalateTicketRequest("OEM", "lead", EscalationHandoverState.HandOff, "Bosch hotline", Level: 4)));
        var top = Assert.IsType<MaintenanceTicket>(withLevel.Value);
        Assert.Equal((4, "Bosch hotline", EscalationHandoverState.HandOff), (top.EscalationLevel, top.EscalationTarget, top.EscalationHandoverState));

        Assert.IsType<OkObjectResult>(await controller.DeescalateTicket(plain.Id, new DeescalateTicketRequest("lead", "fixed")));
        var history = await host.EventsAsync(plain.Id);
        Assert.Equal(new[] { "Escalated", "Escalated", "Deescalated" }, history.Select(e => e.Action));
        Assert.Equal(4, history.Last().Level);
    }

    private sealed class NoCache : Heimdall.Backend.Api.Services.ICacheService
    {
        public Task<T?> GetAsync<T>(string key) => Task.FromResult<T?>(default);
        public Task SetAsync<T>(string key, T value, TimeSpan? absoluteExpiration = null, TimeSpan? slidingExpiration = null) => Task.CompletedTask;
        public Task RemoveAsync(string key) => Task.CompletedTask;
        public Task<T> GetOrSetAsync<T>(string key, Func<Task<T>> factory, TimeSpan? expiration = null) => factory();
        public Task InvalidateNamespaceAsync(string ns) => Task.CompletedTask;
        public Task<string> NamespacedKeyAsync(string ns, string key) => Task.FromResult($"{ns}:{key}");
    }

    // ---------------------------------------------------------------- endpoints

    private static EscalationController Controller(Host host, AppDbContext db, System.Security.Claims.ClaimsPrincipal user, string? scope)
    {
        var controller = new EscalationController(host.Service(db), hub: host.Hub).As(user);
        if (scope != null) controller.HttpContext.Items[TenantScopeMiddleware.ScopeItemKey] = scope;
        return controller;
    }

    [Fact]
    public void Rbac_EditingNeedsTheMatrixPolicy_ReadingNeedsASession_EscalatingNeedsMaintenanceOperations()
    {
        static string? PolicyOf(string method) =>
            typeof(EscalationController).GetMethod(method)!.GetCustomAttributes<AuthorizeAttribute>().SingleOrDefault()?.Policy;
        Assert.Equal(AuthorizationPolicies.EscalationMatrixManagement, PolicyOf(nameof(EscalationController.SaveMatrix)));
        Assert.Equal(AuthorizationPolicies.EscalationMatrixManagement, PolicyOf(nameof(EscalationController.Restore)));
        Assert.Equal(AuthorizationPolicies.MaintenanceOperations, PolicyOf(nameof(EscalationController.Escalate)));
        Assert.Equal(AuthorizationPolicies.MaintenanceOperations, PolicyOf(nameof(EscalationController.Deescalate)));
        Assert.Null(PolicyOf(nameof(EscalationController.GetMatrix)));
        Assert.Null(PolicyOf(nameof(EscalationController.Overview)));
        Assert.NotNull(typeof(EscalationController).GetCustomAttribute<AuthorizeAttribute>());

        // The policy in Program.cs: managers and administrators, not technicians or shift leaders.
        var program = File.ReadAllText(Path.Combine(RepoRoot(), "src/backend/Heimdall.Backend.Api/Program.cs"));
        {
            var line = program.Split('\n').SkipWhile(l => !l.Contains("AuthorizationPolicies.EscalationMatrixManagement")).Skip(1).First();
            foreach (var role in EscalationController.EscalationMatrixManagementRoles)
                Assert.Contains($"HeimdallRoles.{typeof(HeimdallRoles).GetFields().Single(f => f.IsLiteral && (string?)f.GetRawConstantValue() == role).Name}", line);
            Assert.DoesNotContain("HeimdallRoles.Technician", line);
            Assert.DoesNotContain("HeimdallRoles.ShiftLeader", line);
        }
    }

    /// <summary>The repository root, from this source file's compile-time path (works with any artifacts path).</summary>
    private static string RepoRoot([System.Runtime.CompilerServices.CallerFilePath] string source = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(source)!, "../../.."));

    [Fact]
    public async Task Endpoints_ReadSaveAndScope()
    {
        await using var host = NewHost();
        await using var db = host.Db("org-a");

        var technician = Controller(host, db, TestSupport.Caller("org-a", "tech", HeimdallRoles.Technician), "org-a");
        var read = Assert.IsType<EscalationMatrixResponse>(Assert.IsType<OkObjectResult>((await technician.GetMatrix(null, default)).Result).Value);
        Assert.False(read.CanEdit);
        Assert.True(read.Validation.IsValid);

        var manager = Controller(host, db, TestSupport.Caller("org-a", "boss", HeimdallRoles.Manager), "org-a");
        Assert.True(Assert.IsType<EscalationMatrixResponse>(Assert.IsType<OkObjectResult>((await manager.GetMatrix(null, default)).Result).Value).CanEdit);

        var definition = EscalationMatrixDefaults.Create();
        Assert.IsType<BadRequestObjectResult>(await manager.SaveMatrix(new SaveEscalationMatrixRequest { Definition = definition, ExpectedVersion = 0 }, null, default)); // no note
        var saved = Assert.IsType<OkObjectResult>(await manager.SaveMatrix(new SaveEscalationMatrixRequest { Definition = definition, ExpectedVersion = 0, ChangeNote = "baseline" }, "org-b", default));
        Assert.Equal(("org-a", 1), (((EscalationMatrixResponse)saved.Value!).Matrix.OrganizationKey, ((EscalationMatrixResponse)saved.Value!).Matrix.Version)); // a tenant cannot name another organization
        Assert.IsType<ConflictObjectResult>(await manager.SaveMatrix(new SaveEscalationMatrixRequest { Definition = definition, ExpectedVersion = 0, ChangeNote = "again" }, null, default));

        definition.Row(EscalationRowKeys.Low)!.Cells[1].ThresholdMinutes = 1;
        var invalid = Assert.IsType<BadRequestObjectResult>(await manager.SaveMatrix(new SaveEscalationMatrixRequest { Definition = definition, ExpectedVersion = 1, ChangeNote = "x" }, null, default));
        Assert.Contains(((EscalationMatrixProblem)invalid.Value!).Errors, e => e.Path == "rows.Low.cells.l2.thresholdMinutes");

        // A user without an organization reads the platform default and cannot write.
        var orphan = Controller(host, db, TestSupport.Caller(null, "lost", HeimdallRoles.Manager), TenantScopeMiddleware.NoOrganizationSentinel);
        Assert.False(Assert.IsType<EscalationMatrixResponse>(Assert.IsType<OkObjectResult>((await orphan.GetMatrix(null, default)).Result).Value).CanEdit);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await orphan.SaveMatrix(new SaveEscalationMatrixRequest { Definition = EscalationMatrixDefaults.Create(), ChangeNote = "x" }, null, default)).StatusCode);

        // Platform administrators edit the platform default, or a named organization.
        await using var adminDb = host.Db();
        var admin = Controller(host, adminDb, TestSupport.PlatformAdmin(), null);
        var forOrg = Assert.IsType<OkObjectResult>(await admin.SaveMatrix(new SaveEscalationMatrixRequest { Definition = EscalationMatrixDefaults.Create(), ExpectedVersion = 1, ChangeNote = "admin fix" }, "org-a", default));
        Assert.Equal(2, ((EscalationMatrixResponse)forOrg.Value!).Matrix.Version);
        var platform = Assert.IsType<EscalationMatrixResponse>(Assert.IsType<OkObjectResult>((await admin.GetMatrix(null, default)).Result).Value);
        Assert.Equal((TicketEscalationService.PlatformKey, true), (platform.Matrix.OrganizationKey, platform.Matrix.Inherited));
    }

    [Fact]
    public async Task Endpoints_TicketStateEscalateAndOverview_StayInsideTheTenant()
    {
        await using var host = NewHost();
        var mine = await host.AddTicketAsync("Critical", org: "org-a", age: TimeSpan.FromMinutes(16));
        var theirs = await host.AddTicketAsync("Critical", org: "org-b", age: TimeSpan.FromMinutes(16));
        await host.Runner().TickAsync();

        await using var db = host.Db("org-a");
        var caller = Controller(host, db, TestSupport.Caller("org-a", "tech", HeimdallRoles.Technician), "org-a");
        var state = Assert.IsType<TicketEscalationState>(Assert.IsType<OkObjectResult>((await caller.TicketState(mine.Id, default)).Result).Value);
        Assert.Equal((1, "Shift lead", 2), (state.Level, state.LevelName, state.NextLevel));
        Assert.Equal(mine.CreatedAt.AddMinutes(30), state.NextDueAt);
        Assert.IsType<NotFoundObjectResult>((await caller.TicketState(theirs.Id, default)).Result);
        Assert.IsType<NotFoundObjectResult>((await caller.Escalate(theirs.Id, new EscalateToLevelRequest { Level = 3 }, default)).Result);
        Assert.IsType<BadRequestObjectResult>((await caller.Escalate(mine.Id, new EscalateToLevelRequest { Handover = "Yell" }, default)).Result);

        var raised = Assert.IsType<TicketEscalationState>(Assert.IsType<OkObjectResult>((await caller.Escalate(mine.Id,
            new EscalateToLevelRequest { Level = 4, Reason = "press line down", Target = new EscalationTargetOverride { Kind = "External", Value = "Schuler OEM hotline" } }, default)).Result).Value);
        Assert.Equal((4, "Schuler OEM hotline", "Manual"), (raised.Level, raised.Target, raised.Source));
        Assert.Equal("tech", raised.EscalatedBy);

        var overview = Assert.IsType<EscalationOverview>(Assert.IsType<OkObjectResult>((await caller.Overview(7, null, default)).Result).Value);
        Assert.Equal(new[] { mine.Id }, overview.Active.Select(a => a.TicketId));
        Assert.Equal(new[] { 0, 0, 0, 1 }, overview.Levels.Select(l => l.Active));
        Assert.Equal((1, 0, 1), (overview.Kpis.ActiveTotal, overview.Kpis.ActiveAutomatic, overview.Kpis.ActiveManual));
        Assert.Equal(7, overview.Timeline.Count);
        Assert.Equal(new[] { 1, 0, 0, 1 }, overview.Timeline.Last().PerLevel); // org-b's escalation is not counted

        host.Clock.Advance(TimeSpan.FromMinutes(20));
        Assert.IsType<OkObjectResult>((await caller.Deescalate(mine.Id, new DeescalateRequest { Notes = "back up" }, default)).Result);
        var after = Assert.IsType<EscalationOverview>(Assert.IsType<OkObjectResult>((await caller.Overview(7, null, default)).Result).Value);
        Assert.Empty(after.Active);
        Assert.Equal(1, after.Kpis.ClosedInWindow);
        Assert.Equal(20, after.Kpis.MeanMinutesToDeescalate);
    }

    [Fact]
    public async Task Preview_ShowsWhatADraftDoesToAHypotheticalTicket()
    {
        await using var host = NewHost();
        await using var db = host.Db("org-a");
        var caller = Controller(host, db, TestSupport.Caller("org-a", "boss", HeimdallRoles.Manager), "org-a");
        var draft = EscalationMatrixDefaults.Create();
        draft.Row(EscalationRowKeys.LineStop)!.Cells[0].ThresholdMinutes = 0;

        var preview = Assert.IsType<TicketEscalationState>(Assert.IsType<OkObjectResult>((await caller.Preview(
            new EscalationPreviewRequest { Priority = "Low", IsLineStop = true, ElapsedMinutes = 20, Definition = draft }, null, default)).Result).Value);
        Assert.Equal((EscalationRowKeys.LineStop, 2, 3), (preview.RowKey, preview.Level, preview.NextLevel));
        Assert.Equal(new[] { 0, 15, 30, 60 }, preview.Ladder.Select(s => s.ThresholdMinutes));

        draft.Row(EscalationRowKeys.LineStop)!.Cells[1].ThresholdMinutes = 0;
        Assert.IsType<BadRequestObjectResult>((await caller.Preview(new EscalationPreviewRequest { Definition = draft }, null, default)).Result);
    }

    // ---------------------------------------------------------------- Lua

    [Fact]
    public async Task Lua_ReadsTheMatrixAndATicketsEscalation_InMemory()
    {
        var provider = new InMemoryPlantDataProvider();
        var ticket = await provider.CreateTicketAsync(new MaintenanceTicket { Title = "Jam", Priority = "Critical", CreatedAt = DateTimeOffset.UtcNow.AddMinutes(-5) });
        await provider.EscalateTicketAsync(ticket.Id, "operator call", "script");
        var engine = new LuaScriptEngine(provider);

        var result = await engine.ExecuteAsync($@"
            local m = escalation.matrix()
            local e = tickets.escalation('{ticket.Id}')
            return {{ levels = #m.levels, l2 = m.levels[2].name, crit_l1 = m.rows.Critical.cells[1].threshold_minutes,
                      level = e.level, escalated = e.is_escalated, next = e.next.level, history = #e.history,
                      source = e.history[1].source, missing = tickets.escalation('not-a-guid') == nil }}");
        Assert.True(result.Success, result.Error);
        var values = Assert.IsType<Dictionary<string, object?>>(result.ReturnValue);
        Assert.Equal(4.0, Convert.ToDouble(values["levels"]));
        Assert.Equal("Responsible engineer", values["l2"]);
        Assert.Equal(15.0, Convert.ToDouble(values["crit_l1"]));
        Assert.Equal(1.0, Convert.ToDouble(values["level"]));
        Assert.Equal(true, values["escalated"]);
        Assert.Equal(2.0, Convert.ToDouble(values["next"]));
        Assert.Equal(1.0, Convert.ToDouble(values["history"]));
        Assert.Equal("Lua", values["source"]);
        Assert.Equal(true, values["missing"]);
    }

    [Fact]
    public async Task Lua_DatabaseProvider_EscalatesOntoALevel_AndReadsTheOrganizationsMatrix()
    {
        await using var host = NewHost();
        var ticket = await host.AddTicketAsync("High", org: "org-a");
        var custom = EscalationMatrixDefaults.Create();
        custom.Levels[0].Name = "Cell lead";
        await using (var adminDb = host.Db()) await host.Service(adminDb).SaveAsync("org-a", custom, 0, "rename", "m");

        await using var db = host.Db("org-a");
        var provider = new DbPlantDataProvider(db, new MachineGroupRepository(db), new MaintenanceTicketRepository(db), NullLogger<DbPlantDataProvider>.Instance);
        Assert.True(await provider.EscalateTicketAsync(ticket.Id, "vibration trend", "script:watchdog", "DedicatedEngineer"));
        var state = await provider.GetTicketEscalationAsync(ticket.Id);
        Assert.Equal((2, TicketEscalationSources.Lua), (state!.Level, state.Source));
        var matrix = await provider.GetEscalationMatrixAsync();
        Assert.Equal(("Cell lead", 1, false), (matrix.Definition.Levels[0].Name, matrix.Version, matrix.Inherited));
    }

    [Fact]
    public async Task CreateTicket_UsesServerTime_OnlyPlatformAdministratorsBackdate_AndNobodyDatesTheFuture()
    {
        // The SLA and the matrix clocks start at createdAt: a body value let any ticket user start them in the past.
        await using var host = NewHost();
        await using var db = host.Db();
        var repository = new MaintenanceTicketRepository(db);
        MaintenanceTicketController As(System.Security.Claims.ClaimsPrincipal user) =>
            new MaintenanceTicketController(repository, host.Hub, new NoCache(), escalations: host.Service(db)).As(user);
        async Task<MaintenanceTicket> CreateAsync(System.Security.Claims.ClaimsPrincipal user, DateTimeOffset createdAt) =>
            Assert.IsType<MaintenanceTicket>(Assert.IsType<CreatedAtActionResult>((await As(user).CreateTicket(
                new CreateTicketRequest { Title = "Leak", Priority = "Critical", CreatedAt = createdAt })).Result).Value);
        var lastWeek = DateTimeOffset.UtcNow.AddDays(-7);
        var nextWeek = DateTimeOffset.UtcNow.AddDays(7);
        var before = DateTimeOffset.UtcNow.AddSeconds(-1);

        foreach (var role in new[] { HeimdallRoles.Technician, HeimdallRoles.Manager, HeimdallRoles.EngineeringAdmin, HeimdallRoles.PlantDirector })
        {
            var caller = TestSupport.Caller(null, "u-1", role);
            foreach (var requested in new[] { lastWeek, nextWeek })
            {
                var created = await CreateAsync(caller, requested);
                Assert.InRange(created.CreatedAt, before, DateTimeOffset.UtcNow.AddSeconds(1));
                Assert.True(created.SlaDueAt > DateTimeOffset.UtcNow, $"{role}: the SLA counts from now");
            }
        }

        // Imports and migrations run as a platform administrator and keep the original time; the future is refused for them too.
        var imported = await CreateAsync(TestSupport.PlatformAdmin("root"), lastWeek);
        Assert.Equal(lastWeek, imported.CreatedAt);
        Assert.True(imported.SlaDueAt < DateTimeOffset.UtcNow);
        Assert.InRange((await CreateAsync(TestSupport.PlatformAdmin("root"), nextWeek)).CreatedAt, before, DateTimeOffset.UtcNow.AddSeconds(1));
        Assert.InRange((await CreateAsync(TestSupport.PlatformAdmin("root"), default)).CreatedAt, before, DateTimeOffset.UtcNow.AddSeconds(1));
    }

    [Fact]
    public async Task Overview_ForANamedOrganisation_CountsOnlyItsTicketsAndEvents_WhenTheCallerIsUnscoped()
    {
        await using var host = NewHost();
        var a = await host.AddTicketAsync("Critical", org: "org-a", age: TimeSpan.FromMinutes(20));
        var b1 = await host.AddTicketAsync("Critical", org: "org-b", age: TimeSpan.FromMinutes(20));
        var b2 = await host.AddTicketAsync("Critical", org: "org-b", age: TimeSpan.FromMinutes(40));
        await host.Runner().TickAsync();

        await using var db = host.Db(); // unscoped: a platform administrator or the plant director
        var service = host.Service(db);
        var everything = await service.GetOverviewAsync(TicketEscalationService.PlatformKey, 7);
        Assert.Equal(3, everything.Kpis.ActiveTotal);
        Assert.Equal(3, everything.Kpis.ReachedInWindow);

        var onlyA = await service.GetOverviewAsync("org-a", 7);
        Assert.Equal(a.Id, Assert.Single(onlyA.Active).TicketId);
        Assert.Equal(1, onlyA.Kpis.ReachedInWindow);
        Assert.Equal(1, onlyA.Timeline.Sum(d => d.Automatic));

        var onlyB = await service.GetOverviewAsync("org-b", 7);
        Assert.Equal(new[] { b1.Id, b2.Id }.OrderBy(x => x), onlyB.Active.Select(t => t.TicketId).OrderBy(x => x));
        Assert.Equal(2, onlyB.Kpis.ReachedInWindow);
        Assert.False(onlyB.Truncated);
    }

    // ---------------------------------------------------------------- PostgreSQL

    private static (ServiceProvider Provider, TicketEscalationRunner Runner, ManualClock Clock) PostgresRunner(string connectionString, int batchSize = 1000)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(connectionString).UseSnakeCaseNamingConvention());
        var provider = services.BuildServiceProvider();
        var clock = new ManualClock(T0);
        var runner = new TicketEscalationRunner(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new TicketEscalationRunnerOptions { InstanceId = "inst-pg", TickSeconds = 30, BatchSize = batchSize }),
            NullLogger<TicketEscalationRunner>.Instance, null, clock);
        return (provider, runner, clock);
    }

    /// <summary>
    /// The in-memory provider has no unique index, so only PostgreSQL shows the failure this guards against: after a
    /// manual escalation below a level the matrix already announced, every round tried to announce that level again
    /// and was refused by <c>ux_ticket_escalation_events_matrix_level</c>.
    /// </summary>
    [PostgresFact]
    public async Task Postgres_Runner_DoesNotAnnounceALevelTwice_AfterAManualEscalationToALowerLevel()
    {
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("escalation_runner");
        await scratch.CreateAuthTablesAsync(); // matrix targets resolve roles and users
        var (provider, runner, clock) = PostgresRunner(scratch.ConnectionString);
        await using var _ = provider;
        var ticket = new MaintenanceTicket { Title = "Jam", Priority = "Critical", Status = "Open", CreatedAt = T0.AddMinutes(-35) };
        await using (var db = ScratchPostgresDatabase.Context(scratch.ConnectionString))
        {
            db.MaintenanceTickets.Add(ticket);
            await db.SaveChangesAsync();
        }

        Assert.Equal(1, (await runner.TickAsync()).Escalated);                       // L2
        await using (var db = ScratchPostgresDatabase.Context(scratch.ConnectionString))
        {
            await new TicketEscalationService(db, clock).EscalateAsync(ticket.Id, 1, "back to the cell lead", "lead-1");
        }
        for (var i = 0; i < 3; i++)
        {
            var round = await runner.TickAsync();
            Assert.True(round.Leader);
            Assert.Equal(0, round.Escalated);
        }
        clock.Advance(TimeSpan.FromMinutes(30));                                     // L3 becomes due
        Assert.Equal(1, (await runner.TickAsync()).Escalated);

        await using (var db = ScratchPostgresDatabase.Context(scratch.ConnectionString))
        {
            Assert.Equal(3, (await db.MaintenanceTickets.AsNoTracking().SingleAsync(t => t.Id == ticket.Id)).EscalationLevel);
            var events = await db.TicketEscalationEvents.AsNoTracking().Where(e => e.TicketId == ticket.Id).OrderBy(e => e.OccurredAt).ToListAsync();
            Assert.Equal(new[] { (TicketEscalationSources.Matrix, 2), (TicketEscalationSources.Manual, 1), (TicketEscalationSources.Matrix, 3) },
                events.Select(e => (e.Source, e.Level)));
        }
    }

    [PostgresFact]
    public async Task Postgres_Runner_PagesByCreationTimeAndId()
    {
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("escalation_paging");
        await scratch.CreateAuthTablesAsync(); // matrix targets resolve roles and users
        var (provider, runner, _) = PostgresRunner(scratch.ConnectionString, batchSize: 2);
        await using var __ = provider;
        await using (var db = ScratchPostgresDatabase.Context(scratch.ConnectionString))
        {
            // Five tickets, three of them created at the same instant (the keyset needs the id as a tiebreak).
            for (var i = 0; i < 5; i++)
            {
                db.MaintenanceTickets.Add(new MaintenanceTicket { Title = $"t{i}", Priority = "Critical", Status = "Open", CreatedAt = T0.AddMinutes(i < 3 ? -20 : -17 - i) });
            }
            await db.SaveChangesAsync();
        }
        var round = await runner.TickAsync();
        Assert.Equal((5, 5), (round.Evaluated, round.Escalated));
        Assert.Equal(0, (await runner.TickAsync()).Escalated);
    }

    [PostgresFact]
    public async Task Postgres_TheMatrixEventIndexRefusesASecondEventForTheSameLevel()
    {
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("escalation");
        await using var db = ScratchPostgresDatabase.Context(scratch.ConnectionString);
        var ticket = new MaintenanceTicket { Title = "x", Priority = "Critical" };
        db.MaintenanceTickets.Add(ticket);
        await db.SaveChangesAsync();
        TicketEscalationEvent Event(string source) => new() { TicketId = ticket.Id, Level = 2, Source = source, Action = TicketEscalationActions.Escalated };

        db.TicketEscalationEvents.Add(Event(TicketEscalationSources.Matrix));
        db.TicketEscalationEvents.Add(Event(TicketEscalationSources.Manual)); // manual events may repeat a level
        await db.SaveChangesAsync();
        db.TicketEscalationEvents.Add(Event(TicketEscalationSources.Matrix));
        await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
    }
}
