using App.Backend.Api.Dtos;
using App.Infrastructure.Repositories;
using App.Shared.Data;
using App.Shared.Entities;
using App.Shared.Lua.Bridge;
using Microsoft.EntityFrameworkCore;

namespace App.Backend.Api.Services;

// Trends: per-station metric series with statistics and anomalies.
public partial class PredictiveMaintenanceService
{
    // ------------------------------------------------------------------ trends

    /// <summary>Station metrics with a telemetry history (key as written by ingestion, display name, unit).</summary>
    private static readonly (string Key, string Name, string Unit)[] TrendMetrics =
    {
        ("oee_pct", "OEE", "%"),
        ("availability_pct", "Availability", "%"),
        ("performance_pct", "Performance", "%"),
        ("quality_pct", "Quality", "%"),
        ("parts_per_hour", "Throughput", "parts/h"),
        ("target_parts_per_hour", "Target throughput", "parts/h"),
        ("cycle_time_ms", "Cycle time", "ms"),
        ("cycle_time_s", "Cycle time", "s"),
        ("machine_hours", "Machine hours", "h"),
        ("target_cycle_time_s", "Target cycle time", "s"),
        ("parts_produced", "Parts produced", "parts"),
        ("scrap_parts", "Scrap parts", "parts"),
        ("vibration_mms", "Vibration", "mm/s"),
        ("temperature_c", "Temperature", "°C"),
        ("power_kw", "Active power", "kW"),
        ("spindle_rpm", "Spindle speed", "rpm"),
        ("frequency_hz", "Frequency", "Hz")
    };

    /// <summary>Request names accepted for a history key (short names and the BFF metric catalog keys).</summary>
    private static readonly Dictionary<string, string> TrendMetricAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["temperature"] = "temperature_c",
        ["temp"] = "temperature_c",
        ["motor_temp_c"] = "temperature_c",
        ["vibration"] = "vibration_mms",
        ["vibration_rms_mms"] = "vibration_mms",
        ["cycle_time"] = "cycle_time_ms",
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

    private static (string Key, string Name, string Unit)? ResolveTrendMetric(string? metricName)
    {
        var requested = (metricName ?? string.Empty).Trim();
        if (requested.Length == 0) return null;
        var key = TrendMetricAliases.TryGetValue(requested, out var alias) ? alias : requested;
        foreach (var metric in TrendMetrics)
        {
            if (string.Equals(metric.Key, key, StringComparison.OrdinalIgnoreCase)) return metric;
        }
        return null;
    }

    /// <summary>The target the station itself reports for a metric, null when it reports none.</summary>
    private static double? StationTarget(string metricKey, StationTelemetrySnapshot? snapshot) => metricKey switch
    {
        "cycle_time_ms" => snapshot?.TargetCycleTimeSeconds * 1000.0,
        "cycle_time_s" => snapshot?.TargetCycleTimeSeconds,
        "parts_per_hour" => snapshot?.TargetPartsPerHour,
        _ => null
    };

    /// <summary>
    /// Trend series for a machine metric from the ingested telemetry history (Lua telemetry ring
    /// buffer: the last <see cref="TrendBufferCapacity"/> samples per metric, in-process, lost on
    /// restart). Empty when no samples exist; the response says how much history is buffered so a
    /// caller can tell a short window from missing data. The nominal value is the target the
    /// station reports (cycle time, throughput); no tolerance limits or recipe wear models exist
    /// on the backend, so those stay null / empty.
    /// </summary>
    public async Task<MachineTrendSeriesDto> GetMachineTrendsAsync(string machineId, string metricName, TimeSpan timeRange, string? recipeId = null, CancellationToken cancellationToken = default)
    {
        var metric = ResolveTrendMetric(metricName);
        var result = new MachineTrendSeriesDto
        {
            MachineId = machineId,
            MetricKey = metric?.Key ?? string.Empty,
            MetricName = metric?.Name ?? metricName,
            Unit = metric?.Unit ?? string.Empty,
            BufferCapacity = TrendBufferCapacity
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
            await FillFromStoredHistoryAsync(result, machine, metric, timeRange, cancellationToken);
            return result;
        }

        if (_telemetryHistory == null) return result;
        var historyId = machine.Id.ToString();
        foreach (var candidate in TrendMetrics)
        {
            var buffered = await _telemetryHistory.GetTelemetryHistoryAsync(historyId, candidate.Key, TrendBufferCapacity, cancellationToken);
            if (buffered.Count > 0)
            {
                result.AvailableMetrics.Add(new TrendMetricOptionDto
                {
                    Key = candidate.Key,
                    Name = candidate.Name,
                    Unit = candidate.Unit,
                    SampleCount = buffered.Count
                });
            }
        }
        if (metric == null) return result;

        result.NominalValue = StationTarget(metric.Value.Key, await GetSnapshotAsync(machine.Id));

        var history = (await _telemetryHistory.GetTelemetryHistoryAsync(historyId, metric.Value.Key, TrendBufferCapacity, cancellationToken))
            .OrderBy(h => h.Timestamp)
            .ToList();
        result.BufferedSampleCount = history.Count;
        if (history.Count > 0)
        {
            result.BufferedFrom = history[0].Timestamp.UtcDateTime;
            result.BufferedTo = history[^1].Timestamp.UtcDateTime;
        }

        var since = DateTimeOffset.UtcNow - timeRange;
        var points = history
            .Where(h => h.Timestamp >= since)
            .Select(h => new TelemetryPointDto { Timestamp = h.Timestamp.UtcDateTime, Value = Math.Round(h.Value, 3) })
            .ToList();
        result.Points = points;
        if (points.Count == 0) return result;
        ApplyStatistics(result, points);
        return result;
    }

