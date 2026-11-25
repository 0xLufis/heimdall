using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.ClientPcMetrics;
using Heimdall.Backend.Api.Services.TelemetryHistory;
using Heimdall.Contracts.Errors;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Controllers.V1;

public partial class ClientPcController
{
    /// <summary>Points <c>resolution=auto</c> returns at most (as the trend endpoint).</summary>
    public const int MetricsMaxAutoPoints = PredictiveMaintenanceService.TrendMaxAutoPoints;
    /// <summary>Longest window served per minute; longer <c>resolution=minute</c> requests are bucketed like <c>auto</c>.</summary>
    public static readonly TimeSpan MetricsMaxMinuteWindow = TimeSpan.FromDays(7);
    /// <summary>Longest window served at all; an earlier <c>from</c> is moved up to it.</summary>
    public static readonly TimeSpan MetricsMaxWindow = TimeSpan.FromDays(90);
    public static readonly TimeSpan MetricsDefaultWindow = TimeSpan.FromHours(24);

    /// <summary>
    /// The client PC's resource history (mean CPU %, memory %, free disk bytes) from the per-minute rows the
    /// agent's system-info reports are aggregated into, oldest first. Window <paramref name="from"/> (inclusive)
    /// to <paramref name="to"/> (exclusive), default the last 24 hours. <paramref name="resolution"/>:
    /// <c>auto</c> (default; at most <see cref="MetricsMaxAutoPoints"/> points, longer windows are bucketed to
    /// 5 min, 15 min, 1 h, 6 h or 1 d) or <c>minute</c>. Values the agent did not report are null; minutes
    /// without a report are absent. The returned <c>from</c> is moved up to now minus the retention
    /// (<c>retentionDays</c>, <c>ClientPc:MetricHistoryRetentionDays</c>): history before it is deleted, which a
    /// client must not show as minutes without a report. Same access as the client PC itself (tenant-scoped; 404 outside it).
    /// </summary>
    [HttpGet("{id:guid}/metrics")]
    public async Task<ActionResult<ClientPcMetricsDto>> GetMetrics(Guid id, [FromServices] Heimdall.Shared.Data.AppDbContext db,
        [FromQuery] DateTimeOffset? from = null, [FromQuery] DateTimeOffset? to = null, [FromQuery] string? resolution = null,
        [FromServices] IPendingClientPcMetrics? pending = null, [FromServices] IConfiguration? configuration = null,
        CancellationToken cancellationToken = default)
    {
        var mode = string.IsNullOrWhiteSpace(resolution) ? "auto" : resolution.Trim().ToLowerInvariant();
        if (mode is not ("auto" or "minute"))
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "resolution must be 'auto' or 'minute'."));
        }
        var end = (to ?? DateTimeOffset.UtcNow).ToUniversalTime();
        var start = (from ?? end - MetricsDefaultWindow).ToUniversalTime();
        if (start >= end)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "from must be earlier than to."));
        }
        if (end - start > MetricsMaxWindow) start = end - MetricsMaxWindow;
        int retentionDays = ClientPcMetricsRecorder.RetentionDays(configuration);
        var kept = DateTimeOffset.UtcNow - TimeSpan.FromDays(retentionDays);
        if (start < kept) start = kept < end ? kept : end;

        if (!await db.ClientPcs.AnyAsync(p => p.Id == id, cancellationToken)) return NotFound();

        var rows = await db.ClientPcMetricMinutes.AsNoTracking()
            .Where(m => m.ClientPcId == id && m.BucketStart >= start && m.BucketStart < end)
            .ToListAsync(cancellationToken);
        var byMinute = rows.ToDictionary(m => m.BucketStart.ToUnixTimeSeconds());
        // Minutes the recorder has not written yet (the open minute and up to one flush interval).
        foreach (var unflushed in pending?.Pending(id) ?? Array.Empty<ClientPcMetricMinute>())
        {
            if (unflushed.BucketStart < start || unflushed.BucketStart >= end) continue;
            var key = unflushed.BucketStart.ToUnixTimeSeconds();
            if (byMinute.TryGetValue(key, out var stored)) ClientPcMetricsRecorder.Merge(stored, unflushed);
            else byMinute[key] = unflushed;
        }

        var span = end - start;
        var step = mode == "minute" && span <= MetricsMaxMinuteWindow
            ? 60
            : TrendAnalysis.ChooseBucketSeconds(span, 60, MetricsMaxAutoPoints);

        var points = byMinute.Values
            .GroupBy(m => m.BucketStart.ToUnixTimeSeconds() / step)
            .OrderBy(g => g.Key)
            .Select(g =>
            {
                int cpuCount = g.Sum(m => m.CpuCount), memoryCount = g.Sum(m => m.MemoryCount), diskCount = g.Sum(m => m.DiskFreeCount);
                return new ClientPcMetricPointDto
                {
                    T = DateTimeOffset.FromUnixTimeSeconds(g.Key * step).UtcDateTime,
                    CpuPercent = cpuCount > 0 ? Math.Round(g.Sum(m => m.CpuSum) / cpuCount, 2) : null,
                    MemoryPercent = memoryCount > 0 ? Math.Round(g.Sum(m => m.MemorySum) / memoryCount, 2) : null,
                    DiskFreeBytes = diskCount > 0 ? (long)Math.Round(g.Sum(m => m.DiskFreeBytesSum) / diskCount) : null,
                    Samples = g.Sum(m => m.SampleCount)
                };
            })
            .ToList();

        return new ClientPcMetricsDto
        {
            ControllerId = id,
            From = start.UtcDateTime,
            To = end.UtcDateTime,
            RetentionDays = retentionDays,
            ResolutionSeconds = step,
            Points = points
        };
    }
}
