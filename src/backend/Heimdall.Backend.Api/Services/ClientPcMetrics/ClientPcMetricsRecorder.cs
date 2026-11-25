namespace Heimdall.Backend.Api.Services.ClientPcMetrics;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Services.TelemetryHistory;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Persists client PC resource history as one row per client PC and minute
/// (<see cref="ClientPcMetricMinute"/>: sum and count of CPU %, memory % and free disk bytes), built like
/// <see cref="TelemetryHistoryRecorder"/>: reports are aggregated in memory on the ingestion path (no I/O
/// per report); completed minutes are upserted every <see cref="FlushInterval"/> in batches (PostgreSQL
/// <c>INSERT ... ON CONFLICT DO UPDATE</c> that adds up, so late reports and several backend instances
/// merge). Rows older than <c>ClientPc:MetricHistoryRetentionDays</c> (default
/// <see cref="DefaultRetentionDays"/>) are deleted hourly.
/// </summary>
public sealed class ClientPcMetricsRecorder : BackgroundService, IClientPcMetricsSink, IPendingClientPcMetrics
{
    public static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(15);
    public static readonly TimeSpan RetentionSweepInterval = TimeSpan.FromHours(1);
    public const int DefaultRetentionDays = 30;
    public const string RetentionConfigKey = "ClientPc:MetricHistoryRetentionDays";
    /// <summary>Unflushed minutes kept at most (back-pressure when the database is unreachable).</summary>
    public const int MaxPendingMinutes = 100_000;
    private const int UpsertBatchSize = 500;

    private readonly ConcurrentDictionary<(Guid ClientPc, DateTimeOffset Minute), ClientPcMetricMinute> _pending = new();
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<ClientPcMetricsRecorder> _logger;
    private readonly TimeProvider _clock;
    private readonly TimeSpan _retention;
    private DateTimeOffset _lastRetentionSweep;
    private long _droppedSamples;

    public ClientPcMetricsRecorder(IServiceScopeFactory scopeFactory, ILogger<ClientPcMetricsRecorder> logger, IConfiguration? configuration = null, TimeProvider? clock = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
        _retention = TimeSpan.FromDays(RetentionDays(configuration));
    }

    /// <summary><c>ClientPc:MetricHistoryRetentionDays</c> when it is a positive whole number, else <see cref="DefaultRetentionDays"/>.</summary>
    public static int RetentionDays(IConfiguration? configuration) =>
        int.TryParse(configuration?[RetentionConfigKey], out var configured) && configured > 0 ? configured : DefaultRetentionDays;

    public void Record(Guid clientPcId, string? organizationId, DateTimeOffset receivedAt, ClientPcResourceSample sample)
    {
        if (sample.IsEmpty) return;
        // A report replayed long after it was collected: older than the history keeps.
        if (receivedAt < _clock.GetUtcNow() - _retention) return;
        var minute = TelemetryHistoryRecorder.MinuteOf(receivedAt);
        var key = (clientPcId, minute);
        if (!_pending.TryGetValue(key, out var row))
        {
            if (_pending.Count >= MaxPendingMinutes)
            {
                if (Interlocked.Increment(ref _droppedSamples) % 10_000 == 1)
                    _logger.LogWarning("Client PC metric history backlog full ({Max} minutes): dropping reports until the next flush succeeds.", MaxPendingMinutes);
                return;
            }
            row = _pending.GetOrAdd(key, _ => new ClientPcMetricMinute { ClientPcId = clientPcId, BucketStart = minute, OrganizationId = organizationId });
        }
        lock (row)
        {
            row.SampleCount++;
            if (sample.CpuPercent is { } cpu) { row.CpuSum += cpu; row.CpuCount++; }
            if (sample.MemoryPercent is { } memory) { row.MemorySum += memory; row.MemoryCount++; }
            if (sample.DiskFreeBytes is { } disk) { row.DiskFreeBytesSum += disk; row.DiskFreeCount++; }
        }
    }

    public IReadOnlyList<ClientPcMetricMinute> Pending(Guid clientPcId)
    {
        var result = new List<ClientPcMetricMinute>();
        foreach (var (key, row) in _pending)
        {
            if (key.ClientPc != clientPcId) continue;
            lock (row) result.Add(Copy(row));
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
                _lastRetentionSweep = now;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Client PC metric history flush failed; {Count} minutes stay pending", _pending.Count);
        }
        return written;
    }