    /// <summary>
    /// Trend from the persisted per-minute history (<c>station_telemetry_minutes</c>): one point per
    /// minute (its average) inside <paramref name="timeRange"/>, so it survives restarts and covers
    /// up to the retention period instead of the last 200 samples of this process.
    /// </summary>
    private async Task FillFromStoredHistoryAsync(MachineTrendSeriesDto result, Machine machine, (string Key, string Name, string Unit)? metric,
        TimeSpan timeRange, CancellationToken cancellationToken)
    {
        var since = DateTimeOffset.UtcNow - timeRange;
        result.Source = "history";
        result.ResolutionSeconds = 60;
        result.BufferCapacity = App.Backend.Api.Services.TelemetryHistory.TelemetryHistoryReader.MaxMinutes;
        var counts = await _history!.GetMetricMinuteCountsAsync(machine.Id, since, cancellationToken);
        foreach (var candidate in TrendMetrics)
        {
            if (counts.TryGetValue(candidate.Key, out var count) && count > 0)
            {
                result.AvailableMetrics.Add(new TrendMetricOptionDto { Key = candidate.Key, Name = candidate.Name, Unit = candidate.Unit, SampleCount = count });
            }
        }
        if (metric == null) return;

        result.NominalValue = StationTarget(metric.Value.Key, await GetSnapshotAsync(machine.Id));
        var minutes = await _history.GetMinutesAsync(machine.Id, metric.Value.Key, since, cancellationToken);
        result.BufferedSampleCount = minutes.Count;
        if (minutes.Count == 0) return;
        result.BufferedFrom = minutes[0].BucketStart.UtcDateTime;
        result.BufferedTo = minutes[^1].BucketStart.UtcDateTime;
        result.Points = minutes
            .Select(m => new TelemetryPointDto { Timestamp = m.BucketStart.UtcDateTime, Value = Math.Round(m.Average, 3) })
            .ToList();
        ApplyStatistics(result, result.Points);
    }

    /// <summary>Anomalies, regression, moving average and corridor over <paramref name="points"/> (at least one).</summary>
    private void ApplyStatistics(MachineTrendSeriesDto result, List<TelemetryPointDto> points)
    {

        var anomalies = DetectAnomalies(result.MetricName, points);

        // Compute rolling statistical trends (Linear Regression, Moving Averages, Std Dev Corridors)
        int n = points.Count;
        double sumX = 0, sumY = 0, sumXY = 0, sumXX = 0, sumYY = 0;
        for (int i = 0; i < n; i++)
        {
            double x = i;
            double y = points[i].Value;
            sumX += x;
            sumY += y;
            sumXY += x * y;
            sumXX += x * x;
            sumYY += y * y;
        }

        double denominator = (n * sumXX - sumX * sumX);
        double slope = denominator != 0 ? (n * sumXY - sumX * sumY) / denominator : 0;
        double intercept = (sumY - slope * sumX) / n;

        // R^2 calculation
        double totalSumSquares = sumYY - (sumY * sumY) / n;
        double regressionSumSquares = slope * (sumXY - (sumX * sumY) / n);
        double r2 = totalSumSquares > 0.0001 ? Math.Clamp(regressionSumSquares / totalSumSquares, 0.0, 1.0) : 0.0;

        // Moving averages and standard deviation corridor
        const int window = 5;
        var movingAverages = new List<double>();
        var upperCorridor = new List<double>();
        var lowerCorridor = new List<double>();

        double overallMean = sumY / n;
        double overallStdDev = Math.Sqrt(Math.Max(0, (sumYY / n) - (overallMean * overallMean)));

        for (int i = 0; i < n; i++)
        {
            int startIdx = Math.Max(0, i - window + 1);
            int count = i - startIdx + 1;
            double windowSum = 0;
            for (int w = startIdx; w <= i; w++)
            {
                windowSum += points[w].Value;
            }
            double ma = Math.Round(windowSum / count, 2);
            movingAverages.Add(ma);
            upperCorridor.Add(Math.Round(ma + 1.5 * overallStdDev, 2));
            lowerCorridor.Add(Math.Round(ma - 1.5 * overallStdDev, 2));
        }

        // Trend direction relative to the level of the series itself (its mean), so the rule
        // means the same for a 1.4 mm/s vibration and a 16 000 ms cycle time.
        double level = Math.Abs(overallMean) > 1e-9 ? Math.Abs(overallMean) : 1.0;
        string direction = "Stable";
        double normalizedSlope = slope / level;
        if (normalizedSlope > 0.002)
        {
            direction = "DriftingUp";
        }
        else if (normalizedSlope < -0.002)
        {
            direction = "DriftingDown";
        }
        else if (overallStdDev / level > 0.12)
        {
            direction = "Volatile";
        }

        result.DetectedAnomalies = anomalies;
        result.StatisticalTrends = new RollingTrendsDto
        {
            LinearRegressionSlope = Math.Round(slope, 4),
            LinearRegressionIntercept = Math.Round(intercept, 2),
            R2Score = Math.Round(r2, 3),
            MovingAverageWindow = window,
            MovingAverages = movingAverages,
            UpperStdDevCorridor = upperCorridor,
            LowerStdDevCorridor = lowerCorridor,
            TrendDirection = direction
        };
    }
}
