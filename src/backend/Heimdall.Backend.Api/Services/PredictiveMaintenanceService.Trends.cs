using Heimdall.Backend.Api.Dtos;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services;

// Trends: per-station metric series with statistics and anomalies.
public partial class PredictiveMaintenanceService
{
    // ------------------------------------------------------------------ trends

    /// <summary>What a station metric with a telemetry history is.</summary>
    private enum TrendMetricKind
    {
        /// <summary>A measured value: offered as a trend.</summary>
        Measurement,
        /// <summary>A configured target: shown as the nominal value of its measurement, not offered as a trend.</summary>
        Target,
        /// <summary>A cumulative counter (operating hours, parts): a ramp, not a trend; not offered.</summary>
        Counter
    }

    /// <summary>
    /// A station metric with a telemetry history. <paramref name="Sources"/>: the history keys it is read from, in
    /// order of preference, with the factor that converts them to <paramref name="Unit"/>.
    /// <paramref name="ZeroMeansNoMeasurement"/>: the value 0 is what the station reports while it has nothing to
    /// measure, not a measured zero.
    /// </summary>
    private sealed record TrendMetric(string Key, string Name, string Unit, TrendMetricKind Kind = TrendMetricKind.Measurement,
        bool ZeroMeansNoMeasurement = false, bool Offered = true, (string Key, double Factor)[]? Sources = null)
    {
        public (string Key, double Factor)[] SourceKeys => Sources ?? new[] { (Key, 1.0) };
    }

    /// <summary>
    /// The trend metric catalogue. Zero is a real value for the OEE factors (a stopped station has 0 %
    /// availability), throughput (nothing produced), power, speed, frequency, vibration and temperature. It means
    /// "no measurement" for the cycle time: a stopped station reports 0, and no cycle takes zero time.
    /// One cycle-time metric is offered, in seconds, read from <c>cycle_time_s</c> or <c>cycle_time_ms</c>;
    /// <c>cycle_time_ms</c> stays requestable for older clients. Targets and cumulative counters are known keys
    /// (a request by key still answers) but are not offered.
    /// </summary>
    private static readonly TrendMetric[] TrendMetrics =
    {
        new("oee_pct", "OEE", "%"),
        new("availability_pct", "Availability", "%"),
        new("performance_pct", "Performance", "%"),
        new("quality_pct", "Quality", "%"),
        new("parts_per_hour", "Throughput", "parts/h"),
        new("cycle_time_s", "Cycle time", "s", ZeroMeansNoMeasurement: true, Sources: new[] { ("cycle_time_s", 1.0), ("cycle_time_ms", 0.001) }),
        new("cycle_time_ms", "Cycle time", "ms", ZeroMeansNoMeasurement: true, Offered: false, Sources: new[] { ("cycle_time_ms", 1.0), ("cycle_time_s", 1000.0) }),
        new("vibration_mms", "Vibration", "mm/s"),
        new("temperature_c", "Temperature", "°C"),
        new("power_kw", "Active power", "kW"),
        new("spindle_rpm", "Spindle speed", "rpm"),
        new("frequency_hz", "Frequency", "Hz"),
        new("target_parts_per_hour", "Target throughput", "parts/h", TrendMetricKind.Target, Offered: false),
        new("target_cycle_time_s", "Target cycle time", "s", TrendMetricKind.Target, Offered: false),
        new("machine_hours", "Machine hours", "h", TrendMetricKind.Counter, Offered: false),
        new("parts_produced", "Parts produced", "parts", TrendMetricKind.Counter, Offered: false),
        new("scrap_parts", "Scrap parts", "parts", TrendMetricKind.Counter, Offered: false)
    };

