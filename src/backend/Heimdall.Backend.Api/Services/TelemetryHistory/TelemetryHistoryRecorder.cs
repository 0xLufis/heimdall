namespace Heimdall.Backend.Api.Services.TelemetryHistory;

using System.Globalization;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Persists station telemetry history as per-station, per-metric, per-minute aggregates
/// (<see cref="StationTelemetryMinute"/>: count, sum, min, max, last). Samples are aggregated in
/// memory on the ingestion path (no I/O per sample); completed minutes are upserted every
/// <see cref="FlushInterval"/> in batches (PostgreSQL <c>INSERT ... ON CONFLICT DO UPDATE</c> that
/// merges, so late samples and several instances add up instead of overwriting). Rows older than
/// <c>Telemetry:HistoryRetentionDays</c> (default <see cref="DefaultRetentionDays"/>) are deleted hourly.
/// </summary>
public sealed class TelemetryHistoryRecorder : BackgroundService, IStationTelemetrySink, IPendingTelemetryHistory
{
    public static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan RetentionSweepInterval = TimeSpan.FromHours(1);
    public const int DefaultRetentionDays = 30;
    public const string RetentionConfigKey = "Telemetry:HistoryRetentionDays";
    public const int DefaultQuarantineRetentionDays = 14;
    public const string QuarantineRetentionConfigKey = "Telemetry:QuarantineRetentionDays";
    /// <summary>Unflushed buckets kept at most (back-pressure when the database is unreachable).</summary>
    public const int MaxPendingBuckets = 200_000;
    private const int UpsertBatchSize = 500;

    private sealed class Bucket
    {
        public required StationTelemetryMinute Row { get; init; }
    }

    private readonly ConcurrentDictionary<(Guid Machine, string Metric, DateTimeOffset Minute), Bucket> _pending = new();
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<TelemetryHistoryRecorder> _logger;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _retention;
    private readonly TimeSpan _quarantineRetention;
    private DateTimeOffset _lastRetentionSweep;
    private long _droppedSamples;

    public TelemetryHistoryRecorder(IServiceScopeFactory scopeFactory, ILogger<TelemetryHistoryRecorder> logger, IConfiguration? configuration = null, TimeProvider? clock = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        var days = int.TryParse(configuration?[RetentionConfigKey], out var configured) && configured > 0 ? configured : DefaultRetentionDays;
        _retention = TimeSpan.FromDays(days);
        var quarantineDays = int.TryParse(configuration?[QuarantineRetentionConfigKey], out var q) && q > 0 ? q : DefaultQuarantineRetentionDays;
        _quarantineRetention = TimeSpan.FromDays(quarantineDays);
    }

