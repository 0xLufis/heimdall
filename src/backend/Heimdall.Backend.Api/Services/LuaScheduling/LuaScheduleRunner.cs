namespace Heimdall.Backend.Api.Services.LuaScheduling;

using System.Diagnostics;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Shared.Data;
using Heimdall.Shared.Time;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

/// <summary>Run now was refused because the script is running (its schedule's lease is held).</summary>
public sealed class LuaScheduleConflictException(string message) : Exception(message);

/// <summary>
/// Hosted runner of scheduled Lua scripts. Every <see cref="LuaScheduleOptions.TickSeconds"/> it looks for enabled
/// schedules of active <see cref="LuaScriptTriggerType.Scheduled"/> scripts whose <see cref="LuaScriptSchedule.NextRunAt"/>
/// is due and not leased, and claims each one in a single optimistic-concurrency update: the next occurrence is
/// computed and the lease taken while <see cref="LuaScriptSchedule.Version"/> still matches the row it read
/// (<c>UPDATE ... WHERE script_id = @id AND version = @read</c>). Exactly one instance wins a claim; the others get a
/// concurrency conflict and move on, so an occurrence never runs twice. The lease keeps a run from overlapping the
/// next occurrence and lapses on its own when the owning instance dies.
///
/// A run goes through <see cref="ILuaScriptOwnerRunner"/> (the shared sandbox, in the script's owner scope, with the
/// schedule's time budget), is recorded in <c>lua_script_runs</c> (pruned by count and age) and announced with
/// <see cref="IMaintenanceClient.LuaScriptRunFinished"/> to the owner's organisation's <c>RemoteExecution</c> holders and platform
/// administrators (the REST audience of runs; security review r10 C-3).
/// A failing or timed-out script only fails its own run.
///
/// Each round also starts the <see cref="LuaScriptTriggerType.SlaPreventiveCheck"/> scripts when their interval
/// (<see cref="LuaScheduleOptions.SlaCheckIntervalSeconds"/>) is due, claimed like an occurrence: the due time lives in
/// the <c>system_settings</c> row <see cref="SlaCheckSettingKey"/> and is advanced by a conditional update
/// (<c>UPDATE ... WHERE key = @key AND value_json = @read</c>), so one instance per interval wins and runs them.
/// </summary>
public sealed class LuaScheduleRunner : BackgroundService
{
    private static readonly TimeSpan RetentionSweepInterval = TimeSpan.FromMinutes(10);
    private const int RetentionBatch = 1000;

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILuaScriptOwnerRunner _lua;
    private readonly LuaScheduleOptions _options;
    private readonly ILogger<LuaScheduleRunner> _logger;
    private readonly IHubContext<MaintenanceHub, IMaintenanceClient>? _hub;
    private readonly TimeProvider _clock;
    private readonly SemaphoreSlim _slots;
    private readonly object _inFlightGate = new();
    private readonly HashSet<Task> _inFlight = new();
    private DateTimeOffset _lastRetentionSweep = DateTimeOffset.MinValue;
    private int _slaCheckRunning;

    /// <summary>Key (and category) of the <c>system_settings</c> row holding the next due time of the SLA check.</summary>
    public const string SlaCheckSettingKey = "LuaSlaPreventiveCheck";

    public LuaScheduleRunner(
        IServiceScopeFactory scopeFactory,
        ILuaScriptOwnerRunner lua,
        IOptions<LuaScheduleOptions> options,
        ILogger<LuaScheduleRunner> logger,
        IHubContext<MaintenanceHub, IMaintenanceClient>? hub = null,
        TimeProvider? clock = null)
    {
        _scopeFactory = scopeFactory;
        _lua = lua;
        _options = options.Value;
        _logger = logger;
        _hub = hub;
        _clock = clock ?? TimeProvider.System;
        _slots = new SemaphoreSlim(Math.Max(1, _options.MaxConcurrentRuns));
        InstanceId = string.IsNullOrWhiteSpace(_options.InstanceId)
            ? $"{Environment.MachineName}:{Environment.ProcessId}:{Guid.NewGuid().ToString("N")[..8]}"
            : _options.InstanceId!;
    }

    /// <summary>Lease owner name of this instance.</summary>
    public string InstanceId { get; }

    public LuaScheduleOptions Options => _options;

