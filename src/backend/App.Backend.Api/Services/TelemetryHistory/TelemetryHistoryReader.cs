namespace App.Backend.Api.Services.TelemetryHistory;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>Reads the persisted per-minute telemetry history (tenant-filtered context) merged with unflushed minutes.</summary>
public interface ITelemetryHistoryReader
{
    /// <summary>Minute aggregates of one station metric since <paramref name="since"/>, oldest first.</summary>
    Task<List<StationTelemetryMinute>> GetMinutesAsync(Guid machineId, string metric, DateTimeOffset since, CancellationToken cancellationToken = default);

    /// <summary>Metrics with history since <paramref name="since"/> and their number of minutes.</summary>
    Task<Dictionary<string, int>> GetMetricMinuteCountsAsync(Guid machineId, DateTimeOffset since, CancellationToken cancellationToken = default);

    /// <summary>Per station: lowest and highest value of <paramref name="metric"/> since <paramref name="since"/> (counter ranges, e.g. machine hours).</summary>
    Task<Dictionary<Guid, (double Min, double Max)>> GetRangesAsync(IReadOnlyCollection<Guid> machineIds, string metric, DateTimeOffset since, CancellationToken cancellationToken = default);
}

/// <inheritdoc cref="ITelemetryHistoryReader"/>
public sealed class TelemetryHistoryReader : ITelemetryHistoryReader
{
    /// <summary>Longest series returned (one point per minute: 7 days).</summary>
    public const int MaxMinutes = 7 * 24 * 60;

    private readonly AppDbContext _db;
    private readonly IPendingTelemetryHistory? _pending;

    public TelemetryHistoryReader(AppDbContext db, IPendingTelemetryHistory? pending = null)
    {
        _db = db;
        _pending = pending;
    }

    public async Task<List<StationTelemetryMinute>> GetMinutesAsync(Guid machineId, string metric, DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        var stored = await _db.StationTelemetryMinutes.AsNoTracking()
            .Where(m => m.MachineId == machineId && m.Metric == metric && m.BucketStart >= since)
            .OrderByDescending(m => m.BucketStart)
            .Take(MaxMinutes)
            .ToListAsync(cancellationToken);
        var byMinute = stored.ToDictionary(m => m.BucketStart);
        foreach (var pending in _pending?.Pending(machineId, metric) ?? Array.Empty<StationTelemetryMinute>())
        {
            if (pending.BucketStart < since) continue;
            if (byMinute.TryGetValue(pending.BucketStart, out var row)) TelemetryHistoryRecorder.Merge(row, pending);
            else byMinute[pending.BucketStart] = pending;
        }
        return byMinute.Values.OrderBy(m => m.BucketStart).TakeLast(MaxMinutes).ToList();
    }

    public async Task<Dictionary<string, int>> GetMetricMinuteCountsAsync(Guid machineId, DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        var counts = await _db.StationTelemetryMinutes.AsNoTracking()
            .Where(m => m.MachineId == machineId && m.BucketStart >= since)
            .GroupBy(m => m.Metric)
            .Select(g => new { Metric = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Metric, x => x.Count, StringComparer.OrdinalIgnoreCase, cancellationToken);
        foreach (var pending in (_pending?.Pending(machineId) ?? Array.Empty<StationTelemetryMinute>()).Where(p => p.BucketStart >= since))
        {
            counts[pending.Metric] = counts.TryGetValue(pending.Metric, out var c) ? c + 1 : 1;
        }
        return counts;
    }

    public async Task<Dictionary<Guid, (double Min, double Max)>> GetRangesAsync(IReadOnlyCollection<Guid> machineIds, string metric, DateTimeOffset since, CancellationToken cancellationToken = default)
    {
        if (machineIds.Count == 0) return new();
        var ids = machineIds.ToList();
        var rows = await _db.StationTelemetryMinutes.AsNoTracking()
            .Where(m => ids.Contains(m.MachineId) && m.Metric == metric && m.BucketStart >= since)
            .GroupBy(m => m.MachineId)
            .Select(g => new { MachineId = g.Key, Min = g.Min(m => m.Min), Max = g.Max(m => m.Max) })
            .ToListAsync(cancellationToken);
        return rows.ToDictionary(r => r.MachineId, r => (r.Min, r.Max));
    }
}