    /// <summary>Start of the minute containing <paramref name="at"/> (UTC).</summary>
    public static DateTimeOffset MinuteOf(DateTimeOffset at)
    {
        var utc = at.ToUniversalTime();
        return new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, TimeSpan.Zero);
    }

    public ValueTask OnSampleAsync(StationTelemetrySample sample, CancellationToken cancellationToken = default)
    {
        var minute = MinuteOf(sample.SampledAt);
        foreach (var (metric, value) in sample.Metrics)
        {
            if (!double.IsFinite(value) || metric.Length > 64) continue;
            var key = (sample.MachineId, metric, minute);
            if (!_pending.TryGetValue(key, out var bucket))
            {
                if (_pending.Count >= MaxPendingBuckets)
                {
                    if (Interlocked.Increment(ref _droppedSamples) % 10_000 == 1)
                        _logger.LogWarning("Telemetry history backlog full ({Max} buckets): dropping samples until the next flush succeeds.", MaxPendingBuckets);
                    continue;
                }
                bucket = _pending.GetOrAdd(key, _ => new Bucket
                {
                    Row = new StationTelemetryMinute
                    {
                        MachineId = sample.MachineId,
                        Metric = metric,
                        BucketStart = minute,
                        OrganizationId = sample.OrganizationId,
                        Min = value,
                        Max = value,
                        Last = value,
                        LastAt = sample.SampledAt
                    }
                });
            }
            lock (bucket)
            {
                var row = bucket.Row;
                row.SampleCount++;
                row.Sum += value;
                row.Min = row.SampleCount == 1 ? value : Math.Min(row.Min, value);
                row.Max = row.SampleCount == 1 ? value : Math.Max(row.Max, value);
                if (sample.SampledAt >= row.LastAt) { row.Last = value; row.LastAt = sample.SampledAt; }
            }
        }
        return ValueTask.CompletedTask;
    }

    public IReadOnlyList<StationTelemetryMinute> Pending(Guid machineId, string? metric = null)
    {
        var result = new List<StationTelemetryMinute>();
        foreach (var (key, bucket) in _pending)
        {
            if (key.Machine != machineId || (metric != null && !string.Equals(key.Metric, metric, StringComparison.OrdinalIgnoreCase))) continue;
            lock (bucket) result.Add(Copy(bucket.Row));
        }
        return result;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(FlushInterval, _clock);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunOnceAsync(includeOpenMinute: false, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Host shutdown.
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await RunOnceAsync(includeOpenMinute: true, cancellationToken);
    }

    /// <summary>Flushes completed (or all) minutes and runs the hourly retention sweep. Returns the rows written.</summary>
    public async Task<int> RunOnceAsync(bool includeOpenMinute = false, CancellationToken cancellationToken = default)
    {
        var written = 0;
        try
        {
            written = await FlushAsync(includeOpenMinute, cancellationToken);
            var now = _clock.GetUtcNow();
            if (now - _lastRetentionSweep >= RetentionSweepInterval)
            {
                await DeleteExpiredAsync(now - _retention, cancellationToken);
                await DeleteExpiredQuarantineAsync(now - _quarantineRetention, cancellationToken);
                _lastRetentionSweep = now;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Telemetry history flush failed; {Count} buckets stay pending", _pending.Count);
        }
        return written;
    }

    private async Task<int> FlushAsync(bool includeOpenMinute, CancellationToken cancellationToken)
    {
        var currentMinute = MinuteOf(_clock.GetUtcNow());
        var rows = new List<StationTelemetryMinute>();
        foreach (var key in _pending.Keys)
        {
            if (!includeOpenMinute && key.Minute >= currentMinute) continue;
            if (_pending.TryRemove(key, out var bucket))
            {
                lock (bucket) rows.Add(bucket.Row);
            }
        }
        if (rows.Count == 0) return 0;

        // Rows written or given up on; on a failure only the others go back to the queue, since the upsert adds up and
        // writing a row twice would count its samples twice.
        var settled = new HashSet<StationTelemetryMinute>(ReferenceEqualityComparer.Instance);
        try
        {
            using var scope = _scopeFactory.CreateScope();
            await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken);
            if (db.Database.IsRelational())
            {
                var written = 0;
                foreach (var batch in rows.Chunk(UpsertBatchSize))
                {
                    written += await UpsertBatchAsync(db, batch, settled, cancellationToken);
                }
                return written;
            }

            await UpsertTrackedAsync(db, rows, cancellationToken);
            return rows.Count;
        }
        catch
        {
            // Put the rows back (merged with whatever arrived meanwhile) so nothing is lost on a transient failure.
            foreach (var row in rows.Where(r => !settled.Contains(r))) Requeue(row);
            throw;
        }
    }

    /// <summary>
    /// Writes one batch. When the database refuses it (not a connection problem), the rows are written one by one and the
    /// ones it refuses are dropped and logged: a minute that can never be written must neither hold back the others nor
    /// stay in memory for ever. Returns the rows written; written and dropped rows are added to <paramref name="settled"/>.
    /// </summary>
    private async Task<int> UpsertBatchAsync(AppDbContext db, StationTelemetryMinute[] batch, HashSet<StationTelemetryMinute> settled, CancellationToken cancellationToken)
    {
        try
        {
            await UpsertSqlAsync(db, batch, cancellationToken);
            settled.UnionWith(batch);
            return batch.Length;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !HistoryUpsert.IsTransient(ex))
        {
            var written = 0;
            Exception? refusal = null;
            foreach (var row in batch)
            {
                try
                {
                    await UpsertSqlAsync(db, new[] { row }, cancellationToken);
                    written++;
                }
                catch (Exception rowEx) when (rowEx is not OperationCanceledException && !HistoryUpsert.IsTransient(rowEx))
                {
                    refusal ??= rowEx;
                }
                settled.Add(row);
            }
            if (refusal != null)
            {
                _logger.LogWarning(refusal, "Dropped {Count} telemetry history minutes the database refuses", batch.Length - written);
            }
            return written;
        }
    }

    private void Requeue(StationTelemetryMinute row)
    {
        // Older than the history keeps: it would be deleted anyway (a database that was unreachable for that long).
        if (row.BucketStart < _clock.GetUtcNow() - _retention) return;
        var bucket = _pending.GetOrAdd((row.MachineId, row.Metric, row.BucketStart), _ => new Bucket
        {
            Row = new StationTelemetryMinute { MachineId = row.MachineId, Metric = row.Metric, BucketStart = row.BucketStart, OrganizationId = row.OrganizationId }
        });
        lock (bucket) Merge(bucket.Row, row);
    }

    private static async Task UpsertSqlAsync(AppDbContext db, StationTelemetryMinute[] batch, CancellationToken cancellationToken)
    {
        var entityType = db.Model.FindEntityType(typeof(StationTelemetryMinute))!;
        var schema = entityType.GetSchema();
        var table = (schema == null ? string.Empty : $"\"{schema}\".") + $"\"{entityType.GetTableName()}\"";
        var sql = new StringBuilder($"INSERT INTO {table} AS t (machine_id, metric, bucket_start, organization_id, sample_count, sum, min, max, last, last_at) VALUES ");
        var parameters = new List<Npgsql.NpgsqlParameter>();
        for (var i = 0; i < batch.Length; i++)
        {
            var r = batch[i];
            var p = parameters.Count;
            if (i > 0) sql.Append(',');
            sql.Append(CultureInfo.InvariantCulture, $"({{{p}}},{{{p + 1}}},{{{p + 2}}},{{{p + 3}}},{{{p + 4}}},{{{p + 5}}},{{{p + 6}}},{{{p + 7}}},{{{p + 8}}},{{{p + 9}}})");
            parameters.AddRange(new[]
            {
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Uuid, r.MachineId),
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Varchar, r.Metric),
                HistoryUpsert.Time(r.BucketStart),
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Varchar, r.OrganizationId),
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Integer, r.SampleCount),
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Double, r.Sum),
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Double, r.Min),
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Double, r.Max),
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Double, r.Last),
                HistoryUpsert.Time(r.LastAt)
            });
        }
        sql.Append(" ON CONFLICT (machine_id, metric, bucket_start) DO UPDATE SET " +
                   "sample_count = t.sample_count + EXCLUDED.sample_count, sum = t.sum + EXCLUDED.sum, " +
                   "min = LEAST(t.min, EXCLUDED.min), max = GREATEST(t.max, EXCLUDED.max), " +
                   "last = CASE WHEN EXCLUDED.last_at >= t.last_at THEN EXCLUDED.last ELSE t.last END, " +
                   "last_at = GREATEST(t.last_at, EXCLUDED.last_at)");
        await db.Database.ExecuteSqlRawAsync(sql.ToString(), parameters, cancellationToken);
    }

    private static async Task UpsertTrackedAsync(AppDbContext db, List<StationTelemetryMinute> rows, CancellationToken cancellationToken)
    {
        foreach (var row in rows)
        {
            var existing = await db.StationTelemetryMinutes.IgnoreQueryFilters()
                .FirstOrDefaultAsync(m => m.MachineId == row.MachineId && m.Metric == row.Metric && m.BucketStart == row.BucketStart, cancellationToken);
            if (existing == null) db.StationTelemetryMinutes.Add(Copy(row));
            else Merge(existing, row);
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task DeleteExpiredAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken);
        if (db.Database.IsRelational())
        {
            var deleted = await db.StationTelemetryMinutes.IgnoreQueryFilters().Where(m => m.BucketStart < cutoff).ExecuteDeleteAsync(cancellationToken);
            if (deleted > 0) _logger.LogInformation("Deleted {Count} telemetry history minutes older than {Cutoff:O}", deleted, cutoff);
        }
        else
        {
            db.StationTelemetryMinutes.RemoveRange(await db.StationTelemetryMinutes.IgnoreQueryFilters().Where(m => m.BucketStart < cutoff).ToListAsync(cancellationToken));
            await db.SaveChangesAsync(cancellationToken);
        }
    }

    /// <summary>
    /// Malformed-payload quarantine records older than <c>Telemetry:QuarantineRetentionDays</c> (default 14)
    /// go with the same hourly sweep: the table is fed by whatever reaches the broker and must not grow forever.
    /// </summary>
    private async Task DeleteExpiredQuarantineAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken);
        int deleted;
        if (db.Database.IsRelational())
        {
            deleted = await db.MalformedTelemetryRecords.Where(r => r.QuarantinedAt < cutoff).ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            var expired = await db.MalformedTelemetryRecords.Where(r => r.QuarantinedAt < cutoff).ToListAsync(cancellationToken);
            db.MalformedTelemetryRecords.RemoveRange(expired);
            await db.SaveChangesAsync(cancellationToken);
            deleted = expired.Count;
        }
        if (deleted > 0) _logger.LogInformation("Deleted {Count} quarantined telemetry payloads older than {Cutoff:O}", deleted, cutoff);
    }

    internal static void Merge(StationTelemetryMinute target, StationTelemetryMinute source)
    {
        if (source.SampleCount == 0) return;
        if (target.SampleCount == 0)
        {
            target.Min = source.Min;
            target.Max = source.Max;
        }
        else
        {
            target.Min = Math.Min(target.Min, source.Min);
            target.Max = Math.Max(target.Max, source.Max);
        }
        target.SampleCount += source.SampleCount;
        target.Sum += source.Sum;
        if (source.LastAt >= target.LastAt) { target.Last = source.Last; target.LastAt = source.LastAt; }
    }

    internal static StationTelemetryMinute Copy(StationTelemetryMinute r) => new()
    {
        MachineId = r.MachineId,
        Metric = r.Metric,
        BucketStart = r.BucketStart,
        OrganizationId = r.OrganizationId,
        SampleCount = r.SampleCount,
        Sum = r.Sum,
        Min = r.Min,
        Max = r.Max,
        Last = r.Last,
        LastAt = r.LastAt
    };
}
