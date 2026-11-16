namespace App.Backend.Api.Services.LuaScheduling;

using System.Diagnostics;
using App.Backend.Api.Dtos;
using App.Backend.Api.Hubs;
using App.Shared.Data;
using App.Shared.Time;
using App.Shared.Entities;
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
/// <see cref="IMaintenanceClient.LuaScriptRunFinished"/> to the owner's organisation group and platform administrators.
/// A failing or timed-out script only fails its own run.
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

        if (waitForRuns) await Task.WhenAll(started);
        return started.Count;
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
                new App.Backend.Api.Services.LuaAccess.LuaRunOptions(runAsUserId, targetStationIds, targetMachineGroupIds));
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
                await MaintenanceHubGroups.ForOrganization(_hub.Clients, run.OrganizationId).LuaScriptRunFinished(dto);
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
