namespace Heimdall.Backend.Api.Services;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Contracts.Telemetry;
using Heimdall.Shared.Data;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// When a PLC source's station fields stop counting: after <see cref="MissedReports"/> of its own report intervals (the
/// gap between its last two blocks here), never less than that many PLC keep-alive intervals (an unchanged block is
/// forwarded only once per keep-alive) and never more than <see cref="StationTelemetrySnapshot.SourceExpiry"/>. A source
/// seen once has no interval yet and uses <see cref="Fallback"/>. Settings: <c>Telemetry:Station:SourceStaleMissedReports</c>
/// (3), <c>Telemetry:Station:SourceStaleSeconds</c> (a fixed window for every source instead) and
/// <c>Telemetry:PlcMemory:KeepAliveSeconds</c> (10).
/// </summary>
public sealed record StationSourceStaleness
{
    public int MissedReports { get; init; } = 3;
    /// <summary>Shortest report interval counted (the PLC keep-alive).</summary>
    public TimeSpan MinimumInterval { get; init; } = TimeSpan.FromSeconds(10);
    /// <summary>Window of a source whose interval is not known yet.</summary>
    public TimeSpan Fallback { get; init; } = TimeSpan.FromSeconds(60);
    /// <summary>Fixed window for every source (<c>Telemetry:Station:SourceStaleSeconds</c>); null for per-source windows.</summary>
    public TimeSpan? FixedWindow { get; init; }

    public static StationSourceStaleness Default { get; } = new();

    public static StationSourceStaleness FromConfiguration(IConfiguration? configuration)
    {
        if (configuration == null) return Default;
        var missed = configuration.GetValue<int?>("Telemetry:Station:SourceStaleMissedReports") ?? Default.MissedReports;
        var keepAlive = configuration.GetValue<double?>("Telemetry:PlcMemory:KeepAliveSeconds") ?? 10;
        var fixedSeconds = configuration.GetValue<double?>("Telemetry:Station:SourceStaleSeconds");
        missed = Math.Max(1, missed);
        keepAlive = keepAlive > 0 ? keepAlive : 10;
        return new StationSourceStaleness
        {
            MissedReports = missed,
            MinimumInterval = TimeSpan.FromSeconds(keepAlive),
            Fallback = TimeSpan.FromSeconds(Math.Max(60, keepAlive * missed)),
            FixedWindow = fixedSeconds is > 0 ? TimeSpan.FromSeconds(fixedSeconds.Value) : null
        };
    }

    /// <summary>How long a source with the given report interval (seconds; null: not known) keeps its fields.</summary>
    public TimeSpan StaleAfter(double? intervalSeconds)
    {
        if (FixedWindow is { } fixedWindow) return fixedWindow;
        if (intervalSeconds is not > 0) return Fallback;
        var interval = TimeSpan.FromSeconds(Math.Max(intervalSeconds.Value, MinimumInterval.TotalSeconds));
        var window = interval * MissedReports;
        return window > StationTelemetrySnapshot.SourceExpiry ? StationTelemetrySnapshot.SourceExpiry : window;
    }
}

/// <summary>What a station broadcast names the station by.</summary>
public sealed record StationIdentity(Guid Id, string? OrganizationId, string Handle, string Name);

/// <summary>Striped per-station locks for the snapshot read-merge-write (this process only).</summary>
public static class StationSnapshotLocks
{
    private static readonly SemaphoreSlim[] Locks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public static SemaphoreSlim For(Guid machineId) => Locks[(machineId.GetHashCode() & int.MaxValue) % Locks.Length];
}

