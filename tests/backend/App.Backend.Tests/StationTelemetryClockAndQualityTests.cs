namespace App.Backend.Tests;

using App.Backend.Api.Services;
using App.Shared.Protos.Telemetry;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// How much the backend trusts a PLC block: its timestamp is the PLC's (or a PubSub publisher's) clock, so a station's
/// data time is never later than the block's arrival (review finding plc-14).
/// </summary>
public class StationTelemetryClockAndQualityTests
{
    private static readonly DateTimeOffset Arrival = new(2026, 11, 17, 8, 0, 0, TimeSpan.Zero);

    private sealed class RecordingSink : IStationTelemetrySink
    {
        public readonly List<StationTelemetrySample> Samples = new();
        public ValueTask OnSampleAsync(StationTelemetrySample sample, CancellationToken cancellationToken = default)
        {
            Samples.Add(sample);
            return ValueTask.CompletedTask;
        }
    }

    private static TelemetryIngestionService Ingestion(TestDbContextFactory factory, ICacheService cache, IStationTelemetrySink? sink = null) =>
        new(NullLogger<TelemetryIngestionService>.Instance, new FakeControllerRepository(), factory,
            new StationTelemetryAndTenantRealtimeTests.TestHostEnvironment(), new ConfigurationBuilder().Build(),
            new TestHubContext(), cache, stationSinks: sink == null ? null : new[] { sink });

    [Fact]
    public void BlockDataTime_IsNeverLaterThanItsArrival()
    {
        // A PLC clock two hours ahead (local time set as UTC, drift) or a PubSub publisher's claim.
        var ahead = StationTelemetryAndTenantRealtimeTests.StationBlock(Arrival.AddHours(2));
        Assert.Equal(Arrival, StationTelemetryExtractor.Extract(ahead, out _, Arrival)!.LastTelemetryAt);
        Assert.True(StationTelemetryExtractor.IsAheadOfArrival(ahead, Arrival));

        var recent = StationTelemetryAndTenantRealtimeTests.StationBlock(Arrival.AddSeconds(-3));
        Assert.Equal(Arrival.AddSeconds(-3), StationTelemetryExtractor.Extract(recent, out _, Arrival)!.LastTelemetryAt);
        Assert.False(StationTelemetryExtractor.IsAheadOfArrival(StationTelemetryAndTenantRealtimeTests.StationBlock(Arrival.AddMinutes(1)), Arrival));

        // A timestamp no DateTime can hold, or none at all: the arrival.
        var broken = StationTelemetryAndTenantRealtimeTests.StationBlock(Arrival);
        broken.Timestamp = new Timestamp { Seconds = long.MaxValue };
        Assert.Equal(Arrival, StationTelemetryExtractor.Extract(broken, out _, Arrival)!.LastTelemetryAt);
        broken.Timestamp = null;
        Assert.Equal(Arrival, StationTelemetryExtractor.Extract(broken, out _, Arrival)!.LastTelemetryAt);
    }

    [Fact]
    public async Task StationWhosePlcClockIsAhead_GoesStale_OnceItsDataStops()
    {
        var (factory, machine, _) = await StationTelemetryAndTenantRealtimeTests.SeedStationAsync("org-a");
        var cache = new FakeMemoryCacheService();
        var sink = new RecordingSink();

        Assert.True(await Ingestion(factory, cache, sink).ProcessPlcMemoryAsync("IPC-20",
            StationTelemetryAndTenantRealtimeTests.StationBlock(Arrival.AddHours(2)), receivedAt: Arrival));

        var snapshot = await cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(machine.Id));
        Assert.Equal(Arrival, snapshot!.LastTelemetryAt);
        Assert.Equal(Arrival, Assert.Single(sink.Samples).SampledAt);

        // Ten minutes without data: stale, not "running" for another two hours.
        var verdict = StationFreshnessPolicy.Evaluate(snapshot, arrivals: null, Array.Empty<ControllerConnection>(), Arrival.AddMinutes(10), StationFreshnessOptions.Default);
        Assert.Equal("STALE", verdict.LiveState);
    }

    [Fact]
    public void LastTelemetryAt_OnlyMovesForward()
    {
        var snapshot = new StationTelemetrySnapshot();
        snapshot.MergeFrom(new StationTelemetrySnapshot { SpindleRpm = 1, LastTelemetryAt = Arrival });
        snapshot.MergeFrom(new StationTelemetrySnapshot { SpindleRpm = 2, LastTelemetryAt = Arrival.AddMinutes(-5) });
        Assert.Equal(Arrival, snapshot.LastTelemetryAt);
        Assert.Equal(2, snapshot.SpindleRpm);
    }
}
