using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.Telemetry;
using Heimdall.Shared.Protos;
using Heimdall.Shared.Protos.Telemetry;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>Generic data points of a telemetry batch reach the station consumers (<see cref="TelemetryDataPointRouter"/>).</summary>
public class TelemetryDataPointRoutingTests
{
    private static TelemetryDataPoint Point(string symbol, TelemetryValue value, QualityCode quality = QualityCode.QualityGood, DateTimeOffset? at = null) => new()
    {
        PointId = Guid.NewGuid().ToString(),
        CanonicalKey = "Beckhoff.Ads:5.80.201.44.1.1:851:" + symbol,
        Quality = quality,
        Value = value,
        Timestamp = Timestamp.FromDateTimeOffset(at ?? DateTimeOffset.UtcNow)
    };

    private static readonly DataPointStation Op20 = new(Guid.NewGuid(), "org-a", new[] { "L01-OP020", "Weld Cell" });
    private static readonly DataPointStation Op30 = new(Guid.NewGuid(), "org-a", new[] { "L01-OP030" });

    [Fact]
    public void Route_AttributesByPathSegment_OrTheOnlyStation_AndSkipsNonNumeric()
    {
        var now = DateTimeOffset.UtcNow;
        var points = new[]
        {
            Point("MAIN.L01-OP020.Axis1.fTemp", new TelemetryValue { DoubleValue = 41.5 }),
            Point("MAIN.l01-op030.bRunning", new TelemetryValue { BoolValue = true }),
            Point("MAIN.Shared.fPressure", new TelemetryValue { FloatValue = 3.2f }),                  // two stations, none named
            Point("MAIN.L01-OP020.sRecipe", new TelemetryValue { StringValue = "A" }),                  // not numeric
            Point("MAIN.L01-OP020.fBad", new TelemetryValue { DoubleValue = 1 }, QualityCode.QualityBad),
            Point("MAIN.L01-OP020.fNan", new TelemetryValue { DoubleValue = double.NaN }),
            Point("MAIN.L01-OP020.Axis1.fTemp", new TelemetryValue { DoubleValue = 42 }, at: now.AddSeconds(-1)),
        };

        var routed = TelemetryDataPointRouter.Route(points, new[] { Op20, Op30 }, now);
        Assert.Equal((1, 3, 0), (routed.Unattributed, routed.Skipped, routed.Dropped));
        var op20 = routed.Stations.Single(s => s.Station == Op20);
        Assert.Equal(new[] { ("dp.main.l01-op020.axis1.ftemp", 42.0) }, op20.Metrics);      // last value wins
        Assert.Equal(new[] { ("dp.main.l01-op030.brunning", 1.0) }, routed.Stations.Single(s => s.Station == Op30).Metrics);

        var single = TelemetryDataPointRouter.Route(new[] { Point("MAIN.Shared.fPressure", new TelemetryValue { FloatValue = 3.25f }) }, new[] { Op20 }, now);
        Assert.Equal("dp.main.shared.fpressure", Assert.Single(Assert.Single(single.Stations).Metrics).Metric);
    }

    [Fact]
    public void Route_CapsTheMetricsPerBatch_AndKeepsLongKeysDistinct()
    {
        var points = Enumerable.Range(0, TelemetryDataPointRouter.MaxMetricsPerBatch + 5)
            .Select(i => Point($"MAIN.Sensor{i}", new TelemetryValue { Int32Value = i }));
        var routed = TelemetryDataPointRouter.Route(points, new[] { Op20 }, DateTimeOffset.UtcNow);
        Assert.Equal(TelemetryDataPointRouter.MaxMetricsPerBatch, routed.Stations.Single().Metrics.Count);
        Assert.Equal(5, routed.Dropped);

        var longA = TelemetryDataPointRouter.MetricKey("MAIN." + new string('a', 80) + ".fValueOne");
        var longB = TelemetryDataPointRouter.MetricKey("MAIN." + new string('a', 80) + ".fValueTwo");
        Assert.True(longA.Length <= TelemetryDataPointRouter.MaxMetricLength);
        Assert.NotEqual(longA, longB);
        Assert.StartsWith("dp.", longA);
    }

    private sealed class CapturingSink : IStationTelemetrySink
    {
        public List<StationTelemetrySample> Samples { get; } = new();

        public ValueTask OnSampleAsync(StationTelemetrySample sample, CancellationToken cancellationToken = default)
        {
            Samples.Add(sample);
            return ValueTask.CompletedTask;
        }
    }

    [Fact]
    public async Task TelemetryBatch_FeedsTheStationSinks()
    {
        var (factory, machine, _) = await StationTelemetryAndTenantRealtimeTests.SeedStationAsync("org-a");
        var sink = new CapturingSink();
        var ingestion = new TelemetryIngestionService(NullLogger<TelemetryIngestionService>.Instance, new FakeControllerRepository(), factory,
            new StationTelemetryAndTenantRealtimeTests.TestHostEnvironment(), new ConfigurationBuilder().Build(), stationSinks: new IStationTelemetrySink[] { sink });

        var batch = new TelemetryDataBatch { MachineIdentifier = "IPC-20", Hostname = "IPC-20" };
        batch.Points.Add(Point("MAIN.Spindle.fBearingTemp", new TelemetryValue { DoubleValue = 58.25 }));
        batch.Points.Add(Point("MAIN.Spindle.sMode", new TelemetryValue { StringValue = "auto" }));
        var response = await ingestion.ProcessTelemetryBatchAsync(new TelemetryBatchRequest
        {
            MachineIdentifier = "IPC-20",
            Hostname = "IPC-20",
            IsCompressed = false,
            CompressionAlgorithm = "none",
            PayloadBytes = batch.ToByteString()
        });

        Assert.True(response.Success);
        Assert.Equal(2, response.ProcessedCount);
        var sample = Assert.Single(sink.Samples);
        Assert.Equal(machine.Id, sample.MachineId);
        Assert.Equal("org-a", sample.OrganizationId);
        Assert.Equal(new[] { ("dp.main.spindle.fbearingtemp", 58.25) }, sample.Metrics);

        // An unknown controller: decoded and counted, routed nowhere.
        var unknown = await ingestion.ProcessTelemetryBatchAsync(new TelemetryBatchRequest { MachineIdentifier = "NOPE", Hostname = "x", PayloadBytes = batch.ToByteString() });
        Assert.True(unknown.Success);
        Assert.Single(sink.Samples);
    }
}