    /// <summary>How long a claim holds the lease: the run's budget plus the sandbox's abandon grace and a margin.</summary>
    public static TimeSpan LeaseDuration(int timeoutSeconds) => TimeSpan.FromSeconds(Math.Max(1, timeoutSeconds) + 60);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("Scheduled Lua scripts are disabled on this instance (Lua:Scheduling:Enabled = false)");
            return;
        }
        using var timer = new PeriodicTimer(_options.Tick, _clock);
        string? lastFailure = null;
        do
        {
            try
            {
                await TickAsync(stoppingToken);
                lastFailure = null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The same failure every round (e.g. the LuaScriptSchedules migration not applied yet) is logged once.
                if (ex.Message == lastFailure) _logger.LogDebug(ex, "Lua schedule round failed again");
                else _logger.LogWarning(ex, "Lua schedule round failed");
                lastFailure = ex.Message;
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        Task[] running;
        lock (_inFlightGate) running = _inFlight.ToArray();
        // Runs finish within their own budget; give them the host's shutdown window to record their outcome.
        await Task.WhenAny(Task.WhenAll(running), Task.Delay(Timeout.Infinite, cancellationToken)).ConfigureAwait(false);
    }

    /// <summary>
    /// One scheduling round: claims every due schedule this instance has a free slot for and starts its run.
    /// Returns the number of claims (runs started plus skipped occurrences). With <paramref name="waitForRuns"/>
    /// (tests) it returns after those runs finished.
    /// </summary>
    public async Task<int> TickAsync(CancellationToken cancellationToken = default, bool waitForRuns = false)
    {
        var now = _clock.GetUtcNow();
        await SweepRetentionAsync(now, cancellationToken);

        List<Guid> due;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var scheduledScripts = db.LuaScripts.IgnoreQueryFilters()
                .Where(s => s.IsActive && s.TriggerType == LuaScriptTriggerType.Scheduled)
                .Select(s => s.Id);
            due = await db.LuaScriptSchedules.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.Enabled && s.NextRunAt != null && s.NextRunAt <= now
                            && (s.LeaseExpiresAt == null || s.LeaseExpiresAt <= now)
                            && scheduledScripts.Contains(s.ScriptId))
                .OrderBy(s => s.NextRunAt)
                .Select(s => s.ScriptId)
                .Take(100)
                .ToListAsync(cancellationToken);
        }

        var started = new List<Task>();
        foreach (var scriptId in due)
        {
            if (!await _slots.WaitAsync(0, cancellationToken)) break; // the rest stays due for the next round
            Claim? claim;
            try
            {
                claim = await TryClaimAsync(scriptId, now, cancellationToken);
            }
            catch
            {
                _slots.Release();
                throw;
            }
            if (claim == null)
            {
                _slots.Release();
                continue;
            }
            started.Add(Track(Task.Run(async () =>
            {
                try
                {
                    await ExecuteClaimAsync(claim);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "Scheduled run of Lua script {ScriptId} failed outside the sandbox", claim.ScriptId);
                }
                finally
                {
                    _slots.Release();
                }
            }, CancellationToken.None)));
        }

        var slaCheck = await TryStartSlaCheckAsync(now, cancellationToken);
        if (waitForRuns) await Task.WhenAll(slaCheck == null ? started : started.Append(slaCheck));
        return started.Count;
    }

    /// <summary>
    /// Starts the SLA preventive check when its interval is due and this instance wins the claim; null otherwise (off,
    /// not due, another instance claimed it, or this instance's previous check still runs).
    /// </summary>
    private async Task<Task?> TryStartSlaCheckAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        if (_options.SlaCheckInterval is not { } interval) return null;
        if (Interlocked.CompareExchange(ref _slaCheckRunning, 1, 0) != 0) return null;
        bool claimed;
        try
        {
            claimed = await TryClaimSlaCheckAsync(now, interval, cancellationToken);
        }
        catch
        {
            Interlocked.Exchange(ref _slaCheckRunning, 0);
            throw;
        }
        if (!claimed)
        {
            Interlocked.Exchange(ref _slaCheckRunning, 0);
            return null;
        }
        return Track(Task.Run(async () =>
        {
            try
            {
                var results = await _lua.EvaluateSlaPreventiveRulesAsync(CancellationToken.None);
                var failed = results.Count(r => !r.Success);
                if (failed > 0) _logger.LogWarning("SLA preventive check: {Failed} of {Count} scripts failed", failed, results.Count);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "SLA preventive check failed outside the sandbox");
            }
            finally
            {
                Interlocked.Exchange(ref _slaCheckRunning, 0);
            }
        }, CancellationToken.None));
    }

    /// <summary>The stored next due time of the SLA check (<see cref="SlaCheckSettingKey"/>).</summary>
    private sealed record SlaCheckState(DateTimeOffset NextRunAt, string? Owner);

    /// <summary>
    /// Claims the SLA check for this interval: advances the stored due time to <paramref name="now"/> + interval in one
    /// conditional update of the row read (an insert when there is none yet). True when this instance won.
    /// </summary>
    public async Task<bool> TryClaimSlaCheckAsync(DateTimeOffset now, TimeSpan interval, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var read = await db.SystemSettings.AsNoTracking().Where(s => s.Key == SlaCheckSettingKey).Select(s => s.ValueJson).FirstOrDefaultAsync(cancellationToken);
        if (read != null && ParseSlaCheckState(read) is { } state && state.NextRunAt > now) return false;

        var next = System.Text.Json.JsonSerializer.Serialize(new SlaCheckState(now + interval, InstanceId));
        var owner = InstanceId.Length > 100 ? InstanceId[..100] : InstanceId;
        if (read == null)
        {
            db.SystemSettings.Add(new SystemSetting { Key = SlaCheckSettingKey, Category = SlaCheckSettingKey, ValueJson = next, UpdatedBy = owner, UpdatedAt = now });
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return true;
            }
            catch (DbUpdateException)
            {
                return false; // another instance inserted the row first
            }
        }
        if (db.Database.IsRelational())
        {
            return await db.SystemSettings.Where(s => s.Key == SlaCheckSettingKey && s.ValueJson == read)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.ValueJson, next).SetProperty(s => s.UpdatedBy, owner).SetProperty(s => s.UpdatedAt, now),
                    cancellationToken) == 1;
        }
        // The in-memory test database has no conditional update (one process: nothing to race with).
        var row = await db.SystemSettings.FirstAsync(s => s.Key == SlaCheckSettingKey, cancellationToken);
        row.ValueJson = next;
        row.UpdatedBy = owner;
        row.UpdatedAt = now;
        await db.SaveChangesAsync(cancellationToken);
        return true;
    }

    /// <summary>The stored state; null for an unreadable value (then the check is due and the claim rewrites it).</summary>
    private static SlaCheckState? ParseSlaCheckState(string json)
    {
        try
        {
            return System.Text.Json.JsonSerializer.Deserialize<SlaCheckState>(json);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    private Task Track(Task task)
    {
        lock (_inFlightGate) _inFlight.Add(task);
        _ = task.ContinueWith(t => { lock (_inFlightGate) _inFlight.Remove(t); }, TaskScheduler.Default);
        return task;
    }

    /// <summary>A claimed occurrence.</summary>
    public sealed record Claim(
        Guid ScriptId,
        string ScriptName,
        string? OrganizationId,
        DateTimeOffset ScheduledFor,
        LuaScriptRunTrigger Trigger,
        bool Skip,
        int Missed,
        int TimeoutSeconds,
        string TimeZoneId,
        IReadOnlyList<string> TargetStationIds,
        IReadOnlyList<string> TargetMachineGroupIds,
        string? RunAsUserId = null);

    /// <summary>
    /// Claims the due occurrence of <paramref name="scriptId"/>: advances <see cref="LuaScriptSchedule.NextRunAt"/> and
    /// takes the lease in one optimistic-concurrency update. Null when the schedule is no longer due, leased, or another
    /// instance won the update.
    /// </summary>
    public async Task<Claim?> TryClaimAsync(Guid scriptId, DateTimeOffset now, CancellationToken cancellationToken)
    {
        await using var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var schedule = await db.LuaScriptSchedules.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.ScriptId == scriptId, cancellationToken);
        if (schedule == null || !schedule.Enabled || schedule.NextRunAt is not { } scheduledFor || scheduledFor > now) return null;
        if (schedule.LeaseExpiresAt is { } leaseEnd && leaseEnd > now) return null;
        var script = await db.LuaScripts.IgnoreQueryFilters().AsNoTracking()
            .Where(s => s.Id == scriptId).Select(s => new { s.Name, s.OrganizationId }).FirstOrDefaultAsync(cancellationToken);
        if (script == null) return null;

        var definition = LuaScheduleDefinition.From(schedule);
        if (!LuaScheduleCalculator.TryResolveTimeZone(definition.TimeZoneId, out var zone))
        {
            // The zone vanished from this host's tz database: stop instead of guessing (an edit fixes it).
            _logger.LogWarning("Lua schedule of script {ScriptId} uses unknown time zone '{Zone}'; paused", scriptId, definition.TimeZoneId);
            schedule.Enabled = false;
            schedule.Version = Guid.NewGuid();
            await TrySaveAsync(db, cancellationToken);
            return null;
        }

        var late = now - scheduledFor > _options.MissedRunGrace;
        var missed = late ? Math.Max(1, LuaScheduleCalculator.CountBetween(definition, zone, scheduledFor, now)) : 0;
        var skip = late && schedule.MissedRunPolicy == LuaMissedRunPolicy.Skip;
        schedule.NextRunAt = LuaScheduleCalculator.NextAfter(definition, zone, now);
        if (!skip)
        {
            schedule.LeaseOwner = InstanceId;
            schedule.LeaseExpiresAt = now + LeaseDuration(schedule.TimeoutSeconds);
        }
        schedule.Version = Guid.NewGuid();
        if (!await TrySaveAsync(db, cancellationToken)) return null;

        return new Claim(scriptId, script.Name, script.OrganizationId, scheduledFor,
            late ? LuaScriptRunTrigger.CatchUp : LuaScriptRunTrigger.Schedule, skip, missed,
            ClampTimeout(schedule.TimeoutSeconds), schedule.TimeZoneId,
            schedule.TargetStationIds, schedule.TargetMachineGroupIds, schedule.RunAsUserId);
    }

    private static async Task<bool> TrySaveAsync(AppDbContext db, CancellationToken cancellationToken)
    {
        try
        {
            await db.SaveChangesAsync(cancellationToken);
            return true;
        }
        catch (DbUpdateConcurrencyException)
        {
            return false; // another instance (or an edit) changed the row first
        }
    }

    private int ClampTimeout(int seconds) => Math.Clamp(seconds, 1, Math.Max(1, _options.MaxTimeoutSeconds));

    private async Task ExecuteClaimAsync(Claim claim)
    {
        if (claim.Skip)
        {
            var now = _clock.GetUtcNow();
            var skipped = new LuaScriptRun
            {
                ScriptId = claim.ScriptId,
                OrganizationId = claim.OrganizationId,
                Trigger = LuaScriptRunTrigger.Schedule,
                ScheduledFor = claim.ScheduledFor,
                StartedAt = now,
                FinishedAt = now,
                Status = LuaScriptRunStatus.Skipped,
                Output = $"{claim.Missed} occurrence(s) since {claim.ScheduledFor:yyyy-MM-dd HH:mm:ss}Z were missed and skipped (missed-run policy: Skip).",
                InstanceId = InstanceId
            };
            await RecordFinishedAsync(skipped, claim.ScriptName, releaseLease: false);
            return;
        }

        await ExecuteRunAsync(claim.ScriptId, claim.ScriptName, claim.OrganizationId, claim.Trigger, claim.ScheduledFor,
            claim.TimeoutSeconds, claim.TimeZoneId, claim.TargetStationIds, claim.TargetMachineGroupIds, triggeredBy: null, releaseLease: true,
            runAsUserId: claim.RunAsUserId);
    }

    /// <summary>
    /// Runs script <paramref name="scriptId"/> now (whether or not its schedule is due or paused), with the schedule's
    /// budget and targets when it has one. Null when the script does not exist. Throws
    /// <see cref="LuaScheduleConflictException"/> while a run holds the schedule's lease.
    /// </summary>
    public async Task<LuaScriptRunDto?> RunNowAsync(Guid scriptId, string? triggeredBy, CancellationToken cancellationToken = default)
    {
        var now = _clock.GetUtcNow();
        string name;
        string? organizationId;
        string? organizationTimeZone;
        LuaScriptSchedule? schedule;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var script = await db.LuaScripts.IgnoreQueryFilters().AsNoTracking()
                .Where(s => s.Id == scriptId).Select(s => new { s.Name, s.OrganizationId }).FirstOrDefaultAsync(cancellationToken);
            if (script == null) return null;
            name = script.Name;
            organizationId = script.OrganizationId;
            organizationTimeZone = await db.FindOrganizationTimeZoneIdAsync(organizationId, cancellationToken);
            schedule = await db.LuaScriptSchedules.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.ScriptId == scriptId, cancellationToken);
            if (schedule != null)
            {
                if (schedule.LeaseExpiresAt is { } leaseEnd && leaseEnd > now)
                {
                    throw new LuaScheduleConflictException("The script is running; wait for the run to finish.");
                }
                schedule.LeaseOwner = InstanceId;
                schedule.LeaseExpiresAt = now + LeaseDuration(schedule.TimeoutSeconds);
                schedule.Version = Guid.NewGuid();
                if (!await TrySaveAsync(db, cancellationToken))
                {
                    throw new LuaScheduleConflictException("The script was started elsewhere; wait for the run to finish.");
                }
            }
        }

        return await ExecuteRunAsync(scriptId, name, organizationId, LuaScriptRunTrigger.RunNow, scheduledFor: null,
            ClampTimeout(schedule?.TimeoutSeconds ?? _options.DefaultTimeoutSeconds),
            schedule?.TimeZoneId ?? organizationTimeZone ?? _options.DefaultTimeZone,
            schedule?.TargetStationIds ?? new List<string>(), schedule?.TargetMachineGroupIds ?? new List<string>(),
            triggeredBy, releaseLease: schedule != null, runAsUserId: schedule?.RunAsUserId);
    }

    private async Task<LuaScriptRunDto> ExecuteRunAsync(
        Guid scriptId,
        string scriptName,
        string? organizationId,
        LuaScriptRunTrigger trigger,
        DateTimeOffset? scheduledFor,
        int timeoutSeconds,
        string timeZoneId,
        IReadOnlyList<string> targetStationIds,
        IReadOnlyList<string> targetMachineGroupIds,
        string? triggeredBy,
        bool releaseLease,
        string? runAsUserId = null)
    {
        var run = new LuaScriptRun
        {
            ScriptId = scriptId,
            OrganizationId = organizationId,
            Trigger = trigger,
            ScheduledFor = scheduledFor,
            StartedAt = _clock.GetUtcNow(),
            Status = LuaScriptRunStatus.Running,
            InstanceId = InstanceId,
            TriggeredBy = triggeredBy
        };
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.LuaScriptRuns.Add(run);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record the start of a run of Lua script {ScriptId}", scriptId);
        }

        var context = new Dictionary<string, object?>
        {
            ["context_trigger"] = LuaScriptTriggerType.Scheduled.ToString(),
            ["context_run_trigger"] = trigger.ToString(),
            ["context_run_id"] = run.Id.ToString(),
            ["context_scheduled_for"] = scheduledFor?.ToString("o"),
            ["context_schedule_time_zone"] = timeZoneId,
            ["context_target_station_ids"] = targetStationIds.ToList(),
            ["context_target_machine_group_ids"] = targetMachineGroupIds.ToList()
        };

        var stopwatch = Stopwatch.StartNew();
        try
        {
            // The run executes as the schedule's last editor (else the script's run-as user), with that user's rights
            // as they are now, and is confined to the schedule's targets.
            var outcome = await _lua.RunInOwnerScopeAsync(scriptId, context, TimeSpan.FromSeconds(timeoutSeconds), CancellationToken.None,
                new Heimdall.Backend.Api.Services.LuaAccess.LuaRunOptions(runAsUserId, targetStationIds, targetMachineGroupIds));
            if (outcome == null)
            {
                run.Status = LuaScriptRunStatus.Failed;
                run.Error = "The script no longer exists.";
            }
            else
            {
                var result = outcome.Result;
                run.Status = result.Success ? LuaScriptRunStatus.Succeeded
                    : outcome.TimedOut ? LuaScriptRunStatus.TimedOut
                    : LuaScriptRunStatus.Failed;
                run.Output = LuaScriptRun.Truncate(result.Output, LuaScriptRun.MaxOutputLength);
                run.Error = LuaScriptRun.Truncate(result.Error, LuaScriptRun.MaxErrorLength);
                run.WritesApplied = outcome.WritesApplied;
                run.RunAs = LuaScriptRun.Truncate(outcome.RunAs, 255);
                scriptName = outcome.Script.Name;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Lua script {ScriptId} could not be run", scriptId);
            run.Status = LuaScriptRunStatus.Failed;
            run.Error = LuaScriptRun.Truncate($"Execution error: {ex.Message}", LuaScriptRun.MaxErrorLength);
        }
        run.DurationMs = stopwatch.ElapsedMilliseconds;
        run.FinishedAt = _clock.GetUtcNow();

        return await RecordFinishedAsync(run, scriptName, releaseLease);
    }

    /// <summary>Stores the finished run, releases the lease, prunes the script's history and announces the run.</summary>
    private async Task<LuaScriptRunDto> RecordFinishedAsync(LuaScriptRun run, string scriptName, bool releaseLease)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var stored = await db.LuaScriptRuns.IgnoreQueryFilters().FirstOrDefaultAsync(r => r.Id == run.Id);
            if (stored == null)
            {
                // Skipped runs (and runs whose start could not be stored) are inserted here, if the script still exists.
                if (await db.LuaScripts.IgnoreQueryFilters().AnyAsync(s => s.Id == run.ScriptId)) db.LuaScriptRuns.Add(run);
            }
            else
            {
                db.Entry(stored).CurrentValues.SetValues(run);
            }
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not record the run of Lua script {ScriptId}", run.ScriptId);
        }

        await UpdateScheduleAfterRunAsync(run, releaseLease);
        await PruneScriptRunsAsync(run.ScriptId);

        var dto = LuaScriptRunDto.From(run, scriptName);
        if (_hub != null)
        {
            try
            {
                await MaintenanceHubGroups.ForRemoteExecution(_hub.Clients, run.OrganizationId).LuaScriptRunFinished(dto);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "LuaScriptRunFinished notification failed");
            }
        }
        return dto;
    }

    private async Task UpdateScheduleAfterRunAsync(LuaScriptRun run, bool releaseLease)
    {
        // An edit of the schedule during the run renews its version: reload and retry.
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await using var scope = _scopeFactory.CreateAsyncScope();
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                var schedule = await db.LuaScriptSchedules.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.ScriptId == run.ScriptId);
                if (schedule == null) return;
                if (releaseLease && schedule.LeaseOwner == InstanceId)
                {
                    schedule.LeaseOwner = null;
                    schedule.LeaseExpiresAt = null;
                }
                schedule.LastRunAt = run.FinishedAt ?? run.StartedAt;
                schedule.LastRunStatus = run.Status;
                schedule.Version = Guid.NewGuid();
                await db.SaveChangesAsync(CancellationToken.None);
                return;
            }
            catch (DbUpdateConcurrencyException)
            {
                // retry with the current row
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not update the schedule of Lua script {ScriptId} after a run", run.ScriptId);
                return;
            }
        }
    }

    /// <summary>Keeps the newest <see cref="LuaScheduleOptions.MaxRunsPerScript"/> runs of a script.</summary>
    public async Task PruneScriptRunsAsync(Guid scriptId)
    {
        var keep = Math.Max(1, _options.MaxRunsPerScript);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var stale = await db.LuaScriptRuns.IgnoreQueryFilters()
                .Where(r => r.ScriptId == scriptId)
                .OrderByDescending(r => r.StartedAt).ThenByDescending(r => r.Id)
                .Skip(keep)
                .Take(RetentionBatch)
                .ToListAsync();
            if (stale.Count == 0) return;
            db.LuaScriptRuns.RemoveRange(stale);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is DbUpdateConcurrencyException or InvalidOperationException)
        {
            _logger.LogDebug(ex, "Pruning the run history of Lua script {ScriptId} failed", scriptId);
        }
    }

    /// <summary>
    /// Deletes runs older than <see cref="LuaScheduleOptions.RunRetentionDays"/> and closes runs left "Running" by a
    /// stopped instance (at most every ten minutes).
    /// </summary>
    public async Task SweepRetentionAsync(DateTimeOffset now, CancellationToken cancellationToken, bool force = false)
    {
        if (_options.RunRetentionDays <= 0) return;
        if (!force && now - _lastRetentionSweep < RetentionSweepInterval) return;
        _lastRetentionSweep = now;
        var cutoff = now - TimeSpan.FromDays(_options.RunRetentionDays);
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var old = await db.LuaScriptRuns.IgnoreQueryFilters()
                .Where(r => r.StartedAt < cutoff)
                .Take(RetentionBatch)
                .ToListAsync(cancellationToken);
            db.LuaScriptRuns.RemoveRange(old);

            // Runs still "Running" long after any budget allows belong to an instance that stopped mid-run.
            var abandonedBefore = now - LeaseDuration(_options.MaxTimeoutSeconds);
            var abandoned = await db.LuaScriptRuns.IgnoreQueryFilters()
                .Where(r => r.Status == LuaScriptRunStatus.Running && r.StartedAt < abandonedBefore && r.StartedAt >= cutoff)
                .Take(RetentionBatch)
                .ToListAsync(cancellationToken);
            foreach (var run in abandoned)
            {
                run.Status = LuaScriptRunStatus.Failed;
                run.FinishedAt ??= now;
                run.Error = "The backend instance stopped before the run finished.";
            }
            if (old.Count == 0 && abandoned.Count == 0) return;
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            _logger.LogDebug(ex, "Lua run retention sweep raced another instance");
        }
    }
}
