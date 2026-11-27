namespace Heimdall.Backend.Api.Services;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services.LuaAccess;
using Heimdall.Infrastructure.Services.LuaAccess;
using Heimdall.Lua.Sandbox;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;
using Heimdall.Shared.Lua.Core;
using Heimdall.Shared.Lua.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>
/// Singleton coordinator for plant Lua automation. Scripts are persisted in <see cref="AppDbContext.LuaScripts"/>;
/// every operation runs in its own DI scope so the scoped <see cref="AppDbContext"/> and
/// <see cref="ILuaPlantDataProvider"/> are created and disposed per call.
///
/// The in-process state is the UI extension registry (extension metadata → owning script id), which is
/// rebuilt lazily from the database, and the ids of the active scripts per trigger (see
/// <see cref="ActiveScriptIdsTtl"/>). Handler closures are never cached; invoking an action re-executes
/// the owning script in a fresh sandbox, with the top level's writes recorded and dropped and the handler's applied.
///
/// Ingested telemetry reaches TelemetryChange scripts through a bounded queue drained by
/// <see cref="TelemetryTriggerWorkers"/> background workers (<see cref="QueueTelemetryChangeForMachineAsync"/>), so a slow
/// script never holds an MQTT ingestion worker.
/// </summary>
public class LuaAutomationService : ILuaAutomationService, ILuaScriptOwnerRunner, IAsyncDisposable
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<LuaAutomationService> _logger;
    private readonly LuaSandboxOptions _options;
    /// <summary>
    /// Registered UI extensions per owner (null = global) and extension id (lower case: ids compare case-insensitively).
    /// Each organisation has its own ids; a caller resolves an id to its organisation's extension first, then the global
    /// one (<see cref="ResolveUiExtension"/>).
    /// </summary>
    private readonly ConcurrentDictionary<(string? OrganizationId, string ExtensionId), (LuaUiExtension Extension, Guid ScriptId, string? OrganizationId)> _uiRegistry = new();
    private readonly SemaphoreSlim _uiInitLock = new(1, 1);
    private volatile bool _uiInitialized;

    /// <summary>
    /// How long the active script ids of a trigger are reused. Telemetry ingestion asks once per metric of
    /// every station block (hundreds of times a second on a busy plant, nearly always to learn there are
    /// none), so the ids are cached. Writes through this service drop the cache at once; the TTL only bounds
    /// how long an edit made elsewhere (another backend instance, SQL) takes to be picked up.
    /// </summary>
    internal static readonly TimeSpan ActiveScriptIdsTtl = TimeSpan.FromSeconds(10);
    private readonly ConcurrentDictionary<LuaScriptTriggerType, (IReadOnlyList<ActiveScript> Scripts, long LoadedAtMs)> _activeScriptIds = new();

    /// <summary>An active script of a trigger and its owner (null = global, platform-owned).</summary>
    private readonly record struct ActiveScript(Guid Id, string? OrganizationId);
    private long _scriptsVersion;

    private readonly IHttpContextAccessor? _httpContextAccessor;

    public LuaAutomationService(
        IServiceScopeFactory scopeFactory,
        ILogger<LuaAutomationService> logger,
        LuaSandboxOptions? options = null,
        IHttpContextAccessor? httpContextAccessor = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _options = options ?? new LuaSandboxOptions();
        _httpContextAccessor = httpContextAccessor;
        _telemetryTriggers = Channel.CreateBounded<TelemetryTrigger>(new BoundedChannelOptions(TelemetryTriggerQueueCapacity)
        {
            FullMode = BoundedChannelFullMode.Wait, // TryWrite then fails instead of blocking: the sample is dropped and counted
            SingleReader = false,
            SingleWriter = false
        });
        _telemetryTriggerWorkers = new Task[TelemetryTriggerWorkers];
        // The singleton may be created inside a request: without suppressing the flow the workers would inherit that
        // request's HttpContext (RequestTenant) and run every queued script in its tenant's scope.
        using (ExecutionContext.SuppressFlow())
        {
            for (var i = 0; i < TelemetryTriggerWorkers; i++)
            {
                _telemetryTriggerWorkers[i] = Task.Run(() => TelemetryTriggerWorkerAsync(_telemetryTriggerCts.Token));
            }
        }
    }

    // ------------------------------------------------------------------ TelemetryChange queue

    // shortcut: the trigger workers are shared by all organisations, so one tenant's slow or looping TelemetryChange script
    // delays (and under overload drops) other tenants' trigger runs, though no longer ingestion; upgrade to a queue and
    // worker budget per organisation when a tenant's scripts are seen to starve the others (watch TelemetryTriggerStats).

    /// <summary>Background workers that run queued TelemetryChange scripts (fixed: each run may hold one for its time budget).</summary>
    public const int TelemetryTriggerWorkers = 2;

    /// <summary>Station samples that may wait for their TelemetryChange runs; a sample beyond it is dropped and counted.</summary>
    public const int TelemetryTriggerQueueCapacity = 1024;

    /// <summary>One ingested station sample waiting for its TelemetryChange runs.</summary>
    private sealed record TelemetryTrigger(string MachineId, string? OrganizationId, IReadOnlyList<(string Metric, double Value)> Metrics);

    private readonly Channel<TelemetryTrigger> _telemetryTriggers;
    private readonly CancellationTokenSource _telemetryTriggerCts = new();
    private readonly Task[] _telemetryTriggerWorkers;
    private long _telemetryTriggersQueued, _telemetryTriggersDropped, _telemetryTriggersFailed;
    private int _disposed;

    /// <summary>Counters of the TelemetryChange queue since start: samples queued, dropped (queue full), failed, waiting.</summary>
    public (long Queued, long Dropped, long Failed, int Pending) TelemetryTriggerStats => (
        Interlocked.Read(ref _telemetryTriggersQueued),
        Interlocked.Read(ref _telemetryTriggersDropped),
        Interlocked.Read(ref _telemetryTriggersFailed),
        _telemetryTriggers.Reader.Count);

    public async Task QueueTelemetryChangeForMachineAsync(string machineId, string? machineOrganizationId, IReadOnlyList<(string Metric, double Value)> metrics,
        CancellationToken cancellationToken = default)
    {
        if (metrics.Count == 0) return;
        // The ring buffer is fed here, inline: it is in memory (no query for an ingested station id), and it must not
        // lose points when the queue is full, because telemetry.get_latest / get_history and scheduled scripts read it.
        await using (var scope = CreateScope())
        {
            var provider = scope.ServiceProvider.GetRequiredService<ILuaPlantDataProvider>();
            foreach (var (metric, value) in metrics)
            {
                await provider.EmitTelemetryAsync(machineId, metric, value, null, cancellationToken);
            }
        }

        var organizationId = string.IsNullOrEmpty(machineOrganizationId) ? null : machineOrganizationId;
        if (_activeScriptIds.TryGetValue(LuaScriptTriggerType.TelemetryChange, out var cached)
            && Environment.TickCount64 - cached.LoadedAtMs < (long)ActiveScriptIdsTtl.TotalMilliseconds
            && !cached.Scripts.Any(s => EligibleForMachine(s, organizationId)))
        {
            return; // the usual case: no script would run, so nothing is queued
        }

        if (_telemetryTriggers.Writer.TryWrite(new TelemetryTrigger(machineId, organizationId, metrics)))
        {
            Interlocked.Increment(ref _telemetryTriggersQueued);
            return;
        }
        var dropped = Interlocked.Increment(ref _telemetryTriggersDropped);
        if (dropped == 1 || dropped % 1000 == 0)
        {
            _logger.LogWarning("Lua TelemetryChange queue is full ({Capacity} samples waiting); dropped the runs of a sample of station {Machine} ({Dropped} dropped so far)",
                TelemetryTriggerQueueCapacity, machineId, dropped);
        }
    }

    private async Task TelemetryTriggerWorkerAsync(CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var trigger in _telemetryTriggers.Reader.ReadAllAsync(cancellationToken))
            {
                // The script contract stays one run per metric, with context_machine_id, context_metric, context_value.
                foreach (var (metric, value) in trigger.Metrics)
                {
                    cancellationToken.ThrowIfCancellationRequested(); // shutdown: no new run on a container being disposed
                    try
                    {
                        await RunTelemetryChangeScriptsAsync(trigger.MachineId, trigger.OrganizationId, metric, value, cancellationToken);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        Interlocked.Increment(ref _telemetryTriggersFailed);
                        _logger.LogWarning(ex, "Lua telemetry evaluation failed for {Machine}/{Metric}", trigger.MachineId, metric);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // shutdown
        }
    }

    /// <summary>Stops the TelemetryChange workers; samples still queued are not run.</summary>
    public async ValueTask DisposeAsync()
    {
        // Program.cs registers this instance under two service types, so the container disposes it twice.
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _telemetryTriggers.Writer.TryComplete();
        await _telemetryTriggerCts.CancelAsync();
        try
        {
            await Task.WhenAll(_telemetryTriggerWorkers).WaitAsync(TimeSpan.FromSeconds(10));
        }
        catch (Exception ex) when (ex is OperationCanceledException or TimeoutException)
        {
            // A run abandoned by the sandbox watchdog may outlive the wait; it holds no lock the shutdown needs.
        }
        _telemetryTriggerCts.Dispose();
        GC.SuppressFinalize(this);
    }

    /// <summary>
    /// A DI scope whose <see cref="AppDbContext"/> carries the tenant scope of the request that called this
    /// singleton (<see cref="TenantScopeMiddleware.RequestScope"/>): a script run by a tenant user reads and
    /// writes only that organization's machines and tickets (plus shared rows). Platform administrators and
    /// runs without a request stay unscoped.
    /// </summary>
    private AsyncServiceScope CreateScope()
    {
        var scope = _scopeFactory.CreateAsyncScope();
        var tenant = RequestTenant;
        if (tenant != null) scope.ServiceProvider.GetRequiredService<AppDbContext>().CurrentOrganizationId = tenant;
        return scope;
    }

    /// <summary>
    /// A DI scope for running a script on its owner's behalf (triggers): an organisation's script sees that
    /// organisation's rows (and shared ones) and writes only its own; a global script runs in the platform
    /// scope and writes only rows without an organisation (<see cref="AppDbContext.EnforceWriteScope"/>).
    /// </summary>
    private AsyncServiceScope CreateOwnerScope(string? organizationId)
    {
        var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.CurrentOrganizationId = organizationId;
        db.EnforceWriteScope = true;
        return scope;
    }

    /// <summary>
    /// A DI scope for a run a caller starts directly (run, dry run, UI action, ad-hoc code): a tenant caller's run is
    /// always confined to the caller's organisation, whatever the script's owner (<see cref="CreateTenantRunScope"/>:
    /// the tenant's read scope, writes only to its own rows, so a global script started by a tenant writes no shared row
    /// with its plant-wide run-as rights). Platform administrators and runs without a request use <see cref="CreateScope"/>.
    /// </summary>
    private AsyncServiceScope CreateCallerRunScope()
    {
        var tenant = RequestTenant;
        return tenant != null ? CreateTenantRunScope(tenant) : CreateScope();
    }

    /// <summary>The calling request's tenant scope; null for platform administrators and background runs.</summary>
    private string? RequestTenant => TenantScopeMiddleware.RequestScope(_httpContextAccessor?.HttpContext);

    /// <summary>Whether a caller with <paramref name="tenant"/> scope may see a script owned by <paramref name="organizationId"/>.</summary>
    private static bool Visible(string? tenant, string? organizationId) =>
        tenant == null || organizationId == null || organizationId == tenant;

    /// <summary>Global set to <c>true</c> in a dry run, so a script can tell (in addition to the caller's <c>context_test_mode</c>).</summary>
    public const string DryRunGlobal = "context_dry_run";

    private LuaScriptEngine CreateEngine(IServiceProvider services, ILuaPlantDataProvider? provider = null) =>
        new(provider ?? services.GetRequiredService<ILuaPlantDataProvider>(), _options, services.GetService<ILogger<LuaScriptEngine>>());

    /// <summary>
    /// Executes <paramref name="code"/> against the real data for reads; writes are recorded in the result, not applied.
    /// The caller configures the scope's <see cref="LuaRunAccess"/> first (<see cref="DryRunScriptAsync"/>,
    /// <see cref="EnforceCallerRightsAsync"/>), so a write the real run would refuse is recorded as failing with the reason.
    /// </summary>
    private async Task<LuaExecutionResult> DryRunAsync(IServiceProvider services, string code, Dictionary<string, object?>? context, CancellationToken cancellationToken)
    {
        var recorder = new DryRunLuaPlantDataProvider(services.GetRequiredService<ILuaPlantDataProvider>());
        var globals = context == null ? new Dictionary<string, object?>() : new Dictionary<string, object?>(context);
        globals[DryRunGlobal] = true;
        var result = await CreateEngine(services, recorder).ExecuteAsync(code, globals, cancellationToken);
        return WithAccessNotes(result with { DryRun = true, RecordedWrites = recorder.RecordedWrites, DroppedWrites = recorder.DroppedWrites }, services);
    }

    /// <summary>
    /// A dry run of a stored script with the access of its real run: the same admission (run-as user, grants; a refused
    /// admission refuses the dry run too, without recording it on the script) and the same checks for every write.
    /// </summary>
    private async Task<LuaExecutionResult> DryRunScriptAsync(IServiceProvider services, AppDbContext db, LuaScriptRecord script, Dictionary<string, object?>? context,
        CancellationToken cancellationToken)
    {
        var (refusal, _) = await AdmitRunAsync(services, db, script, null, cancellationToken);
        if (refusal != null) return new LuaExecutionResult { Success = false, Error = refusal, DryRun = true };
        return await DryRunAsync(services, script.Code, context, cancellationToken);
    }

    /// <summary>
    /// Ad-hoc code (no script, so no grants) runs with the calling user's own rights, dry or real. Without an
    /// authenticated caller or the resolver (unit-test hosts) the access stays unenforced.
    /// </summary>
    private async Task EnforceCallerRightsAsync(IServiceProvider services, CancellationToken cancellationToken)
    {
        var caller = _httpContextAccessor?.HttpContext?.User;
        if (caller?.Identity?.IsAuthenticated == true
            && services.GetService<ILuaRunAccessResolver>() is { } resolver
            && services.GetService<LuaRunAccess>() is { } access)
        {
            var tenant = RequestTenant;
            access.Enforce(await resolver.ResolveCallerAsync(caller, cancellationToken),
                tenant == null || tenant == TenantScopeMiddleware.NoOrganizationSentinel ? null : tenant, Array.Empty<string>());
        }
    }

    public async Task<IReadOnlyList<LuaScriptRecord>> ListScriptsAsync(CancellationToken cancellationToken = default)
    {
        await using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.LuaScripts.AsNoTracking()
            .OrderByDescending(s => s.UpdatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<LuaScriptRecord?> GetScriptAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.LuaScripts.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
    }

    public async Task<LuaScriptRecord> CreateScriptAsync(LuaScriptRecord script, string? createdBy = null, CancellationToken cancellationToken = default)
    {
        // A tenant's script belongs to its organisation whatever the payload says; only platform
        // administrators create global scripts (or choose an organisation).
        var tenant = RequestTenant;
        if (tenant == TenantScopeMiddleware.NoOrganizationSentinel)
        {
            throw new LuaScriptAccessDeniedException("A user without an organisation cannot create scripts.");
        }

        // Only user-editable fields are taken from the payload; identity, audit and execution fields are server-owned.
        var now = DateTimeOffset.UtcNow;
        var entity = new LuaScriptRecord
        {
            Id = Guid.NewGuid(),
            OrganizationId = tenant ?? (string.IsNullOrWhiteSpace(script.OrganizationId) ? null : script.OrganizationId.Trim()),
            Name = script.Name,
            Description = script.Description ?? string.Empty,
            TriggerType = script.TriggerType,
            Code = script.Code,
            IsActive = script.IsActive,
            Metadata = script.Metadata,
            CreatedBy = createdBy,
            CreatedAt = now,
            UpdatedAt = now
        };

        await using (var scope = CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await SetRunAsToCallerAsync(db, entity, cancellationToken);
            db.LuaScripts.Add(entity);
            await db.SaveChangesAsync(cancellationToken);
        }
        InvalidateActiveScriptIds();

        await RefreshUiRegistrationsAsync(entity, cancellationToken);
        return entity;
    }

    public async Task<LuaScriptRecord?> UpdateScriptAsync(Guid id, LuaScriptRecord script, CancellationToken cancellationToken = default)
    {
        LuaScriptRecord? existing;
        await using (var scope = CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            existing = await db.LuaScripts.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
            if (existing == null) return null;
            EnsureWritable(existing);

            // The owner never changes through an update.
            var sourceChanged = !string.Equals(existing.Code, script.Code, StringComparison.Ordinal);
            existing.Name = string.IsNullOrWhiteSpace(script.Name) ? existing.Name : script.Name;
            existing.Description = script.Description ?? string.Empty;
            existing.TriggerType = script.TriggerType;
            existing.Code = script.Code;
            existing.IsActive = script.IsActive;
            existing.Metadata = script.Metadata;
            existing.UpdatedAt = DateTimeOffset.UtcNow;
            // The script now runs as the user who saved it; what was approved for the old source no longer applies.
            var runsAsEditor = await SetRunAsToCallerAsync(db, existing, cancellationToken);
            // The system user only vouches for a premade script as it was seeded: a new source saved by a caller
            // without an account leaves it without a run-as user (the restricted behaviour), not as the system user.
            if (!runsAsEditor && sourceChanged && existing.RunAsIsSystem)
            {
                existing.RunAsUserId = null;
                existing.RunAsUserName = null;
            }
            if (sourceChanged) await LuaAccessRequestService.InvalidateForSourceChangeAsync(db, existing, CallerId, CallerName, cancellationToken);
            await db.SaveChangesAsync(cancellationToken);
        }
        InvalidateActiveScriptIds();

        await RefreshUiRegistrationsAsync(existing, cancellationToken);
        return existing;
    }

    public async Task<bool> DeleteScriptAsync(Guid id, CancellationToken cancellationToken = default)
    {
        await using var scope = CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var existing = await db.LuaScripts.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (existing == null) return false;
        EnsureWritable(existing);

        db.LuaScripts.Remove(existing);
        await db.SaveChangesAsync(cancellationToken);
        InvalidateActiveScriptIds();
        RemoveUiRegistrations(id);
        return true;
    }

    private string? CallerId => _httpContextAccessor?.HttpContext?.User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
    private string? CallerName => _httpContextAccessor?.HttpContext?.User?.Identity?.Name;

    /// <summary>
    /// A saved script runs as its last editor. Only a real account becomes the run-as user: a save by a caller
    /// without one (the development fallback principal, a host without a request) leaves the script as it was, and a
    /// script that never had a run-as user keeps the restricted behaviour. The run-as user is never taken from the
    /// payload, and the system user (<see cref="LuaSystemUser"/>) is never assigned here: it comes from seeding only,
    /// and a premade script saved by a person runs as that person from then on. Returns whether the caller became
    /// the run-as user.
    /// </summary>
    private async Task<bool> SetRunAsToCallerAsync(AppDbContext db, LuaScriptRecord script, CancellationToken cancellationToken)
    {
        var callerId = CallerId;
        if (string.IsNullOrWhiteSpace(callerId) || LuaSystemUser.Is(callerId)) return false;
        var user = await db.AuthUsers.AsNoTracking().Where(u => u.Id == callerId).Select(u => new { u.Id, u.Name, u.Email }).FirstOrDefaultAsync(cancellationToken);
        if (user == null) return false;
        script.RunAsUserId = user.Id;
        script.RunAsUserName = string.IsNullOrWhiteSpace(user.Name) ? user.Email : user.Name;
        return true;
    }

    /// <summary>Prefix of the error of a run that was not started because of its run-as user.</summary>
    public const string RunRefusedPrefix = "Run refused: ";

    /// <summary>
    /// Resolves the run-as user and configures the scope's <see cref="LuaRunAccess"/> (identity, grants, targets) before
    /// a real run. Returns the refusal (the run must not start) and the name the run executes as. A host without the
    /// resolver (unit tests of the sandbox) and a script without a run-as user run as before identities existed.
    /// </summary>
    private async Task<(string? Refusal, string? RunAs)> AdmitRunAsync(IServiceProvider services, AppDbContext db, LuaScriptRecord script, LuaRunOptions? run,
        CancellationToken cancellationToken, bool trigger = false)
    {
        var access = services.GetService<LuaRunAccess>();
        if (access == null) return (null, null);
        await ConfineToTargetsAsync(db, access, run, cancellationToken);

        var resolver = services.GetService<ILuaRunAccessResolver>();
        if (resolver == null) return (null, null);
        var admission = await ResolveAdmissionAsync(resolver, db, script, run?.RunAsUserId, trigger, cancellationToken);
        if (admission.Legacy) return (null, null);
        if (admission.Refusal != null)
        {
            return ($"{RunRefusedPrefix}{admission.Refusal}. The script runs as its last editor: save it again as a user who holds the rights.", admission.RunAsName);
        }
        access.Enforce(admission.Identity!, script.OrganizationId, admission.GrantedRights);
        return (null, admission.RunAsName);
    }

    /// <summary>
    /// How long the admission of a trigger run is reused. Telemetry triggers fire many times a second: resolving the
    /// user, the memberships and the grants for each would multiply the ingestion's queries. Manual and scheduled
    /// runs always resolve afresh; a suspension, a lost right or a revoked grant reaches trigger runs within this time
    /// (grant decisions and script saves clear the cache at once).
    /// </summary>
    public static readonly TimeSpan TriggerAdmissionTtl = TimeSpan.FromSeconds(15);

    private readonly ConcurrentDictionary<(Guid ScriptId, string UserId, string SourceHash), (LuaRunAdmission Admission, long LoadedAtMs)> _admissions = new();

    /// <summary>Drops cached trigger admissions (a grant was decided or revoked, a script was saved).</summary>
    public void InvalidateRunAdmissions() => _admissions.Clear();

    private async Task<LuaRunAdmission> ResolveAdmissionAsync(ILuaRunAccessResolver resolver, AppDbContext db, LuaScriptRecord script, string? runAsUserId,
        bool trigger, CancellationToken cancellationToken)
    {
        var userId = string.IsNullOrWhiteSpace(runAsUserId) ? script.RunAsUserId : runAsUserId;
        if (!trigger || string.IsNullOrWhiteSpace(userId)) return await resolver.AdmitAsync(db, script, runAsUserId, cancellationToken);

        var key = (script.Id, userId, LuaAccessRights.SourceHash(script.Code));
        if (_admissions.TryGetValue(key, out var cached) && Environment.TickCount64 - cached.LoadedAtMs < (long)TriggerAdmissionTtl.TotalMilliseconds)
        {
            return cached.Admission;
        }
        var admission = await resolver.AdmitAsync(db, script, runAsUserId, cancellationToken);
        if (_admissions.Count > 10_000) _admissions.Clear();
        _admissions[key] = (admission, Environment.TickCount64);
        return admission;
    }

    /// <summary>Confines a run with declared targets to those stations and the members of those machine groups.</summary>
    private static async Task ConfineToTargetsAsync(AppDbContext db, LuaRunAccess access, LuaRunOptions? run, CancellationToken cancellationToken)
    {
        var stations = run?.TargetStationIds ?? Array.Empty<string>();
        var groups = run?.TargetMachineGroupIds ?? Array.Empty<string>();
        if (stations.Count == 0 && groups.Count == 0) return;

        var machineIds = new HashSet<Guid>();
        var names = new List<string>();
        foreach (var station in stations)
        {
            if (Guid.TryParse(station, out var id)) machineIds.Add(id);
            else names.Add(station);
        }
        if (names.Count > 0)
        {
            machineIds.UnionWith(await db.Machines.AsNoTracking()
                .Where(m => names.Contains(m.CustomIdentifier!) || names.Contains(m.Name)).Select(m => m.Id).ToListAsync(cancellationToken));
        }
        var groupIds = groups.Select(g => Guid.TryParse(g, out var id) ? id : (Guid?)null).Where(g => g != null).Select(g => g!.Value).ToList();
        var groupNames = groups.Where(g => !Guid.TryParse(g, out _)).ToList();
        if (groupNames.Count > 0)
        {
            groupIds.AddRange(await db.MachineGroups.AsNoTracking().Where(g => groupNames.Contains(g.Name)).Select(g => g.Id).ToListAsync(cancellationToken));
        }
        if (groupIds.Count > 0)
        {
            machineIds.UnionWith(await db.Machines.AsNoTracking()
                .Where(m => (m.LineGroupId != null && groupIds.Contains(m.LineGroupId.Value)) || (m.SubLineGroupId != null && groupIds.Contains(m.SubLineGroupId.Value))
                            || (m.ProjectGroupId != null && groupIds.Contains(m.ProjectGroupId.Value)) || (m.BusinessUnitGroupId != null && groupIds.Contains(m.BusinessUnitGroupId.Value)))
                .Select(m => m.Id).ToListAsync(cancellationToken));
            machineIds.UnionWith(await db.MachineGroupMemberships.AsNoTracking()
                .Where(x => groupIds.Contains(x.GroupId)).Select(x => x.MachineId).ToListAsync(cancellationToken));
        }
        access.Confine(machineIds, groupIds);
    }

    /// <summary>A run that was not started: recorded on the script like a failed execution.</summary>
    private static LuaExecutionResult RefusedRun(LuaScriptRecord script, string refusal)
    {
        script.LastExecutedAt = DateTimeOffset.UtcNow;
        script.LastExecutionSuccess = false;
        script.LastExecutionError = refusal;
        return new LuaExecutionResult { Success = false, Error = refusal };
    }

    /// <summary>Adds what the run's access refused to its logs and output, so the run history shows why a write did nothing.</summary>
    private static LuaExecutionResult WithAccessNotes(LuaExecutionResult result, IServiceProvider services)
    {
        var refusals = services.GetService<LuaRunAccess>()?.Refusals;
        if (refusals == null || refusals.Count == 0) return result;
        var notes = refusals.Distinct().Take(20).Select(r => $"[access] {r}").ToList();
        var logs = new List<string>(result.Logs);
        logs.AddRange(notes);
        var output = string.IsNullOrEmpty(result.Output) ? string.Join("\n", notes) : result.Output + "\n" + string.Join("\n", notes);
        return result with { Logs = logs, Output = output };
    }

    /// <summary>Global scripts are read-only for tenant users (the query filter already hid other organisations' scripts).</summary>
    private void EnsureWritable(LuaScriptRecord script)
    {
        if (script.OrganizationId == null && RequestTenant != null)
        {
            throw new LuaScriptAccessDeniedException("Global scripts are read-only for organisation users; only platform administrators change them.");
        }
    }

    public async Task<LuaExecutionResult?> RunScriptAsync(Guid id, Dictionary<string, object?>? context = null, bool dryRun = false, CancellationToken cancellationToken = default)
    {
        await using var scope = CreateCallerRunScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var script = await db.LuaScripts.FirstOrDefaultAsync(s => s.Id == id, cancellationToken);
        if (script == null) return null;
        if (dryRun) return await DryRunScriptAsync(scope.ServiceProvider, db, script, context, cancellationToken);

        return await ExecuteAndRecordAsync(scope.ServiceProvider, db, script, context, cancellationToken);
    }

    public async Task<LuaExecutionResult> TestExecuteAsync(string code, Dictionary<string, object?>? context = null, bool dryRun = true, CancellationToken cancellationToken = default)
    {
        await using var scope = CreateCallerRunScope();
        // Ad-hoc code runs with the caller's own rights (there is no script, so no grants), dry or real.
        await EnforceCallerRightsAsync(scope.ServiceProvider, cancellationToken);
        if (dryRun) return await DryRunAsync(scope.ServiceProvider, code, context, cancellationToken);

        return WithAccessNotes(await CreateEngine(scope.ServiceProvider).ExecuteAsync(code, context, cancellationToken), scope.ServiceProvider);
    }

    public async Task<IReadOnlyCollection<LuaUiExtension>> GetUiExtensionsAsync(LuaUiTargetZone? zone = null, CancellationToken cancellationToken = default)
    {
        await EnsureUiRegistryInitializedAsync(cancellationToken);
        var tenant = RequestTenant;
        // What the caller lists is what it would invoke: one extension per id, resolved as for an invocation.
        return _uiRegistry.Keys.Select(k => k.ExtensionId).Distinct()
            .Select(id => ResolveUiExtension(tenant, id))
            .Where(v => v != null)
            .Select(v => v!.Value.Extension)
            .Where(e => !zone.HasValue || e.TargetZone == zone.Value)
            .OrderBy(e => e.Title, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<LuaExecutionResult?> InvokeUiActionAsync(string extensionId, Dictionary<string, object?>? context = null, CancellationToken cancellationToken = default)
    {
        await EnsureUiRegistryInitializedAsync(cancellationToken);
        var resolved = string.IsNullOrWhiteSpace(extensionId) ? null : ResolveUiExtension(RequestTenant, extensionId);
        if (resolved is not { } entry || entry.Extension.ExtensionType != LuaUiExtensionType.ActionButton)
        {
            return null;
        }

        await using var scope = CreateCallerRunScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var script = await db.LuaScripts.AsNoTracking().IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == entry.ScriptId, cancellationToken);
        if (script == null || !script.IsActive || script.TriggerType != LuaScriptTriggerType.UiExtension)
        {
            RemoveUiRegistrations(entry.ScriptId);
            return null;
        }

        var (refusal, _) = await AdmitRunAsync(scope.ServiceProvider, db, script, null, cancellationToken);
        if (refusal != null)
        {
            _logger.LogWarning("Lua UI action '{ExtensionId}' of script '{Name}' ({Id}) not run: {Reason}", extensionId, script.Name, script.Id, refusal);
            return new LuaExecutionResult { Success = false, Error = refusal };
        }
        // The top level runs again only to rebuild the handler: its writes are recorded and dropped (as when the registry
        // registers the script); the handler's writes are applied.
        var provider = new UiActionLuaPlantDataProvider(scope.ServiceProvider.GetRequiredService<ILuaPlantDataProvider>());
        var result = await CreateEngine(scope.ServiceProvider, provider)
            .InvokeUiActionAsync(script, extensionId, context, cancellationToken, beforeHandler: provider.ApplyWrites);
        return WithAccessNotes(result, scope.ServiceProvider);
    }

    /// <summary>
    /// The extension a caller with <paramref name="tenant"/> scope reaches under <paramref name="extensionId"/>: its own
    /// organisation's, else the global one. A platform administrator (no tenant) reaches the global one, else the one
    /// organisation's extension with that id; when several organisations use the id and there is no global one, none.
    /// </summary>
    private (LuaUiExtension Extension, Guid ScriptId, string? OrganizationId)? ResolveUiExtension(string? tenant, string extensionId)
    {
        var id = extensionId.ToLowerInvariant();
        if (tenant != null && _uiRegistry.TryGetValue((tenant, id), out var own)) return own;
        if (_uiRegistry.TryGetValue((null, id), out var global)) return global;
        if (tenant != null) return null;
        var owned = _uiRegistry.Where(kv => kv.Key.ExtensionId == id).Take(2).ToList();
        return owned.Count == 1 ? owned[0].Value : null;
    }

    public async Task<IReadOnlyList<LuaExecutionResult>> EvaluateTelemetryChangeAsync(string machineId, string metric, double value, CancellationToken cancellationToken = default)
    {
        // Through the API: the caller's scope. A tenant feeds (and triggers on) only its own organisation's machines: a
        // shared machine's telemetry buffer is read by global scripts, which a tenant does not feed.
        var tenant = RequestTenant;
        if (tenant != null)
        {
            await using var scope = CreateScope();
            var machine = await scope.ServiceProvider.GetRequiredService<ILuaPlantDataProvider>().GetMachineAsync(machineId, cancellationToken);
            if (machine == null || machine.OrganizationId != tenant)
            {
                return Array.Empty<LuaExecutionResult>();
            }
        }
        return await EvaluateTelemetryChangeCoreAsync(machineId, tenant, metric, value, cancellationToken);
    }

    public Task<IReadOnlyList<LuaExecutionResult>> EvaluateTelemetryChangeForMachineAsync(string machineId, string? machineOrganizationId, string metric, double value, CancellationToken cancellationToken = default)
        => EvaluateTelemetryChangeCoreAsync(machineId, string.IsNullOrEmpty(machineOrganizationId) ? null : machineOrganizationId, metric, value, cancellationToken);

    private async Task<IReadOnlyList<LuaExecutionResult>> EvaluateTelemetryChangeCoreAsync(string machineId, string? machineOrganizationId, string metric, double value, CancellationToken cancellationToken)
    {
        await using (var scope = CreateScope())
        {
            // Record the incoming point so telemetry.get_latest/get_history observe it.
            await scope.ServiceProvider.GetRequiredService<ILuaPlantDataProvider>()
                .EmitTelemetryAsync(machineId, metric, value, null, cancellationToken);
        }

        return await RunTelemetryChangeScriptsAsync(machineId, machineOrganizationId, metric, value, cancellationToken);
    }

    /// <summary>Runs the TelemetryChange scripts that see the machine's telemetry, once, for one metric.</summary>
    private Task<IReadOnlyList<LuaExecutionResult>> RunTelemetryChangeScriptsAsync(string machineId, string? machineOrganizationId, string metric, double value,
        CancellationToken cancellationToken)
    {
        var context = new Dictionary<string, object?>
        {
            ["context_machine_id"] = machineId,
            ["context_metric"] = metric,
            ["context_value"] = value
        };
        return RunActiveScriptsAsync(LuaScriptTriggerType.TelemetryChange, context, script => EligibleForMachine(script, machineOrganizationId), cancellationToken);
    }

    /// <summary>
    /// Only the machine's organisation's scripts and the global ones see its telemetry; a machine without an organisation
    /// triggers only global scripts.
    /// </summary>
    private static bool EligibleForMachine(ActiveScript script, string? machineOrganizationId) =>
        script.OrganizationId == null || (machineOrganizationId != null && script.OrganizationId == machineOrganizationId);

    public Task<IReadOnlyList<LuaExecutionResult>> EvaluateSlaPreventiveRulesAsync(CancellationToken cancellationToken = default)
    {
        var tenant = RequestTenant;
        return RunActiveScriptsAsync(LuaScriptTriggerType.SlaPreventiveCheck, null,
            script => Visible(tenant, script.OrganizationId), cancellationToken);
    }

    /// <summary>
    /// Runs the active scripts of <paramref name="trigger"/> that <paramref name="eligible"/> selects. Without a
    /// tenant request (ingestion, sweeps, platform administrators) each script runs in its owner's scope
    /// (<see cref="CreateOwnerScope"/>); a tenant request runs them in that tenant's scope, writes included.
    /// </summary>
    private async Task<IReadOnlyList<LuaExecutionResult>> RunActiveScriptsAsync(
        LuaScriptTriggerType trigger,
        Dictionary<string, object?>? context,
        Func<ActiveScript, bool> eligible,
        CancellationToken cancellationToken)
    {
        var scripts = await GetActiveScriptsAsync(trigger, cancellationToken);
        if (scripts.Count == 0) return Array.Empty<LuaExecutionResult>();

        var tenant = RequestTenant;
        var results = new List<LuaExecutionResult>();
        foreach (var active in scripts)
        {
            if (!eligible(active)) continue;
            cancellationToken.ThrowIfCancellationRequested();
            // One scope per script: an abandoned (timed-out) run can never share a DbContext with the next one.
            await using var scope = tenant != null ? CreateTenantRunScope(tenant) : CreateOwnerScope(active.OrganizationId);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var script = await db.LuaScripts.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == active.Id, cancellationToken);
            if (script == null || script.OrganizationId != active.OrganizationId) continue;
            results.Add(await ExecuteAndRecordAsync(scope.ServiceProvider, db, script, context, cancellationToken, trigger: true));
        }
        return results;
    }

    /// <summary>A tenant-initiated trigger run: the tenant's read scope, writes limited to its own rows (a global script's status is recorded separately).</summary>
    private AsyncServiceScope CreateTenantRunScope(string tenant)
    {
        var scope = _scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.CurrentOrganizationId = tenant;
        db.EnforceWriteScope = true;
        return scope;
    }

    /// <summary>
    /// The active scripts for <paramref name="trigger"/> with their owners, oldest first (see
    /// <see cref="ActiveScriptIdsTtl"/>). Loaded unscoped, so the cache is the same for every organisation
    /// and each caller filters it by owner.
    /// </summary>
    private async Task<IReadOnlyList<ActiveScript>> GetActiveScriptsAsync(LuaScriptTriggerType trigger, CancellationToken cancellationToken)
    {
        if (_activeScriptIds.TryGetValue(trigger, out var cached) &&
            Environment.TickCount64 - cached.LoadedAtMs < (long)ActiveScriptIdsTtl.TotalMilliseconds)
        {
            return cached.Scripts;
        }

        // A write that lands while this query runs bumps the version, and the (possibly stale) result is not cached.
        var version = Interlocked.Read(ref _scriptsVersion);
        List<ActiveScript> scripts;
        await using (var scope = _scopeFactory.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            scripts = (await db.LuaScripts.AsNoTracking().IgnoreQueryFilters()
                    .Where(s => s.IsActive && s.TriggerType == trigger)
                    .OrderBy(s => s.CreatedAt)
                    .Select(s => new { s.Id, s.OrganizationId })
                    .ToListAsync(cancellationToken))
                .Select(s => new ActiveScript(s.Id, s.OrganizationId))
                .ToList();
        }

        if (Interlocked.Read(ref _scriptsVersion) == version)
        {
            _activeScriptIds[trigger] = (scripts, Environment.TickCount64);
        }
        return scripts;
    }

    private void InvalidateActiveScriptIds()
    {
        Interlocked.Increment(ref _scriptsVersion);
        _activeScriptIds.Clear();
        _admissions.Clear();
    }

    /// <summary>Error prefix of a run that exceeded its time budget (sandbox guard and abandon watchdog alike).</summary>
    public const string TimeoutErrorPrefix = "Script execution timed out";

    public async Task<LuaOwnerRunResult?> RunInOwnerScopeAsync(Guid scriptId, Dictionary<string, object?>? context, TimeSpan maxExecutionTime,
        CancellationToken cancellationToken = default, LuaRunOptions? run = null)
    {
        string? owner;
        await using (var lookup = _scopeFactory.CreateAsyncScope())
        {
            var found = await lookup.ServiceProvider.GetRequiredService<AppDbContext>().LuaScripts.AsNoTracking().IgnoreQueryFilters()
                .Where(s => s.Id == scriptId).Select(s => new { s.OrganizationId }).FirstOrDefaultAsync(cancellationToken);
            if (found == null) return null;
            owner = found.OrganizationId;
        }

        await using var scope = CreateOwnerScope(owner);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var script = await db.LuaScripts.IgnoreQueryFilters().FirstOrDefaultAsync(s => s.Id == scriptId, cancellationToken);
        if (script == null) return null;

        var (refusal, runAs) = await AdmitRunAsync(scope.ServiceProvider, db, script, run, cancellationToken);
        if (refusal != null)
        {
            _logger.LogWarning("Lua script '{Name}' ({Id}) not run: {Reason}", script.Name, script.Id, refusal);
            var refused = RefusedRun(script, refusal);
            await PersistExecutionStatusAsync(db, script);
            return new LuaOwnerRunResult(script, refused, 0, false, runAs);
        }

        var counter = new CountingLuaPlantDataProvider(scope.ServiceProvider.GetRequiredService<ILuaPlantDataProvider>());
        var budget = maxExecutionTime <= TimeSpan.Zero ? _options.MaxExecutionTime : maxExecutionTime;
        var engine = new LuaScriptEngine(counter, _options with { MaxExecutionTime = budget }, scope.ServiceProvider.GetService<ILogger<LuaScriptEngine>>());
        var result = WithAccessNotes(await engine.ExecuteScriptRecordAsync(script, context, cancellationToken), scope.ServiceProvider);
        if (!result.Success)
        {
            _logger.LogWarning("Lua script '{Name}' ({Id}) failed: {Error}", script.Name, script.Id, result.Error);
        }
        await PersistExecutionStatusAsync(db, script);
        var timedOut = !result.Success && result.Error != null && result.Error.StartsWith(TimeoutErrorPrefix, StringComparison.Ordinal);
        return new LuaOwnerRunResult(script, result, counter.WritesApplied, timedOut, runAs);
    }

    private async Task<LuaExecutionResult> ExecuteAndRecordAsync(
        IServiceProvider services,
        AppDbContext db,
        LuaScriptRecord script,
        Dictionary<string, object?>? context,
        CancellationToken cancellationToken,
        bool trigger = false)
    {
        var previousSuccess = script.LastExecutionSuccess;
        var previousError = script.LastExecutionError;
        // Every real run executes as the script's run-as user, with that user's rights as they are now.
        var (refusal, _) = await AdmitRunAsync(services, db, script, null, cancellationToken, trigger);
        if (refusal != null)
        {
            _logger.LogWarning("Lua script '{Name}' ({Id}) not run: {Reason}", script.Name, script.Id, refusal);
            var refused = RefusedRun(script, refusal);
            if (!trigger || TriggerStatusDue(script, previousSuccess, previousError)) await PersistExecutionStatusAsync(db, script);
            return refused;
        }

        var result = WithAccessNotes(await CreateEngine(services).ExecuteScriptRecordAsync(script, context, cancellationToken), services);
        if (!result.Success)
        {
            _logger.LogWarning("Lua script '{Name}' ({Id}) failed: {Error}", script.Name, script.Id, result.Error);
        }

        if (!trigger || TriggerStatusDue(script, previousSuccess, previousError)) await PersistExecutionStatusAsync(db, script);
        return result;
    }

    /// <summary>
    /// How often a trigger run with an unchanged outcome writes the script's last-execution fields. A TelemetryChange
    /// script runs for every metric of every sample; an update of its row per run would make the script row the busiest
    /// row of the database. A changed outcome (success, error text) is written at once.
    /// </summary>
    public static readonly TimeSpan TriggerStatusPersistInterval = TimeSpan.FromSeconds(30);

    private readonly ConcurrentDictionary<Guid, long> _triggerStatusPersistedAtMs = new();

    /// <summary>Whether a trigger run's status is written: the outcome changed, or the last write is older than the interval.</summary>
    private bool TriggerStatusDue(LuaScriptRecord script, bool? previousSuccess, string? previousError)
    {
        var now = Environment.TickCount64;
        var changed = script.LastExecutionSuccess != previousSuccess || !string.Equals(script.LastExecutionError, previousError, StringComparison.Ordinal);
        if (!changed && _triggerStatusPersistedAtMs.TryGetValue(script.Id, out var at) && now - at < (long)TriggerStatusPersistInterval.TotalMilliseconds)
        {
            return false;
        }
        if (_triggerStatusPersistedAtMs.Count > 10_000) _triggerStatusPersistedAtMs.Clear();
        _triggerStatusPersistedAtMs[script.Id] = now;
        return true;
    }

    private async Task PersistExecutionStatusAsync(AppDbContext db, LuaScriptRecord script)
    {
        try
        {
            // Persist LastExecutedAt / LastExecutionSuccess / LastExecutionError set by the engine. The script
            // row is the service's bookkeeping, not a write of the script: it is saved outside the write scope.
            var enforce = db.EnforceWriteScope;
            db.EnforceWriteScope = false;
            try
            {
                foreach (var entry in db.ChangeTracker.Entries().Where(e => e.Entity is not LuaScriptRecord && e.State != EntityState.Unchanged).ToList())
                {
                    entry.State = EntityState.Detached; // anything else the script left pending is not saved here
                }
                await db.SaveChangesAsync(CancellationToken.None);
            }
            finally
            {
                db.EnforceWriteScope = enforce;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to persist execution status for Lua script {Id}", script.Id);
        }
    }

    private async Task EnsureUiRegistryInitializedAsync(CancellationToken cancellationToken)
    {
        if (_uiInitialized) return;

        await _uiInitLock.WaitAsync(cancellationToken);
        try
        {
            if (_uiInitialized) return;

            List<LuaScriptRecord> uiScripts;
            // The registry serves every organisation: load all scripts, filter per caller when listing.
            await using (var scope = _scopeFactory.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                // Oldest save first, so that within one organisation the last saved script keeps a shared id, as at runtime.
                uiScripts = await db.LuaScripts.AsNoTracking().IgnoreQueryFilters()
                    .Where(s => s.IsActive && s.TriggerType == LuaScriptTriggerType.UiExtension)
                    .OrderBy(s => s.UpdatedAt)
                    .ToListAsync(cancellationToken);
            }

            foreach (var script in uiScripts)
            {
                await RegisterUiExtensionsAsync(script, cancellationToken);
            }
            _uiInitialized = true;
        }
        finally
        {
            _uiInitLock.Release();
        }
    }

    private async Task RefreshUiRegistrationsAsync(LuaScriptRecord script, CancellationToken cancellationToken)
    {
        RemoveUiRegistrations(script.Id);
        if (_uiInitialized && script.IsActive && script.TriggerType == LuaScriptTriggerType.UiExtension)
        {
            await RegisterUiExtensionsAsync(script, cancellationToken);
        }
    }

    private async Task RegisterUiExtensionsAsync(LuaScriptRecord script, CancellationToken cancellationToken)
    {
        // Registration only needs the ui.register calls: run it dry (in its owner's scope) so the script's
        // writes are not applied every time the registry is (re)built. No run-as admission here: the recorded
        // writes are discarded, and every invocation of an action is admitted on its own.
        await using var scope = CreateOwnerScope(script.OrganizationId);
        var result = await DryRunAsync(scope.ServiceProvider, script.Code, null, cancellationToken);
        if (!result.Success)
        {
            _logger.LogWarning("UI extension script '{Name}' ({Id}) failed to register: {Error}", script.Name, script.Id, result.Error);
            return;
        }

        foreach (var ext in result.UiExtensions)
        {
            // Ids are per owner: another organisation's (or a global) extension with the same id is a separate entry.
            _uiRegistry[(script.OrganizationId, ext.Id.ToLowerInvariant())] = (ext, script.Id, script.OrganizationId);
        }
    }

    private void RemoveUiRegistrations(Guid scriptId)
    {
        foreach (var kv in _uiRegistry.Where(kv => kv.Value.ScriptId == scriptId).ToList())
        {
            _uiRegistry.TryRemove(kv);
        }
    }
}
