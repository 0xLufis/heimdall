using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.TelemetryHistory;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// <c>GET /api/v1/analytics/trends</c>: the regression is fitted against time, minutes where a value of 0 means
/// "no measurement" are gaps, outliers survive a level change, one cycle-time metric is offered and long windows
/// come back bucketed.
/// </summary>
public class TrendAnalysisTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 10, 6, 0, 0, TimeSpan.Zero);

    private static TrendAnalysis.Sample At(double minutes, double value) => new(T0.AddMinutes(minutes), value, value, value);

    // ------------------------------------------------------------------ pure statistics

    [Fact]
    public void Fit_IsAgainstTime_SoMissingMinutesDoNotBendIt()
    {
        // 2 units per hour. One hour of minutes, a five-hour hole, another hour of minutes.
        var samples = Enumerable.Range(0, 60).Select(i => At(i, 100 + 2 * i / 60.0))
            .Concat(Enumerable.Range(360, 60).Select(i => At(i, 100 + 2 * i / 60.0)))
            .ToList();

        var fit = TrendAnalysis.FitAgainstTime(samples)!;
        Assert.Equal(2.0, fit.SlopePerHour, 6);
        Assert.Equal(100.0, fit.InterceptAtOrigin, 6);
        Assert.Equal(1.0, fit.R2, 6);
        Assert.Equal(7.0 - 1 / 60.0, fit.SpanHours, 6);
        Assert.Equal(2.0 * fit.SpanHours, fit.ChangeOverWindow, 6);

        // Against the sample index the same data reads as a much steeper, kinked line.
        double n = samples.Count, sx = 0, sy = 0, sxy = 0, sxx = 0;
        for (var i = 0; i < samples.Count; i++) { sx += i; sy += samples[i].Value; sxy += i * samples[i].Value; sxx += (double)i * i; }
        var perIndex = (n * sxy - sx * sy) / (n * sxx - sx * sx);
        Assert.True(perIndex * 60 > 5.0, "the index-based slope overstates the drift when minutes are missing");

        Assert.Null(TrendAnalysis.FitAgainstTime(new[] { At(0, 1) }));
        Assert.Null(TrendAnalysis.FitAgainstTime(new[] { At(0, 1), At(0, 2) }));
    }

    [Fact]
    public void Hampel_IgnoresALevelChange_AndFindsTheSpike()
    {
        // Four hours at 16 s, then four hours at 20 s (another product), ±0.05 s of noise, one 24 s cycle.
        var samples = Enumerable.Range(0, 480).Select(i => At(i, (i < 240 ? 16.0 : 20.0) + ((i * 7) % 11 - 5) * 0.01)).ToList();
        samples[100] = At(100, 24.0);

        var outliers = TrendAnalysis.HampelOutliers(samples, TimeSpan.FromHours(1));
        var spike = Assert.Single(outliers);
        Assert.Equal(T0.AddMinutes(100), spike.At);
        Assert.InRange(spike.LocalMedian, 15.9, 16.1);
        Assert.True(spike.Score > TrendAnalysis.CriticalThreshold);

        // A z-score against the whole-window mean (18 s, sigma 2 s) finds nothing at +-2.5 sigma except the spike,
        // and with a 20/80 split it flags the whole shorter level: the reason it was replaced.
        var skewed = Enumerable.Range(0, 480).Select(i => At(i, (i < 40 ? 16.0 : 20.0) + ((i * 7) % 11 - 5) * 0.01)).ToList();
        var mean = skewed.Average(s => s.Value);
        var sigma = Math.Sqrt(skewed.Sum(s => (s.Value - mean) * (s.Value - mean)) / skewed.Count);
        Assert.True(skewed.Count(s => Math.Abs(s.Value - mean) / sigma > 2.5) >= 40);
        Assert.Empty(TrendAnalysis.HampelOutliers(skewed, TimeSpan.FromHours(1)));
    }

    [Fact]
    public void Hampel_DoesNotJudgeWithoutNeighbours_AndAFlatSignalHasNoOutliers()
    {
        Assert.Empty(TrendAnalysis.HampelOutliers(new[] { At(0, 1), At(1, 50), At(2, 1) }, TimeSpan.FromHours(1)));
        var flat = Enumerable.Range(0, 120).Select(i => At(i, 1000.0 + (i % 2) * 0.001)).ToList();
        Assert.Empty(TrendAnalysis.HampelOutliers(flat, TimeSpan.FromHours(1)));
        // Neighbours on the far side of a long gap do not vouch for a sample.
        var split = Enumerable.Range(0, 5).Select(i => At(i, 10.0)).Concat(Enumerable.Range(0, 5).Select(i => At(3000 + i, 30.0))).ToList();
        Assert.Empty(TrendAnalysis.HampelOutliers(split, TimeSpan.FromHours(1)));
    }

    [Theory]
    [InlineData(1, 60)]       // 60 minutes
    [InlineData(8, 60)]       // 480 minutes
    [InlineData(24, 300)]     // 288 five-minute buckets
    [InlineData(168, 3600)]   // 168 hourly buckets
    [InlineData(24 * 90, 21600)]
    public void BucketSize_KeepsTheSeriesWithin500Points(int hours, int expectedSeconds) =>
        Assert.Equal(expectedSeconds, TrendAnalysis.ChooseBucketSeconds(TimeSpan.FromHours(hours), 60, PredictiveMaintenanceService.TrendMaxAutoPoints));

    [Fact]
    public void Bucketize_AlignsToTheHour_WithWeightedMeanMinAndMax()
    {
        var samples = new List<TrendAnalysis.Sample>
        {
            new(T0.AddMinutes(58), 10, 8, 12, 1),
            new(T0.AddMinutes(59), 20, 15, 30, 3),
            new(T0.AddMinutes(60), 40, 40, 40, 1),
            new(T0.AddMinutes(185), 5, 1, 9, 2)
        };
        var buckets = TrendAnalysis.Bucketize(samples, 3600);
        Assert.Equal(new[] { T0, T0.AddHours(1), T0.AddHours(3) }, buckets.Select(b => b.Start));
        Assert.Equal(17.5, buckets[0].Mean);   // (10*1 + 20*3) / 4
        Assert.Equal(8, buckets[0].Min);
        Assert.Equal(30, buckets[0].Max);
        Assert.Equal(2, buckets[0].Count);
        Assert.Equal(1, buckets[1].Count);
    }

    // ------------------------------------------------------------------ the endpoint's service

    private sealed class Seeded : IAsyncDisposable
    {
        public required AppDbContext Db { get; init; }
        public required PredictiveMaintenanceService Service { get; init; }
        public required Machine Machine { get; init; }
        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    /// <summary>A station with per-minute history; <paramref name="minutes"/>: (minutes before now, metric, average, min, max).</summary>
    private static async Task<Seeded> SeedAsync(DateTimeOffset now, IEnumerable<(int Ago, string Metric, double Average, double Min, double Max)> minutes)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"trend-analysis-{Guid.NewGuid():N}").Options;
        var machine = new Machine { Id = Guid.NewGuid(), Name = "Press 7", OrganizationId = "org-a" };
        await using (var seed = new AppDbContext(options))
        {
            foreach (var m in minutes)
            {
                var at = TelemetryHistoryRecorder.MinuteOf(now.AddMinutes(-m.Ago));
                seed.StationTelemetryMinutes.Add(new StationTelemetryMinute
                {
                    MachineId = machine.Id,
                    Metric = m.Metric,
                    BucketStart = at,
                    SampleCount = 4,
                    Sum = 4 * m.Average,
                    Min = m.Min,
                    Max = m.Max,
                    Last = m.Average,
                    LastAt = at,
                    OrganizationId = "org-a"
                });
            }
            await seed.SaveChangesAsync();
        }
        var db = new AppDbContext(options) { CurrentOrganizationId = "org-a" };
        var service = new PredictiveMaintenanceService(new FakeAssetRepository { Machines = { machine } }, new FakeControllerRepository(),
            new FakeMaintenanceTicketRepository(), new FakeMemoryCacheService(), NullLogger<PredictiveMaintenanceService>.Instance,
            history: new TelemetryHistoryReader(db));
        return new Seeded { Db = db, Service = service, Machine = machine };
    }

    [Fact]
    public async Task StoppedMinutes_AreGaps_NotZeros_ForCycleTime_ButRealZerosStay()
    {
        var now = DateTimeOffset.UtcNow;
        // Two hours: running at ~16.5 s, stopped (0) from 60 to 41 minutes ago, one minute that touched 0 while
        // restarting (average 8.2), running again. Availability really is 0 % while stopped.
        var minutes = new List<(int, string, double, double, double)>();
        for (var ago = 120; ago >= 1; ago--)
        {
            var stopped = ago is <= 60 and >= 41;
            var restarting = ago == 40;
            var value = stopped ? 0 : restarting ? 8.2 : 16.5 + (ago % 5 - 2) * 0.02;
            minutes.Add((ago, "cycle_time_s", value, stopped || restarting ? 0 : value - 0.01, stopped ? 0 : value + 0.01));
            minutes.Add((ago, "availability_pct", stopped ? 0 : 100, stopped ? 0 : 100, stopped ? 0 : 100));
        }
        await using var seeded = await SeedAsync(now, minutes);

        var cycle = await seeded.Service.GetMachineTrendsAsync(seeded.Machine.Id.ToString(), "cycle_time", TimeSpan.FromHours(3));
        Assert.True(cycle.ZeroMeansNoMeasurement);
        Assert.Equal(120, cycle.BufferedSampleCount);
        Assert.Equal(21, cycle.ExcludedPointCount);          // 20 stopped minutes and the restart minute
        Assert.Equal(99, cycle.MeasurementCount);
        Assert.Equal(99, cycle.Points.Count);
        Assert.DoesNotContain(cycle.Points, p => p.Value < 16);
        Assert.Empty(cycle.DetectedAnomalies);                // was ~20 "outliers" at zero
        Assert.Equal(0, cycle.DetectedAnomalyCount);
        var gap = Assert.Single(cycle.Gaps);
        Assert.Equal("stopped", gap.Reason);
        Assert.Equal(21, gap.Minutes);
        Assert.Equal(1, cycle.GapCount);
        Assert.Equal("Stable", cycle.StatisticalTrends!.TrendDirection);
        Assert.InRange(cycle.StatisticalTrends.LinearRegressionIntercept, 16.4, 16.6);
        Assert.Equal(cycle.Points.Count, cycle.StatisticalTrends.MovingAverages.Count);
        Assert.Equal("hampel", cycle.OutlierDetection!.Method);

        var availability = await seeded.Service.GetMachineTrendsAsync(seeded.Machine.Id.ToString(), "availability", TimeSpan.FromHours(3));
        Assert.False(availability.ZeroMeansNoMeasurement);
        Assert.Equal(0, availability.ExcludedPointCount);
        Assert.Equal(120, availability.Points.Count);
        Assert.Equal(20, availability.Points.Count(p => p.Value == 0));
        Assert.Empty(availability.Gaps);
    }

    [Fact]
    public async Task MissingMinutes_AreNoDataGaps_AndTheSlopeIsPerHour()
    {
        var now = DateTimeOffset.UtcNow;
        // Temperature rising 3 degrees per hour over four hours, with the middle two hours not stored.
        var minutes = new List<(int, string, double, double, double)>();
        for (var ago = 240; ago >= 1; ago--)
        {
            if (ago is <= 180 and > 60) continue;
            var value = 40 + 3 * (240 - ago) / 60.0;
            minutes.Add((ago, "temperature_c", value, value, value));
        }
        await using var seeded = await SeedAsync(now, minutes);

        var trend = await seeded.Service.GetMachineTrendsAsync(seeded.Machine.Id.ToString(), "temperature", TimeSpan.FromHours(8));
        var stats = trend.StatisticalTrends!;
        Assert.Equal(3.0, stats.SlopePerHour, 3);
        Assert.Equal("°C/h", stats.SlopeUnit);
        Assert.Equal(40.0, stats.LinearRegressionIntercept, 2);
        Assert.Equal(trend.Points[0].Timestamp, stats.InterceptAt);
        Assert.Equal(1.0, stats.R2Score, 3);
        Assert.InRange(stats.WindowHours, 3.9, 4.0);
        Assert.InRange(stats.ChangeOverWindow, 11.9, 12.0);
        Assert.Equal(3.0 / 60, stats.LinearRegressionSlope, 4);       // per point spacing, for index-based clients
        Assert.Equal("DriftingUp", stats.TrendDirection);
        var gap = Assert.Single(trend.Gaps);
        Assert.Equal("noData", gap.Reason);
        Assert.Equal(120, gap.Minutes);
        Assert.Equal("minute", trend.Aggregation);
        Assert.Equal(60, trend.ResolutionSeconds);
    }

    [Fact]
    public async Task SevenDays_ComeBackAsHourlyBuckets_WithMinMeanMax_UnlessMinutesAreAsked()
    {
        var now = DateTimeOffset.UtcNow;
        var minutes = new List<(int, string, double, double, double)>();
        for (var ago = 7 * 24 * 60 - 5; ago >= 1; ago--)
        {
            var value = 1.4 + (ago % 60) * 0.001;
            minutes.Add((ago, "vibration_mms", value, value - 0.2, value + 0.3));
        }
        minutes.Add((7 * 24 * 60 / 2, "cycle_time_ms", 16500, 16500, 16500));
        minutes.Add((1, "target_cycle_time_s", 16, 16, 16));
        minutes.Add((1, "parts_produced", 5000, 5000, 5000));
        minutes.Add((1, "machine_hours", 900, 900, 900));
        await using var seeded = await SeedAsync(now, minutes);

        var week = await seeded.Service.GetMachineTrendsAsync(seeded.Machine.Id.ToString(), "vibration", TimeSpan.FromDays(7));
        Assert.Equal("bucket", week.Aggregation);
        Assert.Equal(3600, week.ResolutionSeconds);
        Assert.InRange(week.Points.Count, 167, 169);
        Assert.True(week.Points.Count <= PredictiveMaintenanceService.TrendMaxAutoPoints);
        Assert.Equal(7 * 24 * 60 - 5, week.MeasurementCount);
        var full = week.Points[week.Points.Count / 2];
        Assert.Equal(60, full.Count);
        Assert.InRange(full.Value, 1.429, 1.430);                     // mean of 1.400 .. 1.459
        Assert.Equal(1.2, full.Min!.Value, 3);
        Assert.Equal(1.759, full.Max!.Value, 3);
        Assert.Equal(0, full.Timestamp.Minute);
        Assert.Equal(week.Points.Count, week.StatisticalTrends!.MovingAverages.Count);
        Assert.Equal(week.Points.Count, week.StatisticalTrends.UpperStdDevCorridor.Count);
        Assert.Equal("Stable", week.StatisticalTrends.TrendDirection);

        var perMinute = await seeded.Service.GetMachineTrendsAsync(seeded.Machine.Id.ToString(), "vibration", TimeSpan.FromDays(7), resolution: "minute");
        Assert.Equal("minute", perMinute.Aggregation);
        Assert.Equal(7 * 24 * 60 - 5, perMinute.Points.Count);
        Assert.Equal("minute", perMinute.RequestedResolution);

        // One cycle-time metric (in seconds, read here from the ms history); targets and counters are not offered.
        Assert.Equal(new[] { "cycle_time_s", "vibration_mms" }, week.AvailableMetrics.Select(m => m.Key));
        Assert.True(week.AvailableMetrics[0].ZeroMeansNoMeasurement);
        var cycle = await seeded.Service.GetMachineTrendsAsync(seeded.Machine.Id.ToString(), "cycle_time_s", TimeSpan.FromDays(7));
        Assert.Equal("s", cycle.Unit);
        Assert.Equal(16.5, Assert.Single(cycle.Points).Value);
        // A counter is still answered when asked for by key.
        Assert.Single((await seeded.Service.GetMachineTrendsAsync(seeded.Machine.Id.ToString(), "machine_hours", TimeSpan.FromDays(7))).Points);
    }
}
