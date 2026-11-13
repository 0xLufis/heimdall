namespace App.Backend.Api.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Station arrivals as all backend instances together saw them.</summary>
public interface IStationFreshnessView
{
    /// <summary>
    /// This instance's arrivals merged with the shared ones: the newest arrival time, and the
    /// sample interval learned from more gaps. Null when nobody saw the station.
    /// </summary>
    Task<StationArrivals?> GetAsync(Guid stationId, CancellationToken cancellationToken = default);

    /// <summary><see cref="GetAsync"/> for several stations (shared entries read in parallel).</summary>
    Task<IReadOnlyDictionary<Guid, StationArrivals>> GetManyAsync(IEnumerable<Guid> stationIds, CancellationToken cancellationToken = default);
}

/// <summary>
/// Shares the per-instance arrival map (<see cref="StationFreshnessTracker"/>) through the
/// distributed cache. Every <see cref="PublishInterval"/> the stations that received blocks since the
/// last publish are written as one small entry each (<c>freshness:station:{id}</c>, expiring after
/// <see cref="StationFreshnessTracker.Retention"/>): one write per active station per interval, never
/// per block. Reads go straight to the distributed cache (not the 1-minute L1 copy of
/// <see cref="ICacheService"/>), so another instance's arrivals are at most one publish interval old.
/// When the distributed cache is unreachable, only the local map is used.
/// </summary>
public sealed class SharedStationFreshness : BackgroundService, IStationFreshnessView
{
    public static readonly TimeSpan PublishInterval = TimeSpan.FromSeconds(5);

    public static string Key(Guid stationId) => $"freshness:station:{stationId:D}";

    private sealed record SharedEntry(DateTimeOffset LastArrivalAt, double? SampleIntervalSeconds, int GapCount);

    private readonly StationFreshnessTracker _local;
    private readonly IDistributedCache? _distributed;
    private readonly ILogger<SharedStationFreshness> _logger;
    private readonly TimeProvider _clock;

    public SharedStationFreshness(ILogger<SharedStationFreshness> logger, IDistributedCache? distributed = null,
        StationFreshnessTracker? local = null, TimeProvider? clock = null)
    {
        _logger = logger;
        _distributed = distributed;
        _local = local ?? StationFreshnessTracker.Shared;
        _clock = clock ?? TimeProvider.System;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(PublishInterval, _clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await PublishAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Writes the stations that changed since the last publish; returns how many.</summary>
    public async Task<int> PublishAsync(CancellationToken cancellationToken = default)
    {
        if (_distributed == null) return 0;
        var changed = _local.DrainChanged();
        var written = 0;
        foreach (var stationId in changed)
        {
            if (_local.Get(stationId) is not { } arrivals) continue;
            try
            {
                var json = JsonSerializer.Serialize(new SharedEntry(arrivals.LastArrivalAt, arrivals.SampleInterval?.TotalSeconds, arrivals.GapCount));
                await _distributed.SetStringAsync(Key(stationId), json,
                    new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = StationFreshnessTracker.Retention }, cancellationToken);
                written++;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogDebug(ex, "Could not publish freshness of {Station}", stationId);
            }
        }
        return written;
    }

    public async Task<StationArrivals?> GetAsync(Guid stationId, CancellationToken cancellationToken = default) =>
        Merge(_local.Get(stationId), await ReadSharedAsync(stationId, cancellationToken));

    public async Task<IReadOnlyDictionary<Guid, StationArrivals>> GetManyAsync(IEnumerable<Guid> stationIds, CancellationToken cancellationToken = default)
    {
        var ids = stationIds.Distinct().ToList();
        var shared = await Task.WhenAll(ids.Select(id => ReadSharedAsync(id, cancellationToken)));
        var result = new Dictionary<Guid, StationArrivals>();
        for (var i = 0; i < ids.Count; i++)
        {
            if (Merge(_local.Get(ids[i]), shared[i]) is { } merged) result[ids[i]] = merged;
        }
        return result;
    }

    private async Task<StationArrivals?> ReadSharedAsync(Guid stationId, CancellationToken cancellationToken)
    {
        if (_distributed == null) return null;
        try
        {
            var json = await _distributed.GetStringAsync(Key(stationId), cancellationToken);
            if (string.IsNullOrEmpty(json)) return null;
            var entry = JsonSerializer.Deserialize<SharedEntry>(json);
            return entry == null ? null : new StationArrivals(entry.LastArrivalAt,
                entry.SampleIntervalSeconds is { } s && s > 0 ? TimeSpan.FromSeconds(s) : null, entry.GapCount);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not read shared freshness of {Station}", stationId);
            return null;
        }
    }

    /// <summary>Newest arrival wins; the interval comes from the side that learned it from more gaps (local on a tie).</summary>
    public static StationArrivals? Merge(StationArrivals? local, StationArrivals? shared)
    {
        if (local is not { } l) return shared;
        if (shared is not { } r) return local;
        var last = l.LastArrivalAt >= r.LastArrivalAt ? l.LastArrivalAt : r.LastArrivalAt;
        var (interval, gaps) = (l.SampleInterval != null && l.GapCount >= r.GapCount) || r.SampleInterval == null
            ? (l.SampleInterval, l.GapCount)
            : (r.SampleInterval, r.GapCount);
        return new StationArrivals(last, interval, gaps);
    }
}