/// <summary>The SignalR station events built from a station snapshot.</summary>
public static class StationTelemetryBroadcasts
{
    /// <summary>
    /// <c>StationOscillationReceived</c> with <paramref name="sample"/>'s dynamics (null: every quantity null, the source
    /// reports none any more) and the PLC <paramref name="source"/> they come from.
    /// </summary>
    public static Task OscillationAsync(IMaintenanceClient clients, StationIdentity station, StationTelemetrySnapshot? sample, string source, DateTimeOffset sampleTime)
    {
        var stationId = station.Id.ToString();
        return clients.StationOscillationReceived(stationId, new StationOscillationBroadcastDto
        {
            StationId = stationId,
            Handle = station.Handle,
            Source = source,
            VibrationMmS = sample?.VibrationMmS,
            SpindleRpm = sample?.SpindleRpm,
            CycleTimeMs = sample?.CycleTimeMs,
            PowerKw = sample?.PowerKw,
            TemperatureC = sample?.TemperatureC,
            FrequencyHz = sample?.FrequencyHz,
            OperationalStatus = sample?.OperationalStatus,
            Timestamp = sampleTime.ToUnixTimeMilliseconds()
        });
    }

    /// <summary><c>StationTelemetryReceived</c>: the merged <paramref name="snapshot"/>'s production values.</summary>
    public static Task KpiAsync(IMaintenanceClient clients, StationIdentity station, StationTelemetrySnapshot snapshot)
    {
        var stationId = station.Id.ToString();
        return clients.StationTelemetryReceived(stationId, new StationTelemetryBroadcastDto
        {
            StationId = stationId,
            Handle = station.Handle,
            Name = station.Name,
            Oee = snapshot.EffectiveOee,
            Availability = snapshot.Availability,
            Performance = snapshot.Performance,
            Quality = snapshot.EffectiveQuality,
            Yield = snapshot.Yield,
            PartsPerHour = snapshot.PartsPerHour,
            TargetPartsPerHour = snapshot.TargetPartsPerHour,
            CycleTimeSeconds = snapshot.EffectiveCycleTimeSeconds,
            TargetCycleTimeSeconds = snapshot.TargetCycleTimeSeconds,
            TotalPartsProduced = snapshot.TotalPartsProduced,
            ScrapParts = snapshot.ScrapParts,
            OperationalStatus = snapshot.OperationalStatus,
            LastTelemetryAt = snapshot.LastTelemetryAt
        });
    }

    /// <summary>
    /// The events for a source that no longer reports: an all-null oscillation sample for it when it cleared a dynamics
    /// field, the merged snapshot when it cleared a production field.
    /// </summary>
    public static async Task SourceGoneAsync(IHubContext<MaintenanceHub, IMaintenanceClient> hub, StationIdentity station,
        StationTelemetrySnapshot snapshot, ExpiredStationSource removed, DateTimeOffset at)
    {
        var clients = MaintenanceHubGroups.ForStation(hub.Clients, station.OrganizationId, station.Id);
        if (removed.Cleared.Any(StationTelemetrySnapshot.IsDynamicsField)) await OscillationAsync(clients, station, null, removed.Source, at);
        if (removed.Cleared.Any(StationTelemetrySnapshot.IsProductionField)) await KpiAsync(clients, station, snapshot);
    }
}

/// <summary>The stations whose snapshot holds PLC sources (this process): what <see cref="StationSourceExpiryService"/> sweeps.</summary>
public sealed class StationSourceRegistry
{
    /// <summary>The process-wide registry used by ingestion and the sweep unless another one is injected.</summary>
    public static StationSourceRegistry Shared { get; } = new();

    private readonly ConcurrentDictionary<Guid, StationIdentity> _stations = new();

    public void Track(StationIdentity station) => _stations[station.Id] = station;

    public void Forget(Guid machineId) => _stations.TryRemove(machineId, out _);

    public IReadOnlyList<StationIdentity> Stations => _stations.Values.ToList();
}