    /// <summary>Request names accepted for a history key (short names and the BFF metric catalog keys).</summary>
    private static readonly Dictionary<string, string> TrendMetricAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["temperature"] = "temperature_c",
        ["temp"] = "temperature_c",
        ["motor_temp_c"] = "temperature_c",
        ["vibration"] = "vibration_mms",
        ["vibration_rms_mms"] = "vibration_mms",
        ["cycle_time"] = "cycle_time_s",
        ["oee"] = "oee_pct",
        ["oee_percentage"] = "oee_pct",
        ["availability"] = "availability_pct",
        ["station_availability_pct"] = "availability_pct",
        ["performance"] = "performance_pct",
        ["quality"] = "quality_pct",
        ["production_yield_pct"] = "quality_pct",
        ["power"] = "power_kw",
        ["throughput"] = "parts_per_hour"
    };

    /// <summary>Most points a series is returned with when the resolution is <c>auto</c>.</summary>
    public const int TrendMaxAutoPoints = 500;
    /// <summary>Most outliers and gaps listed (the counts say how many exist).</summary>
    private const int TrendListLimit = 200;

    private static TrendMetric? ResolveTrendMetric(string? metricName)
    {
        var requested = (metricName ?? string.Empty).Trim();
        if (requested.Length == 0) return null;
        var key = TrendMetricAliases.TryGetValue(requested, out var alias) ? alias : requested;
        return TrendMetrics.FirstOrDefault(m => string.Equals(m.Key, key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The target the station itself reports for a metric, null when it reports none.</summary>
    private static double? StationTarget(string metricKey, StationTelemetrySnapshot? snapshot) => metricKey switch
    {
        "cycle_time_ms" => snapshot?.TargetCycleTimeSeconds * 1000.0,
        "cycle_time_s" => snapshot?.TargetCycleTimeSeconds,
        "parts_per_hour" => snapshot?.TargetPartsPerHour,
        _ => null
    };

    /// <summary>The bucket size in seconds a <c>resolution</c> value asks for; null = automatic.</summary>
    public static int? ParseTrendResolution(string? resolution) => (resolution ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "minute" or "1m" or "raw" or "full" => 60,
        "5m" => 300,
        "15m" => 900,
        "hour" or "1h" => 3600,
        "6h" => 21600,
        "day" or "1d" => 86400,
        _ => null
    };

    /// <summary>
    /// Trend series of a machine metric with statistics and outliers (<see cref="TrendAnalysis"/>). From the
    /// persisted per-minute history when the history store exists, otherwise from the in-process Lua sample
    /// buffer (the last <see cref="TrendBufferCapacity"/> samples per metric, lost on restart). Empty when no
    /// samples exist; the response says how much history there is so a caller can tell a short window from
    /// missing data. The nominal value is the target the station reports (cycle time, throughput); no tolerance
    /// limits or recipe wear models exist on the backend, so those stay null / empty.
    /// </summary>
    /// <param name="resolution"><c>auto</c> (default: at most <see cref="TrendMaxAutoPoints"/> points, long windows
    /// are bucketed), <c>minute</c>, <c>5m</c>, <c>15m</c>, <c>1h</c>, <c>6h</c> or <c>1d</c>.</param>
    public async Task<MachineTrendSeriesDto> GetMachineTrendsAsync(string machineId, string metricName, TimeSpan timeRange, string? recipeId = null,
        CancellationToken cancellationToken = default, string? resolution = null)
    {
        var metric = ResolveTrendMetric(metricName);
        var requestedBucket = ParseTrendResolution(resolution);
        var result = new MachineTrendSeriesDto
        {
            MachineId = machineId,
            MetricKey = metric?.Key ?? string.Empty,
            MetricName = metric?.Name ?? metricName,
            Unit = metric?.Unit ?? string.Empty,
            BufferCapacity = TrendBufferCapacity,
            ZeroMeansNoMeasurement = metric?.ZeroMeansNoMeasurement ?? false,
            RequestedResolution = requestedBucket == null ? "auto" : (resolution ?? string.Empty).Trim().ToLowerInvariant()
        };
        if ((_history == null && _telemetryHistory == null) || string.IsNullOrWhiteSpace(machineId)) return result;

        // Resolve through the tenant-filtered repository so one tenant cannot read another's series.
        var machines = await _assetRepository.GetMachinesAsync();
        var machine = machines.FirstOrDefault(m =>
            string.Equals(m.Id.ToString(), machineId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.CustomIdentifier, machineId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(m.Name, machineId, StringComparison.OrdinalIgnoreCase));
        if (machine == null) return result;

        if (_history != null)
        {
            await FillFromStoredHistoryAsync(result, machine, metric, timeRange, requestedBucket, cancellationToken);
            return result;
        }

        if (_telemetryHistory == null) return result;
        var historyId = machine.Id.ToString();
        var bufferedCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in TrendMetrics.SelectMany(m => m.SourceKeys).Select(s => s.Key).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var buffered = await _telemetryHistory.GetTelemetryHistoryAsync(historyId, key, TrendBufferCapacity, cancellationToken);
            if (buffered.Count > 0) bufferedCounts[key] = buffered.Count;
        }
        AddAvailableMetrics(result, bufferedCounts);
        if (metric == null) return result;

        result.NominalValue = StationTarget(metric.Key, await GetSnapshotAsync(machine.Id));
        var source = metric.SourceKeys.FirstOrDefault(s => bufferedCounts.ContainsKey(s.Key));
        if (source.Key == null) return result;

        var history = (await _telemetryHistory.GetTelemetryHistoryAsync(historyId, source.Key, TrendBufferCapacity, cancellationToken))
            .OrderBy(h => h.Timestamp)
            .ToList();
        result.BufferedSampleCount = history.Count;
        if (history.Count > 0)
        {
            result.BufferedFrom = history[0].Timestamp.UtcDateTime;
            result.BufferedTo = history[^1].Timestamp.UtcDateTime;
        }

        var since = DateTimeOffset.UtcNow - timeRange;
        var inWindow = history.Where(h => h.Timestamp >= since)
            .Select(h => new TrendAnalysis.Sample(h.Timestamp, h.Value * source.Factor, h.Value * source.Factor, h.Value * source.Factor))
            .ToList();
        var stopped = metric.ZeroMeansNoMeasurement ? inWindow.Where(s => s.Value <= 0).Select(s => s.At).ToList() : new List<DateTimeOffset>();
        var samples = metric.ZeroMeansNoMeasurement ? inWindow.Where(s => s.Value > 0).ToList() : inWindow;
        BuildSeries(result, samples, stopped, baseSeconds: null, requestedBucket: null, span: timeRange);
        return result;
    }

    /// <summary>Offers each <see cref="TrendMetricKind.Measurement"/> that has history, once (the count of its preferred source).</summary>
    private static void AddAvailableMetrics(MachineTrendSeriesDto result, IReadOnlyDictionary<string, int> counts)
    {
        foreach (var candidate in TrendMetrics.Where(m => m.Offered))
        {
            var source = candidate.SourceKeys.FirstOrDefault(s => counts.TryGetValue(s.Key, out var c) && c > 0);
            if (source.Key == null) continue;
            result.AvailableMetrics.Add(new TrendMetricOptionDto
            {
                Key = candidate.Key,
                Name = candidate.Name,
                Unit = candidate.Unit,
                SampleCount = counts[source.Key],
                ZeroMeansNoMeasurement = candidate.ZeroMeansNoMeasurement
            });
        }
    }

    /// <summary>
    /// Trend from the persisted per-minute history (<c>station_telemetry_minutes</c>) inside
    /// <paramref name="timeRange"/>, so it survives restarts and covers up to the retention period instead of the
    /// last 200 samples of this process. Statistics and outliers are computed over the minutes; the points are the
    /// minutes themselves or, for long windows, buckets with their mean, minimum and maximum.
    /// </summary>
    private async Task FillFromStoredHistoryAsync(MachineTrendSeriesDto result, Machine machine, TrendMetric? metric,
        TimeSpan timeRange, int? requestedBucket, CancellationToken cancellationToken)
    {
        var since = DateTimeOffset.UtcNow - timeRange;
        result.Source = "history";
        result.ResolutionSeconds = 60;
        result.Aggregation = "minute";
        result.BufferCapacity = Heimdall.Backend.Api.Services.TelemetryHistory.TelemetryHistoryReader.MaxMinutes;
        var counts = await _history!.GetMetricMinuteCountsAsync(machine.Id, since, cancellationToken);
        AddAvailableMetrics(result, counts);
        if (metric == null) return;

        result.NominalValue = StationTarget(metric.Key, await GetSnapshotAsync(machine.Id));
        var source = metric.SourceKeys.FirstOrDefault(s => counts.TryGetValue(s.Key, out var c) && c > 0);
        if (source.Key == null) return;
        var minutes = await _history.GetMinutesAsync(machine.Id, source.Key, since, cancellationToken);
        result.BufferedSampleCount = minutes.Count;
        if (minutes.Count == 0) return;
        result.BufferedFrom = minutes[0].BucketStart.UtcDateTime;
        result.BufferedTo = minutes[^1].BucketStart.UtcDateTime;

        var samples = new List<TrendAnalysis.Sample>(minutes.Count);
        var stopped = new List<DateTimeOffset>();
        foreach (var m in minutes)
        {
            // A minute that touched 0 while the station stopped or started has an average that is neither the
            // cycle time nor zero: it is left out with the fully stopped minutes.
            if (metric.ZeroMeansNoMeasurement && m.Min <= 0)
            {
                stopped.Add(m.BucketStart);
                continue;
            }
            samples.Add(new TrendAnalysis.Sample(m.BucketStart, m.Average * source.Factor, m.Min * source.Factor, m.Max * source.Factor, Math.Max(1, m.SampleCount)));
        }
        var span = timeRange < DateTimeOffset.UtcNow - minutes[0].BucketStart ? timeRange : DateTimeOffset.UtcNow - minutes[0].BucketStart;
        BuildSeries(result, samples, stopped, baseSeconds: 60, requestedBucket, span);
    }

    /// <summary>
    /// Fills points, gaps, outliers and statistics. <paramref name="samples"/>: the measurements, oldest first,
    /// without the ones that mean "no measurement" (<paramref name="stopped"/>). <paramref name="baseSeconds"/>:
    /// their spacing (60 for history minutes), null for raw samples, which are never bucketed.
    /// </summary>
    private static void BuildSeries(MachineTrendSeriesDto result, List<TrendAnalysis.Sample> samples, List<DateTimeOffset> stopped,
        int? baseSeconds, int? requestedBucket, TimeSpan span)
    {
        result.ExcludedPointCount = stopped.Count;
        result.MeasurementCount = samples.Count;

        var bucketSeconds = baseSeconds;
        if (baseSeconds is { } step)
        {
            bucketSeconds = Math.Max(step, requestedBucket ?? TrendAnalysis.ChooseBucketSeconds(span, step, TrendMaxAutoPoints));
            result.ResolutionSeconds = bucketSeconds;
            result.Aggregation = bucketSeconds > step ? "bucket" : "minute";
        }

        // Spacing used to tell a gap from the normal rhythm and to bound an outlier's neighbourhood.
        var spacing = baseSeconds is { } known
            ? TimeSpan.FromSeconds(known)
            : TimeSpan.FromSeconds(Math.Max(1, TrendAnalysis.Median(samples.Zip(samples.Skip(1), (a, b) => (b.At - a.At).TotalSeconds).ToList())));
        AddGaps(result, samples, stopped, spacing);
        if (samples.Count == 0) return;

        // Outliers over the measurements, whatever the points are bucketed to.
        var maxNeighbourDistance = TimeSpan.FromTicks(spacing.Ticks * TrendAnalysis.HampelHalfWindowPoints * 2);
        var outliers = TrendAnalysis.HampelOutliers(samples, maxNeighbourDistance);
        result.DetectedAnomalyCount = outliers.Count;
        result.OutlierDetection = new OutlierDetectionDto
        {
            Method = "hampel",
            HalfWindowPoints = TrendAnalysis.HampelHalfWindowPoints,
            MaxNeighbourMinutes = Math.Round(maxNeighbourDistance.TotalMinutes, 2),
            WarningThreshold = TrendAnalysis.WarningThreshold,
            CriticalThreshold = TrendAnalysis.CriticalThreshold
        };
        result.DetectedAnomalies = outliers
            .OrderByDescending(o => Math.Abs(o.Score)).Take(TrendListLimit).OrderBy(o => o.At)
            .Select(o => new AnomalyDetailDto
            {
                Timestamp = o.At.UtcDateTime,
                Metric = result.MetricName,
                Value = Math.Round(o.Value, 3),
                ExpectedValue = Math.Round(o.LocalMedian, 3),
                ZScore = Math.Round(o.Score, 2),
                Severity = Math.Abs(o.Score) > TrendAnalysis.CriticalThreshold ? "Critical" : "Warning",
                Description = $"{result.MetricName} is {Math.Abs(o.Score):F1} robust standard deviations {(o.Score > 0 ? "above" : "below")} the median of the surrounding measurements ({o.LocalMedian:F2})."
            })
            .ToList();

        // Points: the measurements, or buckets of them.
        var scoreAt = new Dictionary<DateTimeOffset, double>();
        foreach (var o in outliers) scoreAt.TryAdd(o.At, o.Score); // raw samples can share an instant
        List<TelemetryPointDto> points;
        if (bucketSeconds is { } size && baseSeconds is { } baseStep && size > baseStep)
        {
            var worst = new Dictionary<long, double>();
            foreach (var o in outliers)
            {
                var index = o.At.ToUnixTimeSeconds() / size;
                if (!worst.TryGetValue(index, out var current) || Math.Abs(o.Score) > Math.Abs(current)) worst[index] = o.Score;
            }
            points = TrendAnalysis.Bucketize(samples, size).Select(b =>
            {
                var flagged = worst.TryGetValue(b.Start.ToUnixTimeSeconds() / size, out var score);
                return new TelemetryPointDto
                {
                    Timestamp = b.Start.UtcDateTime,
                    Value = Math.Round(b.Mean, 3),
                    Min = Math.Round(b.Min, 3),
                    Max = Math.Round(b.Max, 3),
                    Count = b.Count,
                    IsAnomaly = flagged,
                    ZScore = flagged ? Math.Round(score, 2) : 0
                };
            }).ToList();
        }
        else
        {
            points = samples.Select(s =>
            {
                var flagged = scoreAt.TryGetValue(s.At, out var score);
                return new TelemetryPointDto
                {
                    Timestamp = s.At.UtcDateTime,
                    Value = Math.Round(s.Value, 3),
                    Min = baseSeconds == null ? null : Math.Round(s.Min, 3),
                    Max = baseSeconds == null ? null : Math.Round(s.Max, 3),
                    IsAnomaly = flagged,
                    ZScore = flagged ? Math.Round(score, 2) : 0
                };
            }).ToList();
        }
        result.Points = points;
        result.StatisticalTrends = Statistics(result, samples, points, spacing, bucketSeconds);
    }

    /// <summary>Stopped stretches (value 0 where 0 means no measurement) and stretches with nothing stored.</summary>
    private static void AddGaps(MachineTrendSeriesDto result, List<TrendAnalysis.Sample> samples, List<DateTimeOffset> stopped, TimeSpan spacing)
    {
        var gaps = new List<TrendGapDto>();
        // Consecutive stopped minutes form one gap, ending where the next measurement (or stopped run) begins.
        for (var i = 0; i < stopped.Count;)
        {
            var j = i;
            while (j + 1 < stopped.Count && stopped[j + 1] - stopped[j] <= spacing + spacing) j++;
            var from = stopped[i];
            var to = stopped[j] + spacing;
            gaps.Add(new TrendGapDto { From = from.UtcDateTime, To = to.UtcDateTime, Minutes = Math.Round((to - from).TotalMinutes, 2), Reason = "stopped" });
            i = j + 1;
        }
        // Nothing stored for at least three spacings, and not explained by a stopped stretch.
        var stoppedSet = stopped.Count == 0 ? null : stopped;
        for (var i = 1; i < samples.Count; i++)
        {
            var from = samples[i - 1].At + spacing;
            var to = samples[i].At;
            if (to - from < spacing + spacing) continue;
            if (stoppedSet != null)
            {
                var index = stoppedSet.BinarySearch(from);
                if (index < 0) index = ~index;
                if (index < stoppedSet.Count && stoppedSet[index] < to) continue;
            }
            gaps.Add(new TrendGapDto { From = from.UtcDateTime, To = to.UtcDateTime, Minutes = Math.Round((to - from).TotalMinutes, 2), Reason = "noData" });
        }
        result.GapCount = gaps.Count;
        result.Gaps = gaps.OrderBy(g => g.From).Take(TrendListLimit).ToList();
    }

    /// <summary>
    /// Regression against time over the measurements; moving average and corridor over the returned points (so
    /// the three arrays stay aligned with <c>points</c>).
    /// </summary>
    private static RollingTrendsDto Statistics(MachineTrendSeriesDto result, List<TrendAnalysis.Sample> samples, List<TelemetryPointDto> points,
        TimeSpan spacing, int? bucketSeconds)
    {
        var mean = samples.Average(s => s.Value);
        var fit = TrendAnalysis.FitAgainstTime(samples);
        var robustSigma = TrendAnalysis.RobustSigma(samples);

        const int window = 5;
        int n = points.Count;
        var pointMean = points.Average(p => p.Value);
        var pointStdDev = Math.Sqrt(Math.Max(0, points.Sum(p => (p.Value - pointMean) * (p.Value - pointMean)) / n));
        var movingAverages = new List<double>(n);
        var upperCorridor = new List<double>(n);
        var lowerCorridor = new List<double>(n);
        double windowSum = 0;
        for (int i = 0; i < n; i++)
        {
            windowSum += points[i].Value;
            if (i >= window) windowSum -= points[i - window].Value;
            double ma = Math.Round(windowSum / Math.Min(i + 1, window), 2);
            movingAverages.Add(ma);
            upperCorridor.Add(Math.Round(ma + 1.5 * pointStdDev, 2));
            lowerCorridor.Add(Math.Round(ma - 1.5 * pointStdDev, 2));
        }

        // Direction relative to the level of the series itself (its mean), so the rule means the same for a
        // 1.4 mm/s vibration and a 16 s cycle time, and over the window's real duration, so missing minutes
        // neither stretch nor compress it.
        double level = Math.Abs(mean) > 1e-9 ? Math.Abs(mean) : 1.0;
        string direction = "Stable";
        double relativeChange = (fit?.ChangeOverWindow ?? 0) / level;
        if (fit != null && Math.Abs(relativeChange) >= 0.05 && fit.R2 >= 0.1)
        {
            direction = relativeChange > 0 ? "DriftingUp" : "DriftingDown";
        }
        else if (robustSigma / level > 0.12)
        {
            direction = "Volatile";
        }

        var firstPointAt = new DateTimeOffset(DateTime.SpecifyKind(points[0].Timestamp, DateTimeKind.Utc));
        var pointSpacingHours = (bucketSeconds is { } size ? TimeSpan.FromSeconds(size) : spacing).TotalHours;
        return new RollingTrendsDto
        {
            LinearRegressionSlope = Math.Round((fit?.SlopePerHour ?? 0) * pointSpacingHours, 6),
            LinearRegressionIntercept = Math.Round(fit?.ValueAt(firstPointAt) ?? mean, 3),
            R2Score = Math.Round(fit?.R2 ?? 0, 3),
            SlopePerHour = Math.Round(fit?.SlopePerHour ?? 0, 6),
            SlopeUnit = string.IsNullOrEmpty(result.Unit) ? "/h" : $"{result.Unit}/h",
            InterceptAt = points[0].Timestamp,
            WindowHours = Math.Round(fit?.SpanHours ?? 0, 3),
            ChangeOverWindow = Math.Round(fit?.ChangeOverWindow ?? 0, 3),
            RobustSigma = Math.Round(robustSigma, 4),
            MovingAverageWindow = window,
            MovingAverages = movingAverages,
            UpperStdDevCorridor = upperCorridor,
            LowerStdDevCorridor = lowerCorridor,
            TrendDirection = direction
        };
    }
}