    private async Task<int> FlushAsync(bool includeOpenMinute, CancellationToken cancellationToken)
    {
        var currentMinute = TelemetryHistoryRecorder.MinuteOf(_clock.GetUtcNow());
        var rows = new List<ClientPcMetricMinute>();
        foreach (var key in _pending.Keys)
        {
            if (!includeOpenMinute && key.Minute >= currentMinute) continue;
            if (_pending.TryRemove(key, out var row)) rows.Add(row);
        }
        if (rows.Count == 0) return 0;

        // Rows written or given up on; on a failure only the others go back to the queue, since the upsert adds up and
        // writing a row twice would count its reports twice.
        var settled = new HashSet<ClientPcMetricMinute>(ReferenceEqualityComparer.Instance);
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
    private async Task<int> UpsertBatchAsync(AppDbContext db, ClientPcMetricMinute[] batch, HashSet<ClientPcMetricMinute> settled, CancellationToken cancellationToken)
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
                _logger.LogWarning(refusal, "Dropped {Count} client PC metric minutes the database refuses", batch.Length - written);
            }
            return written;
        }
    }

    private void Requeue(ClientPcMetricMinute row)
    {
        // Older than the history keeps: it would be deleted anyway (a database that was unreachable for that long).
        if (row.BucketStart < _clock.GetUtcNow() - _retention) return;
        var target = _pending.GetOrAdd((row.ClientPcId, row.BucketStart), _ => new ClientPcMetricMinute
        {
            ClientPcId = row.ClientPcId,
            BucketStart = row.BucketStart,
            OrganizationId = row.OrganizationId
        });
        lock (target) Merge(target, row);
    }

    private static async Task UpsertSqlAsync(AppDbContext db, ClientPcMetricMinute[] batch, CancellationToken cancellationToken)
    {
        var entityType = db.Model.FindEntityType(typeof(ClientPcMetricMinute))!;
        var schema = entityType.GetSchema();
        var table = (schema == null ? string.Empty : $"\"{schema}\".") + $"\"{entityType.GetTableName()}\"";
        var sql = new StringBuilder($"INSERT INTO {table} AS t (client_pc_id, bucket_start, organization_id, sample_count, cpu_sum, cpu_count, memory_sum, memory_count, disk_free_bytes_sum, disk_free_count) VALUES ");
        var parameters = new List<Npgsql.NpgsqlParameter>();
        for (var i = 0; i < batch.Length; i++)
        {
            var r = batch[i];
            var p = parameters.Count;
            if (i > 0) sql.Append(',');
            sql.Append(CultureInfo.InvariantCulture, $"({{{p}}},{{{p + 1}}},{{{p + 2}}},{{{p + 3}}},{{{p + 4}}},{{{p + 5}}},{{{p + 6}}},{{{p + 7}}},{{{p + 8}}},{{{p + 9}}})");
            parameters.AddRange(new[]
            {
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Uuid, r.ClientPcId),
                HistoryUpsert.Time(r.BucketStart),
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Varchar, r.OrganizationId),
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Integer, r.SampleCount),
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Double, r.CpuSum),
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Integer, r.CpuCount),
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Double, r.MemorySum),
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Integer, r.MemoryCount),
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Double, r.DiskFreeBytesSum),
                HistoryUpsert.Value(NpgsqlTypes.NpgsqlDbType.Integer, r.DiskFreeCount)
            });
        }
        sql.Append(" ON CONFLICT (client_pc_id, bucket_start) DO UPDATE SET " +
                   "sample_count = t.sample_count + EXCLUDED.sample_count, " +
                   "cpu_sum = t.cpu_sum + EXCLUDED.cpu_sum, cpu_count = t.cpu_count + EXCLUDED.cpu_count, " +
                   "memory_sum = t.memory_sum + EXCLUDED.memory_sum, memory_count = t.memory_count + EXCLUDED.memory_count, " +
                   "disk_free_bytes_sum = t.disk_free_bytes_sum + EXCLUDED.disk_free_bytes_sum, disk_free_count = t.disk_free_count + EXCLUDED.disk_free_count");
        await db.Database.ExecuteSqlRawAsync(sql.ToString(), parameters, cancellationToken);
    }

    private static async Task UpsertTrackedAsync(AppDbContext db, List<ClientPcMetricMinute> rows, CancellationToken cancellationToken)
    {
        foreach (var row in rows)
        {
            var existing = await db.ClientPcMetricMinutes.IgnoreQueryFilters()
                .FirstOrDefaultAsync(m => m.ClientPcId == row.ClientPcId && m.BucketStart == row.BucketStart, cancellationToken);
            if (existing == null) db.ClientPcMetricMinutes.Add(Copy(row));
            else Merge(existing, row);
        }
        await db.SaveChangesAsync(cancellationToken);
    }

    private async Task DeleteExpiredAsync(DateTimeOffset cutoff, CancellationToken cancellationToken)
    {
        using var scope = _scopeFactory.CreateScope();
        await using var db = await scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync(cancellationToken);
        int deleted;
        if (db.Database.IsRelational())
        {
            deleted = await db.ClientPcMetricMinutes.IgnoreQueryFilters().Where(m => m.BucketStart < cutoff).ExecuteDeleteAsync(cancellationToken);
        }
        else
        {
            var expired = await db.ClientPcMetricMinutes.IgnoreQueryFilters().Where(m => m.BucketStart < cutoff).ToListAsync(cancellationToken);
            db.ClientPcMetricMinutes.RemoveRange(expired);
            await db.SaveChangesAsync(cancellationToken);
            deleted = expired.Count;
        }
        if (deleted > 0) _logger.LogInformation("Deleted {Count} client PC metric minutes older than {Cutoff:O}", deleted, cutoff);
    }

    internal static void Merge(ClientPcMetricMinute target, ClientPcMetricMinute source)
    {
        target.SampleCount += source.SampleCount;
        target.CpuSum += source.CpuSum;
        target.CpuCount += source.CpuCount;
        target.MemorySum += source.MemorySum;
        target.MemoryCount += source.MemoryCount;
        target.DiskFreeBytesSum += source.DiskFreeBytesSum;
        target.DiskFreeCount += source.DiskFreeCount;
    }

    internal static ClientPcMetricMinute Copy(ClientPcMetricMinute r) => new()
    {
        ClientPcId = r.ClientPcId,
        BucketStart = r.BucketStart,
        OrganizationId = r.OrganizationId,
        SampleCount = r.SampleCount,
        CpuSum = r.CpuSum,
        CpuCount = r.CpuCount,
        MemorySum = r.MemorySum,
        MemoryCount = r.MemoryCount,
        DiskFreeBytesSum = r.DiskFreeBytesSum,
        DiskFreeCount = r.DiskFreeCount
    };
}