/// <summary>
/// Clears the station fields of PLC sources that stopped reporting (agent gone, block removed from its configuration):
/// every <see cref="Interval"/> it expires the stale sources of each tracked station's snapshot
/// (<see cref="StationTelemetrySnapshot.ExpireStaleSources"/>, window <see cref="StationSourceStaleness"/>), stores the
/// snapshot and broadcasts the clear, so open pages show no data instead of the last values. At start it tracks every
/// station bound to a controller, so snapshots written before a restart are swept too.
/// </summary>
public sealed class StationSourceExpiryService : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    // The DbContext factory is registered scoped, so this singleton resolves it in a scope of its own.
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ICacheService? _cache;
    private readonly IHubContext<MaintenanceHub, IMaintenanceClient>? _hub;
    private readonly StationSourceRegistry _registry;
    private readonly StationSourceStaleness _staleness;
    private readonly TimeProvider _clock;
    private readonly ILogger<StationSourceExpiryService> _logger;

    public StationSourceExpiryService(
        IServiceScopeFactory scopeFactory,
        ILogger<StationSourceExpiryService> logger,
        IConfiguration? configuration = null,
        ICacheService? cache = null,
        IHubContext<MaintenanceHub, IMaintenanceClient>? hub = null,
        StationSourceRegistry? registry = null,
        TimeProvider? clock = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _cache = cache;
        _hub = hub;
        _registry = registry ?? StationSourceRegistry.Shared;
        _staleness = StationSourceStaleness.FromConfiguration(configuration);
        _clock = clock ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (_cache == null) return;
        try
        {
            await TrackBoundStationsAsync(stoppingToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Loading the stations to sweep for stale PLC sources failed; only stations reporting from now on are swept");
        }

        using var timer = new PeriodicTimer(Interval, _clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                await SweepAsync(stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Stale PLC source sweep failed");
            }
        }
    }

    /// <summary>Tracks every station bound to a controller (the ones a PLC block can be attributed to).</summary>
    public async Task TrackBoundStationsAsync(CancellationToken cancellationToken = default)
    {
        using var scope = _scopeFactory.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken);
        var machines = await db.Machines
            .Where(m => m.StationControllers.Any())
            .ToListAsync(cancellationToken);
        foreach (var m in machines)
        {
            _registry.Track(new StationIdentity(m.Id, m.OrganizationId, TelemetryIngestionService.StationHandle(m), m.DisplayName ?? m.Name));
        }
    }

    /// <summary>One sweep; returns the number of sources expired.</summary>
    public async Task<int> SweepAsync(CancellationToken cancellationToken = default)
    {
        if (_cache == null) return 0;
        var now = _clock.GetUtcNow();
        var expiredCount = 0;
        foreach (var station in _registry.Stations)
        {
            cancellationToken.ThrowIfCancellationRequested();
            StationTelemetrySnapshot? snapshot;
            List<ExpiredStationSource> expired;
            var stationLock = StationSnapshotLocks.For(station.Id);
            await stationLock.WaitAsync(cancellationToken);
            try
            {
                snapshot = await _cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(station.Id));
                if (snapshot == null)
                {
                    _registry.Forget(station.Id);
                    continue;
                }
                expired = snapshot.ExpireStaleSources(now, _staleness);
                if (expired.Count > 0) await _cache.SetAsync(StationTelemetryStore.Key(station.Id), snapshot, StationTelemetryStore.Retention);
                if (snapshot.Sources == null || snapshot.Sources.Count == 0) _registry.Forget(station.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Expiring stale PLC sources of station {Machine} failed", station.Id);
                continue;
            }
            finally
            {
                stationLock.Release();
            }

            foreach (var source in expired)
            {
                expiredCount++;
                _logger.LogInformation("Station {Machine}: PLC source {Source} has not reported for longer than its window; {Fields} shown as no data",
                    station.Id, source.Source, source.Cleared.Count == 0 ? "nothing" : string.Join(", ", source.Cleared));
                if (_hub == null) continue;
                try
                {
                    await StationTelemetryBroadcasts.SourceGoneAsync(_hub, station, snapshot, source, now);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Broadcasting the stale PLC source of station {Machine} failed", station.Id);
                }
            }
        }
        return expiredCount;
    }
}
