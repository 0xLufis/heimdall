using System.Reflection;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.LuaScheduling;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Core;
using Heimdall.Shared.Lua.Bridge;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Scheduled Lua scripts: occurrence arithmetic (cron in IANA zones across DST, epoch-aligned intervals, windows),
/// the hosted runner (lease against double runs, missed-run policy, timeouts, failure isolation, history retention,
/// SignalR) and the schedule endpoints (validation, tenant scope, authorization).
/// </summary>
public class LuaScheduleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 14, 10, 2, 0, TimeSpan.Zero);
    private static readonly LuaScheduleOptions DefaultOptions = new();

    private static LuaScheduleDefinition Cron(string expression, string zone = "UTC", DateTimeOffset? start = null, DateTimeOffset? end = null) =>
        new(LuaScheduleKind.Cron, expression, null, zone, start, end);

    private static LuaScheduleDefinition Interval(int seconds, DateTimeOffset? start = null, DateTimeOffset? end = null) =>
        new(LuaScheduleKind.Interval, null, seconds, "UTC", start, end);

    private static DateTimeOffset? Next(LuaScheduleDefinition definition, DateTimeOffset after)
    {
        var zone = LuaScheduleCalculator.Validate(definition, DefaultOptions, after, requireUpcoming: false);
        return LuaScheduleCalculator.NextAfter(definition, zone, after);
    }

    // ---------------------------------------------------------------- calculator

    [Fact]
    public void Cron_NextOccurrence_IsStrictlyAfter()
    {
        Assert.Equal(new DateTimeOffset(2026, 11, 14, 10, 5, 0, TimeSpan.Zero), Next(Cron("*/5 * * * *"), T0));
        Assert.Equal(new DateTimeOffset(2026, 11, 14, 10, 10, 0, TimeSpan.Zero), Next(Cron("*/5 * * * *"), T0.AddMinutes(3)));
        Assert.Equal(new DateTimeOffset(2026, 11, 14, 11, 0, 0, TimeSpan.Zero), Next(Cron("@hourly"), T0));
    }

    [Fact]
    public void Cron_FollowsLocalTimeAcrossDaylightSavingChanges()
    {
        // Europe/Berlin springs forward on 2026-03-29 at 02:00 (to 03:00): 02:30 does not exist that day.
        var daily = Cron("30 2 * * *", "Europe/Berlin");
        var runs = LuaScheduleCalculator.Upcoming(daily, LuaScheduleCalculator.Validate(daily, DefaultOptions, T0), new DateTimeOffset(2026, 3, 27, 12, 0, 0, TimeSpan.Zero), 3);
        Assert.Equal(new DateTimeOffset(2026, 3, 28, 1, 30, 0, TimeSpan.Zero), runs[0]); // 02:30 CET
        Assert.Equal(new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero), runs[1]); // skipped hour: first instant after the gap (03:00 CEST)
        Assert.Equal(new DateTimeOffset(2026, 3, 30, 0, 30, 0, TimeSpan.Zero), runs[2]); // 02:30 CEST

        // It falls back on 2026-10-25 at 03:00 (to 02:00): 02:30 happens twice, the script runs once.
        var autumn = LuaScheduleCalculator.Upcoming(daily, LuaScheduleCalculator.Validate(daily, DefaultOptions, T0), new DateTimeOffset(2026, 10, 24, 12, 0, 0, TimeSpan.Zero), 3);
        Assert.Equal(new DateTimeOffset(2026, 10, 25, 0, 30, 0, TimeSpan.Zero), autumn[0]);
        Assert.Equal(new DateTimeOffset(2026, 10, 26, 1, 30, 0, TimeSpan.Zero), autumn[1]);
    }

    [Fact]
    public void Cron_IsEvaluatedInTheScheduleTimeZone()
    {
        // Mondays 09:00 in New York: 13:00Z in summer (EDT), 14:00Z in winter (EST).
        var weekly = Cron("0 9 * * 1", "America/New_York");
        Assert.Equal(new DateTimeOffset(2026, 7, 6, 13, 0, 0, TimeSpan.Zero), Next(weekly, new DateTimeOffset(2026, 7, 1, 0, 0, 0, TimeSpan.Zero)));
        Assert.Equal(new DateTimeOffset(2026, 11, 16, 14, 0, 0, TimeSpan.Zero), Next(weekly, T0));
        // The same expression in Tokyo (no DST).
        Assert.Equal(new DateTimeOffset(2026, 11, 16, 0, 0, 0, TimeSpan.Zero), Next(Cron("0 9 * * 1", "Asia/Tokyo"), T0));
    }

    [Fact]
    public void Interval_IsAlignedToTheEpochOrTheWindowStart()
    {
        Assert.Equal(new DateTimeOffset(2026, 11, 14, 10, 15, 0, TimeSpan.Zero), Next(Interval(900), T0.AddMinutes(5)));
        Assert.Equal(new DateTimeOffset(2026, 11, 14, 10, 30, 0, TimeSpan.Zero), Next(Interval(900), new DateTimeOffset(2026, 11, 14, 10, 15, 0, TimeSpan.Zero)));

        var start = new DateTimeOffset(2026, 11, 14, 10, 3, 0, TimeSpan.Zero);
        Assert.Equal(start, Next(Interval(900, start), T0));                                // before the window: its start
        Assert.Equal(start.AddMinutes(15), Next(Interval(900, start), start));               // strictly after
        Assert.Equal(start.AddMinutes(30), Next(Interval(900, start), start.AddMinutes(20)));
        // Intervals are absolute: a DST change does not shift them.
        Assert.Equal(TimeSpan.FromHours(1), (Next(Interval(3600), new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero)) - new DateTimeOffset(2026, 3, 29, 1, 0, 0, TimeSpan.Zero))!.Value);
    }

    [Fact]
    public void Window_BoundsOccurrences()
    {
        var start = new DateTimeOffset(2026, 11, 20, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal(start, Next(Cron("0 0 * * *", start: start), T0)); // the start itself counts
        var end = new DateTimeOffset(2026, 11, 14, 10, 4, 0, TimeSpan.Zero);
        Assert.Null(Next(Cron("*/5 * * * *", end: end), T0));
        Assert.Equal(3, LuaScheduleCalculator.CountBetween(Cron("*/5 * * * *"), TimeZoneInfo.Utc, T0, T0.AddMinutes(15)));
    }

    [Theory]
    [InlineData("* * * * * *", "5 fields")]
    [InlineData("61 * * * *", "Invalid cron expression")]
    [InlineData("", "required")]
    public void Validation_RefusesBadCron(string expression, string reason)
    {
        var ex = Assert.Throws<LuaScheduleValidationException>(() => LuaScheduleCalculator.Validate(Cron(expression), DefaultOptions, T0));
        Assert.Contains(reason, ex.Message);
    }

    [Fact]
    public void Validation_RefusesBadZonesIntervalsAndWindows()
    {
        Assert.Contains("Unknown time zone", Assert.Throws<LuaScheduleValidationException>(() => LuaScheduleCalculator.Validate(Cron("0 * * * *", "Mars/Olympus"), DefaultOptions, T0)).Message);
        Assert.Contains("at least 60", Assert.Throws<LuaScheduleValidationException>(() => LuaScheduleCalculator.Validate(Interval(30), DefaultOptions, T0)).Message);
        Assert.Contains("after its start", Assert.Throws<LuaScheduleValidationException>(() => LuaScheduleCalculator.Validate(Cron("0 * * * *", start: T0, end: T0), DefaultOptions, T0)).Message);
        Assert.Contains("never runs again", Assert.Throws<LuaScheduleValidationException>(() => LuaScheduleCalculator.Validate(Cron("0 * * * *", end: T0.AddMinutes(-1)), DefaultOptions, T0)).Message);
    }

    // ---------------------------------------------------------------- runner

    private sealed class FakeOwnerRunner : ILuaScriptOwnerRunner
    {
        private int _calls;
        public int Calls => Volatile.Read(ref _calls);
        public TaskCompletionSource? Gate { get; set; }
        public List<Dictionary<string, object?>?> Contexts { get; } = new();

        public List<Heimdall.Backend.Api.Services.LuaAccess.LuaRunOptions?> Runs { get; } = new();

        public async Task<LuaOwnerRunResult?> RunInOwnerScopeAsync(Guid scriptId, Dictionary<string, object?>? context, TimeSpan maxExecutionTime,
            CancellationToken cancellationToken = default, Heimdall.Backend.Api.Services.LuaAccess.LuaRunOptions? run = null)
        {
            Interlocked.Increment(ref _calls);
            lock (Contexts) { Contexts.Add(context); Runs.Add(run); }
            if (Gate != null) await Gate.Task;
            return new LuaOwnerRunResult(new LuaScriptRecord { Id = scriptId, Name = "fake" },
                new LuaExecutionResult { Success = true, Output = "ok" }, 2, false);
        }

        public Task<IReadOnlyList<LuaExecutionResult>> EvaluateSlaPreventiveRulesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<LuaExecutionResult>>(Array.Empty<LuaExecutionResult>());
    }

    private sealed class Host : IAsyncDisposable
    {
        public required ServiceProvider Provider { get; init; }
        public required string DbName { get; init; }
        public required ManualClock Clock { get; init; }
        public required ILuaScriptOwnerRunner Lua { get; init; }
        public TestHubContext Hub { get; } = new();

        public AppDbContext Db(string? tenant = null) =>
            new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(DbName).Options) { CurrentOrganizationId = tenant };

        public LuaScheduleRunner Runner(LuaScheduleOptions? options = null, string? instance = null)
        {
            var o = options ?? new LuaScheduleOptions();
            o.InstanceId = instance ?? o.InstanceId ?? "test-instance";
            return new LuaScheduleRunner(Provider.GetRequiredService<IServiceScopeFactory>(), Lua, Options.Create(o),
                NullLogger<LuaScheduleRunner>.Instance, Hub, Clock);
        }

        public LuaScheduleService Service(AppDbContext db, LuaScheduleRunner? runner = null) =>
            new(db, runner ?? Runner(), Options.Create(new LuaScheduleOptions()), Clock);

        public async Task<LuaScriptRecord> AddScriptAsync(string code = "print('hi') return 1", string? org = "org-a",
            LuaScriptTriggerType trigger = LuaScriptTriggerType.Scheduled, bool active = true, string name = "job")
        {
            var script = new LuaScriptRecord { Name = name, Code = code, TriggerType = trigger, IsActive = active, OrganizationId = org };
            await using var db = Db();
            db.LuaScripts.Add(script);
            await db.SaveChangesAsync();
            return script;
        }

        public async Task<LuaScriptSchedule> AddScheduleAsync(Guid scriptId, DateTimeOffset nextRunAt, string cron = "*/5 * * * *",
            LuaMissedRunPolicy policy = LuaMissedRunPolicy.Skip, int timeout = 30, bool enabled = true, string? org = "org-a")
        {
            var schedule = new LuaScriptSchedule
            {
                ScriptId = scriptId,
                OrganizationId = org,
                Kind = LuaScheduleKind.Cron,
                CronExpression = cron,
                TimeZoneId = "UTC",
                NextRunAt = nextRunAt,
                MissedRunPolicy = policy,
                TimeoutSeconds = timeout,
                Enabled = enabled,
                TargetStationIds = new List<string> { "st-1" }
            };
            await using var db = Db();
            db.LuaScriptSchedules.Add(schedule);
            await db.SaveChangesAsync();
            return schedule;
        }

        public async Task<List<LuaScriptRun>> RunsAsync(Guid scriptId)
        {
            await using var db = Db();
            return await db.LuaScriptRuns.Where(r => r.ScriptId == scriptId).OrderBy(r => r.StartedAt).ToListAsync();
        }

        public async Task<LuaScriptSchedule> ScheduleAsync(Guid scriptId)
        {
            await using var db = Db();
            return await db.LuaScriptSchedules.SingleAsync(s => s.ScriptId == scriptId);
        }

        public ValueTask DisposeAsync() => Provider.DisposeAsync();
    }

    /// <summary>A host over a fresh in-memory database; <paramref name="realLua"/> runs scripts in the real sandbox.</summary>
    private static Host NewHost(bool realLua = false)
    {
        var dbName = $"lua-schedule-{Guid.NewGuid():N}";
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseInMemoryDatabase(dbName));
        services.AddScoped<IMachineGroupRepository>(sp => new MachineGroupRepository(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<IMaintenanceTicketRepository>(sp => new MaintenanceTicketRepository(sp.GetRequiredService<AppDbContext>()));
        services.AddScoped<ILuaPlantDataProvider, DbPlantDataProvider>();
        var provider = services.BuildServiceProvider();
        ILuaScriptOwnerRunner lua = realLua
            ? new LuaAutomationService(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<LuaAutomationService>.Instance)
            : new FakeOwnerRunner();
        return new Host { Provider = provider, DbName = dbName, Clock = new ManualClock(T0), Lua = lua };
    }

    // ---------------------------------------------------------------- SLA preventive check (defect 2 of the Lua reference)

    private static async Task<DateTimeOffset?> LastRunAsync(Host host, Guid scriptId)
    {
        await using var db = host.Db();
        return (await db.LuaScripts.AsNoTracking().SingleAsync(s => s.Id == scriptId)).LastExecutedAt;
    }

    [Fact]
    public async Task SlaPreventiveCheckScripts_RunPeriodically_OncePerIntervalAcrossInstances()
    {
        await using var host = NewHost(realLua: true);
        var script = await host.AddScriptAsync("print('sla scan') return 1", org: null, trigger: LuaScriptTriggerType.SlaPreventiveCheck, name: "sla");
        var options = new LuaScheduleOptions { SlaCheckIntervalSeconds = 300 };
        var a = host.Runner(options, "instance-a");
        var b = host.Runner(new LuaScheduleOptions { SlaCheckIntervalSeconds = 300 }, "instance-b");

        await a.TickAsync(waitForRuns: true);
        var first = await LastRunAsync(host, script.Id);
        Assert.NotNull(first);

        // The same interval: neither instance runs it again.
        await a.TickAsync(waitForRuns: true);
        await b.TickAsync(waitForRuns: true);
        Assert.Equal(first, await LastRunAsync(host, script.Id));
        Assert.False(await b.TryClaimSlaCheckAsync(host.Clock.GetUtcNow(), TimeSpan.FromMinutes(5), default));

        // The next interval: exactly one claim wins.
        host.Clock.Advance(TimeSpan.FromMinutes(5));
        Assert.True(await b.TryClaimSlaCheckAsync(host.Clock.GetUtcNow(), TimeSpan.FromMinutes(5), default));
        Assert.False(await a.TryClaimSlaCheckAsync(host.Clock.GetUtcNow(), TimeSpan.FromMinutes(5), default));
    }

    [PostgresFact]
    public async Task Postgres_SlaPreventiveCheckClaim_IsWonByExactlyOneInstance()
    {
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("lua_sla_claim");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(scratch.ConnectionString).UseSnakeCaseNamingConvention());
        await using var provider = services.BuildServiceProvider();
        LuaScheduleRunner Runner(string instance) => new(provider.GetRequiredService<IServiceScopeFactory>(), new FakeOwnerRunner(),
            Options.Create(new LuaScheduleOptions { InstanceId = instance }), NullLogger<LuaScheduleRunner>.Instance, clock: new ManualClock(T0));
        var runners = Enumerable.Range(0, 4).Select(i => Runner($"instance-{i}")).ToList();
        var interval = TimeSpan.FromMinutes(5);

        // First interval (the row is inserted), the same interval again, the next interval (the row is updated).
        foreach (var (now, winners) in new[] { (T0, 1), (T0.AddMinutes(1), 0), (T0.AddMinutes(5), 1) })
        {
            var claims = await Task.WhenAll(runners.Select(r => r.TryClaimSlaCheckAsync(now, interval, default)));
            Assert.Equal(winners, claims.Count(c => c));
        }
    }

    [Fact]
    public async Task SlaPreventiveCheck_IntervalZero_SwitchesThePeriodicRunOff()
    {
        await using var host = NewHost(realLua: true);
        var script = await host.AddScriptAsync("return 1", org: null, trigger: LuaScriptTriggerType.SlaPreventiveCheck, name: "sla");
        await host.Runner(new LuaScheduleOptions { SlaCheckIntervalSeconds = 0 }).TickAsync(waitForRuns: true);
        Assert.Null(await LastRunAsync(host, script.Id));
    }

    [Fact]
    public async Task DueSchedule_RunsOnce_AdvancesAndRecordsTheRun_AndAnnouncesIt()
    {
        await using var host = NewHost(realLua: true);
        var script = await host.AddScriptAsync("print('tick ' .. context_target_station_ids[1]) return context_run_trigger");
        await host.AddScheduleAsync(script.Id, T0.AddMinutes(-1));
        var runner = host.Runner();

        Assert.Equal(1, await runner.TickAsync(waitForRuns: true));
        Assert.Equal(0, await runner.TickAsync(waitForRuns: true)); // not due again until 10:05

        var run = Assert.Single(await host.RunsAsync(script.Id));
        Assert.Equal(LuaScriptRunStatus.Succeeded, run.Status);
        Assert.Equal(LuaScriptRunTrigger.Schedule, run.Trigger);
        Assert.Equal(T0.AddMinutes(-1), run.ScheduledFor);
        Assert.Equal("tick st-1", run.Output);
        Assert.Equal("org-a", run.OrganizationId);

        var schedule = await host.ScheduleAsync(script.Id);
        Assert.Equal(new DateTimeOffset(2026, 11, 14, 10, 5, 0, TimeSpan.Zero), schedule.NextRunAt);
        Assert.Null(schedule.LeaseOwner);
        Assert.Equal(LuaScriptRunStatus.Succeeded, schedule.LastRunStatus);

        var announced = Assert.Single(host.Hub.TestClients.TestClient.LuaRuns);
        Assert.Equal(run.Id, announced.Id);
        // Run results go to the RemoteExecution holders of the organisation, the REST audience (security review r10 C-3).
        Assert.Contains("Groups:org-remote-execution:org-a,platform-admins", host.Hub.TestClients.Audiences);

        host.Clock.Advance(TimeSpan.FromMinutes(3)); // 10:05
        Assert.Equal(1, await runner.TickAsync(waitForRuns: true));
        Assert.Equal(2, (await host.RunsAsync(script.Id)).Count);
    }

    [Fact]
    public async Task Lease_TwoRunnersNeverRunTheSameOccurrenceTwice()
    {
        await using var host = NewHost();
        var fake = (FakeOwnerRunner)host.Lua;
        var scripts = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            var script = await host.AddScriptAsync(name: $"job{i}");
            await host.AddScheduleAsync(script.Id, T0.AddSeconds(-10));
            scripts.Add(script.Id);
        }
        var a = host.Runner(instance: "instance-a");
        var b = host.Runner(instance: "instance-b");

        // Both instances race for the same due schedules, several rounds at once.
        var ticks = Enumerable.Range(0, 8).Select(i => (i % 2 == 0 ? a : b).TickAsync(waitForRuns: true)).ToArray();
        var claims = await Task.WhenAll(ticks);

        Assert.Equal(5, claims.Sum());
        Assert.Equal(5, fake.Calls);
        foreach (var id in scripts) Assert.Single(await host.RunsAsync(id));
    }

    [Fact]
    public async Task Lease_ARunningScriptIsNotStartedAgain_ByAnotherInstanceOrRunNow()
    {
        await using var host = NewHost();
        var fake = (FakeOwnerRunner)host.Lua;
        fake.Gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var script = await host.AddScriptAsync();
        await host.AddScheduleAsync(script.Id, T0.AddSeconds(-5), timeout: 300);
        var a = host.Runner(instance: "instance-a");
        var b = host.Runner(instance: "instance-b");

        var running = a.TickAsync(waitForRuns: true);
        while (fake.Calls == 0) await Task.Delay(10);

        // The next occurrence comes due while the first run still holds the lease.
        host.Clock.Advance(TimeSpan.FromMinutes(3)); // 10:05
        Assert.Equal(0, await b.TickAsync(waitForRuns: true));
        await Assert.ThrowsAsync<LuaScheduleConflictException>(() => b.RunNowAsync(script.Id, "someone"));
        Assert.True((await host.ScheduleAsync(script.Id)).LeaseOwner == "instance-a");

        fake.Gate.SetResult();
        Assert.Equal(1, await running);
        Assert.Null((await host.ScheduleAsync(script.Id)).LeaseOwner);
        Assert.Equal(1, await b.TickAsync(waitForRuns: true)); // the 10:05 occurrence, now that the lease is free
        Assert.Equal(2, fake.Calls);
    }

    [Fact]
    public async Task Lease_OfACrashedInstanceLapses()
    {
        await using var host = NewHost();
        var script = await host.AddScriptAsync();
        var schedule = await host.AddScheduleAsync(script.Id, T0.AddSeconds(-5));
        await using (var db = host.Db())
        {
            var row = await db.LuaScriptSchedules.SingleAsync();
            row.LeaseOwner = "dead-instance";
            row.LeaseExpiresAt = T0.AddSeconds(30);
            await db.SaveChangesAsync();
        }
        var runner = host.Runner();
        Assert.Equal(0, await runner.TickAsync(waitForRuns: true));
        host.Clock.Advance(TimeSpan.FromSeconds(31));
        Assert.Equal(1, await runner.TickAsync(waitForRuns: true));
    }

    [Fact]
    public async Task MissedRuns_SkipPolicy_RecordsOneSkippedRunWithoutExecuting()
    {
        await using var host = NewHost();
        var fake = (FakeOwnerRunner)host.Lua;
        var script = await host.AddScriptAsync();
        await host.AddScheduleAsync(script.Id, T0.AddHours(-1), policy: LuaMissedRunPolicy.Skip); // 09:02 .. 10:02: 12 occurrences missed
        var runner = host.Runner();

        Assert.Equal(1, await runner.TickAsync(waitForRuns: true));
        Assert.Equal(0, fake.Calls);
        var run = Assert.Single(await host.RunsAsync(script.Id));
        Assert.Equal(LuaScriptRunStatus.Skipped, run.Status);
        Assert.Contains("12 occurrence(s)", run.Output);
        var schedule = await host.ScheduleAsync(script.Id);
        Assert.Equal(new DateTimeOffset(2026, 11, 14, 10, 5, 0, TimeSpan.Zero), schedule.NextRunAt);
        Assert.Equal(LuaScriptRunStatus.Skipped, schedule.LastRunStatus);
    }

    [Fact]
    public async Task MissedRuns_RunOncePolicy_CatchesUpOnce()
    {
        await using var host = NewHost();
        var fake = (FakeOwnerRunner)host.Lua;
        var script = await host.AddScriptAsync();
        await host.AddScheduleAsync(script.Id, T0.AddHours(-3), policy: LuaMissedRunPolicy.RunOnce);
        var runner = host.Runner();

        Assert.Equal(1, await runner.TickAsync(waitForRuns: true));
        Assert.Equal(0, await runner.TickAsync(waitForRuns: true));
        Assert.Equal(1, fake.Calls);
        var run = Assert.Single(await host.RunsAsync(script.Id));
        Assert.Equal(LuaScriptRunTrigger.CatchUp, run.Trigger);
        Assert.Equal(LuaScriptRunStatus.Succeeded, run.Status);
        Assert.Equal(2, run.WritesApplied);
    }

    [Fact]
    public async Task OnlyEnabledSchedulesOfActiveScheduledScriptsRun()
    {
        await using var host = NewHost();
        var fake = (FakeOwnerRunner)host.Lua;
        var paused = await host.AddScriptAsync(name: "paused");
        await host.AddScheduleAsync(paused.Id, T0.AddSeconds(-5), enabled: false);
        var inactive = await host.AddScriptAsync(name: "inactive", active: false);
        await host.AddScheduleAsync(inactive.Id, T0.AddSeconds(-5));
        var manual = await host.AddScriptAsync(name: "manual", trigger: LuaScriptTriggerType.Manual);
        await host.AddScheduleAsync(manual.Id, T0.AddSeconds(-5));

        Assert.Equal(0, await host.Runner().TickAsync(waitForRuns: true));
        Assert.Equal(0, fake.Calls);
    }

    [Fact]
    public async Task Timeout_IsRecordedAsTimedOut_AndFailuresStayIsolated()
    {
        await using var host = NewHost(realLua: true);
        var spin = await host.AddScriptAsync("while true do end", name: "spin");
        await host.AddScheduleAsync(spin.Id, T0.AddSeconds(-5), timeout: 1);
        var broken = await host.AddScriptAsync("error('boom')", name: "broken");
        await host.AddScheduleAsync(broken.Id, T0.AddSeconds(-5));
        var good = await host.AddScriptAsync("print('fine')", name: "good");
        await host.AddScheduleAsync(good.Id, T0.AddSeconds(-5));

        Assert.Equal(3, await host.Runner().TickAsync(waitForRuns: true));

        var spun = Assert.Single(await host.RunsAsync(spin.Id));
        Assert.Equal(LuaScriptRunStatus.TimedOut, spun.Status);
        Assert.Contains("timed out", spun.Error);
        Assert.True(spun.DurationMs < 10_000);
        var failed = Assert.Single(await host.RunsAsync(broken.Id));
        Assert.Equal(LuaScriptRunStatus.Failed, failed.Status);
        Assert.Contains("boom", failed.Error);
        Assert.Equal(LuaScriptRunStatus.Succeeded, Assert.Single(await host.RunsAsync(good.Id)).Status);
    }

    [Fact]
    public async Task RealRun_CountsAppliedWrites_InTheOwnersScope()
    {
        await using var host = NewHost(realLua: true);
        var own = new Machine { Id = Guid.NewGuid(), Name = "A", OrganizationId = "org-a", Status = "running" };
        var foreign = new Machine { Id = Guid.NewGuid(), Name = "B", OrganizationId = "org-b", Status = "running" };
        await using (var db = host.Db())
        {
            db.Machines.AddRange(own, foreign);
            await db.SaveChangesAsync();
        }
        var script = await host.AddScriptAsync($"machines.update_status('{own.Id}', 'maintenance', 'scheduled') machines.update_status('{foreign.Id}', 'stopped', 'x')");
        await host.AddScheduleAsync(script.Id, T0.AddSeconds(-5));

        await host.Runner().TickAsync(waitForRuns: true);

        var run = Assert.Single(await host.RunsAsync(script.Id));
        Assert.Equal(1, run.WritesApplied); // the other organisation's machine is out of the owner scope
        await using var check = host.Db();
        Assert.Equal("running", (await check.Machines.SingleAsync(m => m.Id == foreign.Id)).Status);
    }

    [Fact]
    public async Task Retention_KeepsTheNewestRunsPerScript_AndDropsOldOnes()
    {
        await using var host = NewHost();
        var script = await host.AddScriptAsync();
        var runner = host.Runner(new LuaScheduleOptions { MaxRunsPerScript = 3, RunRetentionDays = 30 });
        for (var i = 0; i < 5; i++)
        {
            await runner.RunNowAsync(script.Id, "u");
            host.Clock.Advance(TimeSpan.FromSeconds(1));
        }
        Assert.Equal(3, (await host.RunsAsync(script.Id)).Count);

        var other = await host.AddScriptAsync(name: "other");
        await using (var db = host.Db())
        {
            db.LuaScriptRuns.Add(new LuaScriptRun { ScriptId = other.Id, StartedAt = T0.AddDays(-40), Status = LuaScriptRunStatus.Succeeded });
            db.LuaScriptRuns.Add(new LuaScriptRun { ScriptId = other.Id, StartedAt = T0.AddDays(-1), Status = LuaScriptRunStatus.Running });
            await db.SaveChangesAsync();
        }
        await runner.SweepRetentionAsync(host.Clock.GetUtcNow(), default, force: true);
        var left = Assert.Single(await host.RunsAsync(other.Id));
        Assert.Equal(LuaScriptRunStatus.Failed, left.Status); // abandoned by a stopped instance
    }

    // ---------------------------------------------------------------- endpoints

    private static LuaScheduleController Controller(Host host, AppDbContext db, string? org, string role = HeimdallRoles.EngineeringAdmin) =>
        new LuaScheduleController(host.Service(db)).As(TestSupport.Caller(org, "u", role));

    [Fact]
    public async Task Preview_ReturnsNextRuns_Or400WithTheReason()
    {
        await using var host = NewHost();
        await using var db = host.Db();
        var controller = Controller(host, db, null);

        var ok = Assert.IsType<OkObjectResult>(await controller.Preview(new LuaSchedulePreviewRequestDto { CronExpression = "0 3 * * *", TimeZone = "Europe/Budapest" }));
        var preview = Assert.IsType<LuaSchedulePreviewDto>(ok.Value);
        Assert.Equal(5, preview.NextRuns.Count);
        Assert.Equal(new DateTimeOffset(2026, 11, 15, 2, 0, 0, TimeSpan.Zero), preview.NextRuns[0]);

        var bad = Assert.IsType<BadRequestObjectResult>(await controller.Preview(new LuaSchedulePreviewRequestDto { CronExpression = "every day" }));
        Assert.Contains("5 fields", ((Heimdall.Contracts.Errors.ApiError)bad.Value!).Message);
        Assert.IsType<BadRequestObjectResult>(await controller.Preview(new LuaSchedulePreviewRequestDto { Kind = LuaScheduleKind.Interval, IntervalSeconds = 5 }));
        Assert.IsType<BadRequestObjectResult>(await controller.Preview(new LuaSchedulePreviewRequestDto { CronExpression = "* * * * *", Count = 50 }));
    }

    [Fact]
    public async Task PutSchedule_ValidatesAndComputesTheNextRun_AndPauseResume()
    {
        await using var host = NewHost();
        var script = await host.AddScriptAsync();
        await using var db = host.Db("org-a");
        var controller = Controller(host, db, "org-a");

        var empty = Assert.IsType<LuaScheduleDto>(Assert.IsType<OkObjectResult>(await controller.GetSchedule(script.Id, default)).Value);
        Assert.False(empty.Configured);
        Assert.Equal("UTC", empty.TimeZone);

        Assert.IsType<BadRequestObjectResult>(await controller.PutSchedule(script.Id, new UpsertLuaScheduleRequestDto { CronExpression = "*/5 * * * *", TimeZone = "Nowhere/City" }, default));
        Assert.IsType<BadRequestObjectResult>(await controller.PutSchedule(script.Id, new UpsertLuaScheduleRequestDto { CronExpression = "*/5 * * * *", TimeoutSeconds = 100_000 }, default));

        var saved = Assert.IsType<LuaScheduleDto>(Assert.IsType<OkObjectResult>(await controller.PutSchedule(script.Id,
            new UpsertLuaScheduleRequestDto { CronExpression = "*/5 * * * *", TargetStationIds = new() { "a", "a", " b " } }, default)).Value);
        Assert.True(saved.Configured);
        Assert.Equal(new DateTimeOffset(2026, 11, 14, 10, 5, 0, TimeSpan.Zero), saved.NextRunAt);
        Assert.Equal(new[] { "a", "b" }, saved.TargetStationIds);
        Assert.Equal("org-a", (await host.ScheduleAsync(script.Id)).OrganizationId);

        var paused = Assert.IsType<LuaScheduleDto>(Assert.IsType<OkObjectResult>(await controller.Pause(script.Id, default)).Value);
        Assert.False(paused.Enabled);
        host.Clock.Advance(TimeSpan.FromHours(2));
        var resumed = Assert.IsType<LuaScheduleDto>(Assert.IsType<OkObjectResult>(await controller.Resume(script.Id, default)).Value);
        Assert.True(resumed.Enabled);
        Assert.Equal(new DateTimeOffset(2026, 11, 14, 12, 5, 0, TimeSpan.Zero), resumed.NextRunAt); // from now, no catch-up

        var overview = Assert.IsAssignableFrom<IReadOnlyList<LuaScheduleDto>>(Assert.IsType<OkObjectResult>(await controller.ListSchedules(default)).Value);
        Assert.Equal(script.Id, Assert.Single(overview).ScriptId);

        Assert.IsType<NoContentResult>(await controller.DeleteSchedule(script.Id, default));
        Assert.False(Assert.IsType<LuaScheduleDto>(Assert.IsType<OkObjectResult>(await controller.GetSchedule(script.Id, default)).Value).Configured);
    }

    [Fact]
    public async Task ScheduleWithoutAZone_UsesTheOrganisationsTimeZone_AnExplicitZoneWins()
    {
        await using var host = NewHost();
        var script = await host.AddScriptAsync();
        var global = await host.AddScriptAsync(org: null, name: "global job");
        await using (var seed = host.Db())
        {
            seed.OrganizationSettings.Add(new OrganizationSettings { OrganizationId = "org-a", TimeZone = "Europe/Budapest" });
            await seed.SaveChangesAsync();
        }
        await using var db = host.Db("org-a");
        var controller = Controller(host, db, "org-a");

        // Not configured yet: the organisation's zone is what a save without a zone will use.
        var empty = Assert.IsType<LuaScheduleDto>(Assert.IsType<OkObjectResult>(await controller.GetSchedule(script.Id, default)).Value);
        Assert.Equal("Europe/Budapest", empty.TimeZone);
        Assert.Equal("Europe/Budapest", empty.DefaultTimeZone);

        // 03:00 in Budapest (UTC+1 in November) is 02:00 UTC; T0 is 10:02 UTC on the 14th.
        var saved = Assert.IsType<LuaScheduleDto>(Assert.IsType<OkObjectResult>(await controller.PutSchedule(script.Id,
            new UpsertLuaScheduleRequestDto { CronExpression = "0 3 * * *" }, default)).Value);
        Assert.Equal("Europe/Budapest", saved.TimeZone);
        Assert.Equal(new DateTimeOffset(2026, 11, 15, 2, 0, 0, TimeSpan.Zero), saved.NextRunAt);
        Assert.Equal("Europe/Budapest", (await host.ScheduleAsync(script.Id)).TimeZoneId);

        var preview = Assert.IsType<LuaSchedulePreviewDto>(Assert.IsType<OkObjectResult>(await controller.Preview(new LuaSchedulePreviewRequestDto { CronExpression = "0 3 * * *" })).Value);
        Assert.Equal("Europe/Budapest", preview.TimeZone);
        Assert.Equal(new DateTimeOffset(2026, 11, 15, 2, 0, 0, TimeSpan.Zero), preview.NextRuns[0]);

        var explicitZone = Assert.IsType<LuaScheduleDto>(Assert.IsType<OkObjectResult>(await controller.PutSchedule(script.Id,
            new UpsertLuaScheduleRequestDto { CronExpression = "0 3 * * *", TimeZone = "UTC" }, default)).Value);
        Assert.Equal("UTC", explicitZone.TimeZone);
        Assert.Equal(new DateTimeOffset(2026, 11, 15, 3, 0, 0, TimeSpan.Zero), explicitZone.NextRunAt);

        // A script without an organisation keeps the configured default (UTC).
        await using var platformDb = host.Db();
        var platform = Controller(host, platformDb, null, HeimdallRoles.SystemAdmin);
        var globalSaved = Assert.IsType<LuaScheduleDto>(Assert.IsType<OkObjectResult>(await platform.PutSchedule(global.Id,
            new UpsertLuaScheduleRequestDto { CronExpression = "0 3 * * *" }, default)).Value);
        Assert.Equal("UTC", globalSaved.TimeZone);
    }

    [Fact]
    public async Task ScheduledRuns_ExecuteAsTheSchedulesLastEditor_ConfinedToItsTargets()
    {
        await using var host = NewHost();
        var script = await host.AddScriptAsync();
        await using (var seed = host.Db())
        {
            seed.AuthUsers.Add(new AuthUser { Id = "u-planner", Name = "Pia Planner", Email = "pia@factory.test", Role = HeimdallRoles.EngineeringAdmin });
            await seed.SaveChangesAsync();
        }
        await using var db = host.Db("org-a");
        var service = host.Service(db);

        // An editor without an account (the development fallback principal) does not become the run-as user.
        var anonymous = await service.UpsertAsync(script.Id, new UpsertLuaScheduleRequestDto { CronExpression = "*/5 * * * *" }, "dev", default, "no-such-user");
        Assert.Null(anonymous!.RunAsUserId);
        var saved = await service.UpsertAsync(script.Id, new UpsertLuaScheduleRequestDto { CronExpression = "*/5 * * * *", TargetStationIds = new() { "st-1" }, TargetMachineGroupIds = new() { "grp-1" } }, "Pia", default, "u-planner");
        Assert.Equal(("u-planner", "Pia Planner"), (saved!.RunAsUserId, saved.RunAsUserName));

        host.Clock.Advance(TimeSpan.FromMinutes(3)); // 10:05, the next occurrence
        Assert.Equal(1, await host.Runner().TickAsync(waitForRuns: true));
        var fake = (FakeOwnerRunner)host.Lua;
        var run = Assert.Single(fake.Runs);
        Assert.Equal("u-planner", run!.RunAsUserId);
        Assert.Equal(new[] { "st-1" }, run.TargetStationIds);
        Assert.Equal(new[] { "grp-1" }, run.TargetMachineGroupIds);
    }

    [Fact]
    public async Task TenantScope_HidesOtherOrganisations_AndGlobalSchedulesAreReadOnly()
    {
        await using var host = NewHost();
        var foreign = await host.AddScriptAsync(org: "org-b");
        await host.AddScheduleAsync(foreign.Id, T0.AddMinutes(1), org: "org-b");
        var global = await host.AddScriptAsync(org: null, name: "global");
        await host.AddScheduleAsync(global.Id, T0.AddMinutes(1), org: null);
        await using (var seed = host.Db())
        {
            seed.LuaScriptRuns.Add(new LuaScriptRun { ScriptId = foreign.Id, OrganizationId = "org-b", StartedAt = T0 });
            await seed.SaveChangesAsync();
        }

        await using var db = host.Db("org-a");
        var controller = Controller(host, db, "org-a");
        Assert.IsType<NotFoundObjectResult>(await controller.GetSchedule(foreign.Id, default));
        Assert.IsType<NotFoundObjectResult>(await controller.ListRuns(foreign.Id, default));
        Assert.IsType<NotFoundObjectResult>(await controller.RunNow(foreign.Id, default));
        Assert.IsType<NotFoundObjectResult>(await controller.PutSchedule(foreign.Id, new UpsertLuaScheduleRequestDto { CronExpression = "0 * * * *" }, default));

        Assert.IsType<OkObjectResult>(await controller.GetSchedule(global.Id, default));
        var put = Assert.IsType<ObjectResult>(await controller.PutSchedule(global.Id, new UpsertLuaScheduleRequestDto { CronExpression = "0 * * * *" }, default));
        Assert.Equal(StatusCodes.Status403Forbidden, put.StatusCode);
        Assert.Equal(StatusCodes.Status403Forbidden, Assert.IsType<ObjectResult>(await controller.Pause(global.Id, default)).StatusCode);

        var overview = Assert.IsAssignableFrom<IReadOnlyList<LuaScheduleDto>>(Assert.IsType<OkObjectResult>(await controller.ListSchedules(default)).Value);
        Assert.Equal(new[] { global.Id }, overview.Select(s => s.ScriptId));

        // A platform administrator changes the global schedule.
        await using var platformDb = host.Db();
        Assert.IsType<OkObjectResult>(await Controller(host, platformDb, null, HeimdallRoles.SystemAdmin)
            .PutSchedule(global.Id, new UpsertLuaScheduleRequestDto { CronExpression = "0 * * * *" }, default));
    }

    [Fact]
    public async Task RunNow_RecordsTheRun_AndRunsArePaged()
    {
        await using var host = NewHost();
        var script = await host.AddScriptAsync(trigger: LuaScriptTriggerType.Manual);
        await using var db = host.Db("org-a");
        var controller = Controller(host, db, "org-a");

        for (var i = 0; i < 3; i++)
        {
            var run = Assert.IsType<LuaScriptRunDto>(Assert.IsType<OkObjectResult>(await controller.RunNow(script.Id, default)).Value);
            Assert.Equal(LuaScriptRunTrigger.RunNow, run.Trigger);
            Assert.Equal("u", run.TriggeredBy);
            host.Clock.Advance(TimeSpan.FromSeconds(1));
        }

        var page = Assert.IsType<LuaScriptRunPageDto>(Assert.IsType<OkObjectResult>(await controller.ListRuns(script.Id, default, page: 2, pageSize: 2)).Value);
        Assert.Equal(3, page.Total);
        var oldest = Assert.Single(page.Items);
        Assert.Equal(T0, oldest.StartedAt);
    }

    [Fact]
    public void Endpoints_RequireTheScriptPolicies()
    {
        static string? PolicyOf(string method) =>
            typeof(LuaScheduleController).GetMethod(method)!.GetCustomAttributes<AuthorizeAttribute>().SingleOrDefault()?.Policy;

        foreach (var write in new[] { nameof(LuaScheduleController.PutSchedule), nameof(LuaScheduleController.DeleteSchedule), nameof(LuaScheduleController.Pause), nameof(LuaScheduleController.Resume) })
        {
            Assert.Equal(AuthorizationPolicies.EngineeringAdministration, PolicyOf(write));
        }
        foreach (var read in new[] { nameof(LuaScheduleController.GetSchedule), nameof(LuaScheduleController.ListSchedules), nameof(LuaScheduleController.ListRuns), nameof(LuaScheduleController.Preview), nameof(LuaScheduleController.RunNow) })
        {
            Assert.Equal(AuthorizationPolicies.RemoteExecution, PolicyOf(read));
        }
        Assert.NotNull(typeof(LuaScheduleController).GetCustomAttribute<AuthorizeAttribute>());
    }

    // ---------------------------------------------------------------- PostgreSQL

    [PostgresFact]
    public async Task Postgres_ConcurrentClaimsRunEachOccurrenceOnce()
    {
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("lua_lease");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDbContext<AppDbContext>(o => o.UseNpgsql(scratch.ConnectionString).UseSnakeCaseNamingConvention());
        await using var provider = services.BuildServiceProvider();
        var ids = new List<Guid>();
        await using (var db = ScratchPostgresDatabase.Context(scratch.ConnectionString))
        {
            for (var i = 0; i < 10; i++)
            {
                var script = new LuaScriptRecord { Name = $"job{i}", Code = "return 1", TriggerType = LuaScriptTriggerType.Scheduled, IsActive = true };
                db.LuaScripts.Add(script);
                db.LuaScriptSchedules.Add(new LuaScriptSchedule { ScriptId = script.Id, CronExpression = "*/5 * * * *", NextRunAt = T0.AddSeconds(-5) });
                ids.Add(script.Id);
            }
            await db.SaveChangesAsync();
        }

        var fake = new FakeOwnerRunner();
        var clock = new ManualClock(T0);
        LuaScheduleRunner Runner(string instance) => new(provider.GetRequiredService<IServiceScopeFactory>(), fake,
            Options.Create(new LuaScheduleOptions { InstanceId = instance, MaxConcurrentRuns = 10 }), NullLogger<LuaScheduleRunner>.Instance, null, clock);
        var runners = Enumerable.Range(0, 4).Select(i => Runner($"pg-{i}")).ToList();

        var claims = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => runners[i % 4].TickAsync(waitForRuns: true)));

        Assert.Equal(10, claims.Sum());
        Assert.Equal(10, fake.Calls);
        await using var check = ScratchPostgresDatabase.Context(scratch.ConnectionString);
        Assert.Equal(10, await check.LuaScriptRuns.CountAsync());
        Assert.All(await check.LuaScriptSchedules.ToListAsync(), s => Assert.Null(s.LeaseOwner));
    }
}
