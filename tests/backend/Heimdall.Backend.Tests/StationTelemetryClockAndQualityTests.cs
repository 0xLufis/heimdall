namespace Heimdall.Backend.Tests;

using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using Heimdall.Backend.Api.Services;
using Heimdall.Shared.Protos.Telemetry;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// How much the backend trusts a PLC block: its timestamp is the PLC's (or a PubSub publisher's) clock, so a station's
/// data time is never later than the block's arrival (review finding plc-14); a point the agent leaves out of a block
/// because its quality is bad becomes "no data" instead of its last good value (plc-15).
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

    private static TelemetryIngestionService Ingestion(TestDbContextFactory factory, ICacheService cache, IStationTelemetrySink? sink = null, TestHubContext? hub = null) =>
        new(NullLogger<TelemetryIngestionService>.Instance, new FakeControllerRepository(), factory,
            new StationTelemetryAndTenantRealtimeTests.TestHostEnvironment(), new ConfigurationBuilder().Build(),
            hub ?? new TestHubContext(), cache, stationSinks: sink == null ? null : new[] { sink });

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

    private static PlcDriverConfig Driver() => new()
    {
        Name = "line1",
        Kind = PlcDriverKinds.OpcUa,
        Endpoint = "opc.tcp://plc:4840",
        Points = new[] { "SpindleRpm", "TemperatureC", "PartsProduced" }.Select(f => new PlcPointConfig { Field = f, Address = $"ns=2;s={f}" }).ToList()
    };

    private static Dictionary<string, PlcPointSample> Values(bool temperatureGood, DateTimeOffset at) => new()
    {
        ["SpindleRpm"] = new("SpindleRpm", 1480.0, true, at),
        ["TemperatureC"] = new("TemperatureC", 61.5, temperatureGood, at),
        ["PartsProduced"] = new("PartsProduced", 1234u, true, at)
    };

    [Fact]
    public async Task PointWithBadQuality_BecomesNoData_InsteadOfItsLastGoodValue()
    {
        var (factory, machine, _) = await StationTelemetryAndTenantRealtimeTests.SeedStationAsync("org-a");
        var cache = new FakeMemoryCacheService();
        async Task<StationTelemetrySnapshot> Ingest(bool temperatureGood, DateTimeOffset at)
        {
            var block = PlcMemoryBlockBuilder.Build(Driver(), Values(temperatureGood, at))!;
            Assert.True(await Ingestion(factory, cache).ProcessPlcMemoryAsync("IPC-20", block, receivedAt: at));
            return (await cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(machine.Id)))!;
        }

        Assert.Equal(61.5, (await Ingest(temperatureGood: true, Arrival)).TemperatureC);

        // The sensor fails: the agent leaves the point out (quality UNCERTAIN). The station shows no temperature while
        // its other values and its data time move on.
        var degraded = await Ingest(temperatureGood: false, Arrival.AddSeconds(5));
        Assert.Null(degraded.TemperatureC);
        Assert.Equal(1480.0, degraded.SpindleRpm);
        Assert.Equal(1234, degraded.TotalPartsProduced);
        Assert.Equal(Arrival.AddSeconds(5), degraded.LastTelemetryAt);

        // The sensor recovers.
        Assert.Equal(61.5, (await Ingest(temperatureGood: true, Arrival.AddSeconds(10))).TemperatureC);
    }

    [Fact]
    public async Task ProductionFieldABlockStopsReporting_IsBroadcastAsNoData_AlsoWithoutProductionLeft()
    {
        // Follow-up live-null-merge: the KPI broadcast went out only for a block with a production field, so once the
        // block's last one turned bad, open pages kept the old count until they reloaded.
        var (factory, machine, _) = await StationTelemetryAndTenantRealtimeTests.SeedStationAsync("org-a");
        var cache = new FakeMemoryCacheService();
        var hub = new TestHubContext();
        var client = hub.TestClients.TestClient;
        async Task Ingest(bool partsGood, double rpm, DateTimeOffset at)
        {
            var values = new Dictionary<string, PlcPointSample>
            {
                ["SpindleRpm"] = new("SpindleRpm", rpm, true, at),
                ["TemperatureC"] = new("TemperatureC", 61.5, true, at),
                ["PartsProduced"] = new("PartsProduced", 1234u, partsGood, at)
            };
            Assert.True(await Ingestion(factory, cache, hub: hub).ProcessPlcMemoryAsync("IPC-20", PlcMemoryBlockBuilder.Build(Driver(), values)!, receivedAt: at));
        }

        await Ingest(partsGood: true, rpm: 1480, Arrival);
        Assert.Equal(1234, Assert.Single(client.StationKpis).Kpi.TotalPartsProduced);

        // The counter's point turns bad: the block carries dynamics only. The merged snapshot is still broadcast, with
        // the count as no data, next to the block's dynamics.
        await Ingest(partsGood: false, rpm: 1490, Arrival.AddSeconds(5));
        Assert.Equal(2, client.StationKpis.Count);
        var (stationId, kpi) = client.StationKpis[^1];
        Assert.Equal(machine.Id.ToString(), stationId);
        Assert.Null(kpi.TotalPartsProduced);
        Assert.Equal(1490, client.StationOscillations[^1].Data.SpindleRpm);
        Assert.Null((await cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(machine.Id)))!.TotalPartsProduced);

        // Nothing left to clear: a block without production fields sends no KPI broadcast, as before.
        await Ingest(partsGood: false, rpm: 1500, Arrival.AddSeconds(10));
        Assert.Equal(2, client.StationKpis.Count);
        Assert.Equal(1500, client.StationOscillations[^1].Data.SpindleRpm);
    }

    [Fact]
    public void ProductionFields_AreTheOnesHasProductionCounts()
    {
        foreach (var field in new StationTelemetrySnapshot
        {
            VibrationMmS = 1,
            SpindleRpm = 1,
            CycleTimeMs = 1,
            PowerKw = 1,
            TemperatureC = 1,
            FrequencyHz = 1
        }.ReportedFields())
        {
            Assert.False(StationTelemetrySnapshot.IsProductionField(field), field);
        }
        var production = new StationTelemetrySnapshot
        {
            Availability = 1,
            Performance = 1,
            Quality = 1,
            Oee = 1,
            PartsPerHour = 1,
            TargetPartsPerHour = 1,
            CycleTimeSeconds = 1,
            TargetCycleTimeSeconds = 1,
            TotalPartsProduced = 1,
            ScrapParts = 1,
            TotalMachineHours = 1,
            OperationalStatus = "RUNNING"
        };
        Assert.All(production.ReportedFields(), field => Assert.True(StationTelemetrySnapshot.IsProductionField(field), field));
        Assert.Equal(12, production.ReportedFields().Count);
        // Each production field on its own makes a snapshot "with production".
        foreach (var field in production.ReportedFields())
        {
            var only = new StationTelemetrySnapshot();
            only.MergeFrom(production);
            foreach (var other in production.ReportedFields().Where(f => f != field)) only.Clear(other);
            Assert.True(only.HasProduction, field);
        }
    }

    [Fact]
    public void FieldAnotherSourceStillReports_IsNotCleared()
    {
        var snapshot = new StationTelemetrySnapshot();
        snapshot.MergeFrom(new StationTelemetrySnapshot { TemperatureC = 60, SpindleRpm = 1400 }, "ipc:a", Arrival);
        snapshot.MergeFrom(new StationTelemetrySnapshot { TemperatureC = 61, TotalPartsProduced = 10 }, "ipc:b", Arrival);

        // Source a loses its temperature and spindle points; b still reports a temperature.
        var cleared = snapshot.MergeFrom(new StationTelemetrySnapshot { OperationalStatus = "RUNNING" }, "ipc:a", Arrival.AddSeconds(1));

        Assert.Equal(new[] { nameof(StationTelemetrySnapshot.SpindleRpm) }, cleared);
        Assert.Null(snapshot.SpindleRpm);
        Assert.Equal(61, snapshot.TemperatureC);
        Assert.Equal(10, snapshot.TotalPartsProduced);

        // A source silent for longer than the expiry no longer protects a field.
        snapshot.MergeFrom(new StationTelemetrySnapshot { TemperatureC = 62 }, "ipc:a", Arrival.AddSeconds(2));
        var later = Arrival.AddSeconds(2) + StationTelemetrySnapshot.SourceExpiry + TimeSpan.FromMinutes(1);
        snapshot.MergeFrom(new StationTelemetrySnapshot { OperationalStatus = "RUNNING" }, "ipc:a", later);
        Assert.Null(snapshot.TemperatureC);
    }
}
