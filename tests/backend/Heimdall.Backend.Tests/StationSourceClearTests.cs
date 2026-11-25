namespace Heimdall.Backend.Tests;

using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using Heimdall.Backend.Api.Services;
using Heimdall.Shared.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Heimdall.Shared.Protos.Telemetry;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

/// <summary>
/// A PLC block that stops reporting all its dynamics or all its station fields, or stops reporting at all, clears exactly
/// its own values: the oscillation broadcast names its source, the snapshot forgets a source whose block has no station
/// field left, and a sweep expires sources that went silent (package Y3, block-source-clear).
/// </summary>
public class StationSourceClearTests
{
    private static readonly DateTimeOffset Arrival = new(2026, 11, 18, 8, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = Arrival;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static IServiceScopeFactory ScopeFactory(TestDbContextFactory factory)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<AppDbContext>>(factory);
        return services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();
    }

    private static TelemetryIngestionService Ingestion(TestDbContextFactory factory, ICacheService cache, TestHubContext hub, StationSourceRegistry registry) =>
        new(NullLogger<TelemetryIngestionService>.Instance, new FakeControllerRepository(), factory,
            new StationTelemetryAndTenantRealtimeTests.TestHostEnvironment(), new ConfigurationBuilder().Build(),
            hub, cache, sourceRegistry: registry);

    private static PlcDriverConfig Driver(string name = "line1") => new()
    {
        Name = name,
        Kind = PlcDriverKinds.OpcUa,
        Endpoint = $"opc.tcp://{name}:4840",
        Points = new[] { "SpindleRpm", "TemperatureC", "PartsProduced" }.Select(f => new PlcPointConfig { Field = f, Address = $"ns=2;s={f}" }).ToList()
    };

    private static AdsPlcMemoryBlock Block(DateTimeOffset at, bool dynamicsGood = true, double rpm = 1480, PlcDriverConfig? driver = null) =>
        PlcMemoryBlockBuilder.Build(driver ?? Driver(), new Dictionary<string, PlcPointSample>
        {
            ["SpindleRpm"] = new("SpindleRpm", rpm, dynamicsGood, at),
            ["TemperatureC"] = new("TemperatureC", 61.5, dynamicsGood, at),
            ["PartsProduced"] = new("PartsProduced", 1234u, true, at)
        })!;

    [Fact]
    public async Task BlockThatLosesAllItsDynamics_BroadcastsAClearNamingItsSource()
    {
        var (factory, machine, _) = await StationTelemetryAndTenantRealtimeTests.SeedStationAsync("org-a");
        var cache = new FakeMemoryCacheService();
        var hub = new TestHubContext();
        var client = hub.TestClients.TestClient;
        var ingestion = Ingestion(factory, cache, hub, new StationSourceRegistry());

        Assert.True(await ingestion.ProcessPlcMemoryAsync("IPC-20", Block(Arrival), receivedAt: Arrival));
        var first = Assert.Single(client.StationOscillations).Data;
        Assert.False(string.IsNullOrEmpty(first.Source));
        Assert.Equal(1480, first.SpindleRpm);

        // Both dynamics points turn bad; the block still carries the part counter. Before, no oscillation went out and
        // open pages kept 1480 rpm.
        Assert.True(await ingestion.ProcessPlcMemoryAsync("IPC-20", Block(Arrival.AddSeconds(5), dynamicsGood: false), receivedAt: Arrival.AddSeconds(5)));
        Assert.Equal(2, client.StationOscillations.Count);
        var (stationId, clear) = client.StationOscillations[^1];
        Assert.Equal(machine.Id.ToString(), stationId);
        Assert.Equal(first.Source, clear.Source);
        Assert.Null(clear.SpindleRpm);
        Assert.Null(clear.TemperatureC);
        Assert.Null(clear.VibrationMmS);
        var snapshot = (await cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(machine.Id)))!;
        Assert.Null(snapshot.SpindleRpm);
        Assert.Equal(1234, snapshot.TotalPartsProduced);
    }

    [Fact]
    public async Task BlockThatCarriesNoStationFieldAnyMore_ClearsItsSourcesValues()
    {
        var (factory, machine, _) = await StationTelemetryAndTenantRealtimeTests.SeedStationAsync("org-a");
        var cache = new FakeMemoryCacheService();
        var hub = new TestHubContext();
        var client = hub.TestClients.TestClient;
        var ingestion = Ingestion(factory, cache, hub, new StationSourceRegistry());

        Assert.True(await ingestion.ProcessPlcMemoryAsync("IPC-20", StationTelemetryAndTenantRealtimeTests.StationBlock(Arrival), receivedAt: Arrival));
        var source = client.StationOscillations[^1].Data.Source;
        var kpis = client.StationKpis.Count;

        // The same block (same symbol) now holds nothing the station extractor knows. Before, it was not attributed to the
        // station at all, so the snapshot and open pages kept every value it had reported.
        var empty = StationTelemetryAndTenantRealtimeTests.StationBlock(Arrival.AddSeconds(5));
        var unrelated = new StructValue();
        unrelated.Fields["nHeartbeat"] = new TelemetryValue { Int32Value = 7 };
        empty.StructuredValue = new TelemetryValue { StructValue = unrelated };
        Assert.True(await ingestion.ProcessPlcMemoryAsync("IPC-20", empty, receivedAt: Arrival.AddSeconds(5)));

        var snapshot = (await cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(machine.Id)))!;
        Assert.Null(snapshot.VibrationMmS);
        Assert.Null(snapshot.SpindleRpm);
        Assert.Null(snapshot.TotalPartsProduced);
        Assert.Null(snapshot.OperationalStatus);
        Assert.Empty(snapshot.Sources);

        var clear = client.StationOscillations[^1].Data;
        Assert.Equal(source, clear.Source);
        Assert.Null(clear.VibrationMmS);
        Assert.Null(clear.SpindleRpm);
        Assert.Equal(kpis + 1, client.StationKpis.Count);
        Assert.Null(client.StationKpis[^1].Kpi.TotalPartsProduced);
        Assert.Null(client.StationKpis[^1].Kpi.Availability);
    }

    /// <summary>
    /// Every point of the driver turns bad: the agent sends the same block without values (bad quality) instead of
    /// nothing, and the backend clears the block's fields and broadcasts the clear at once instead of after the staleness
    /// window (follow-up plc-all-bad-clear).
    /// </summary>
    [Fact]
    public async Task BlockWhoseEveryPointTurnsBad_ClearsTheBlocksFieldsAndBroadcastsAtOnce()
    {
        var (factory, machine, _) = await StationTelemetryAndTenantRealtimeTests.SeedStationAsync("org-a");
        var cache = new FakeMemoryCacheService();
        var hub = new TestHubContext();
        var client = hub.TestClients.TestClient;
        var ingestion = Ingestion(factory, cache, hub, new StationSourceRegistry());

        Assert.True(await ingestion.ProcessPlcMemoryAsync("IPC-20", Block(Arrival), receivedAt: Arrival));
        var source = client.StationOscillations[^1].Data.Source;
        var kpis = client.StationKpis.Count;
        Assert.Equal(1234, (await cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(machine.Id)))!.TotalPartsProduced);

        var at = Arrival.AddSeconds(5);
        var allBad = PlcMemoryBlockBuilder.Build(Driver(), new Dictionary<string, PlcPointSample>
        {
            ["SpindleRpm"] = new("SpindleRpm", 1480.0, false, at),
            ["TemperatureC"] = new("TemperatureC", 61.5, false, at),
            ["PartsProduced"] = new("PartsProduced", 1234u, false, at)
        })!;
        Assert.True(await ingestion.ProcessPlcMemoryAsync("IPC-20", allBad, receivedAt: at));

        var snapshot = (await cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(machine.Id)))!;
        Assert.Null(snapshot.SpindleRpm);
        Assert.Null(snapshot.TemperatureC);
        Assert.Null(snapshot.TotalPartsProduced);
        Assert.Empty(snapshot.Sources);

        var clear = client.StationOscillations[^1].Data;
        Assert.Equal(source, clear.Source);
        Assert.Null(clear.SpindleRpm);
        Assert.Null(clear.TemperatureC);
        Assert.Equal(kpis + 1, client.StationKpis.Count);
        Assert.Null(client.StationKpis[^1].Kpi.TotalPartsProduced);

        // Repeated while the points stay bad: dropped by the change gate, nothing comes back.
        var oscillations = client.StationOscillations.Count;
        Assert.True(await ingestion.ProcessPlcMemoryAsync("IPC-20", allBad, receivedAt: at.AddSeconds(1)));
        Assert.Equal(oscillations, client.StationOscillations.Count);
        Assert.Null((await cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(machine.Id)))!.SpindleRpm);

        // The points recover: the values come back under the same source.
        Assert.True(await ingestion.ProcessPlcMemoryAsync("IPC-20", Block(at.AddSeconds(5), rpm: 1500), receivedAt: at.AddSeconds(5)));
        Assert.Equal(1500, client.StationOscillations[^1].Data.SpindleRpm);
        Assert.Equal(source, client.StationOscillations[^1].Data.Source);
    }

    [Fact]
    public async Task SourceThatStopsReporting_IsExpiredAndBroadcast_WhileAFreshSourceKeepsItsValues()
    {
        var (factory, machine, _) = await StationTelemetryAndTenantRealtimeTests.SeedStationAsync("org-a");
        var cache = new FakeMemoryCacheService();
        var hub = new TestHubContext();
        var client = hub.TestClients.TestClient;
        var registry = new StationSourceRegistry();
        var ingestion = Ingestion(factory, cache, hub, registry);
        var clock = new Clock();
        var sweep = new StationSourceExpiryService(ScopeFactory(factory), NullLogger<StationSourceExpiryService>.Instance,
            new ConfigurationBuilder().Build(), cache, hub, registry, clock);

        // Block a: dynamics and the counter, every 10 s. Block b (another driver on the same station): only a temperature.
        var other = new PlcDriverConfig
        {
            Name = "line2",
            Kind = PlcDriverKinds.OpcUa,
            Endpoint = "opc.tcp://line2:4840",
            Points = new() { new PlcPointConfig { Field = "TemperatureC", Address = "ns=2;s=T" } }
        };
        for (var i = 0; i < 3; i++)
        {
            var at = Arrival.AddSeconds(10 * i);
            Assert.True(await ingestion.ProcessPlcMemoryAsync("IPC-20", Block(at, rpm: 1480 + i), receivedAt: at));
        }
        var sourceA = client.StationOscillations[^1].Data.Source;
        Assert.True(await ingestion.ProcessPlcMemoryAsync("IPC-20",
            PlcMemoryBlockBuilder.Build(other, new Dictionary<string, PlcPointSample> { ["TemperatureC"] = new("TemperatureC", 70.0, true, Arrival.AddSeconds(20)) })!,
            receivedAt: Arrival.AddSeconds(20)));
        var sourceB = client.StationOscillations[^1].Data.Source;
        Assert.NotEqual(sourceA, sourceB);

        // Within three report intervals of a: nothing expires.
        clock.Now = Arrival.AddSeconds(20 + 25);
        Assert.Equal(0, await sweep.SweepAsync());
        var oscillations = client.StationOscillations.Count;

        // a has been silent for longer than 3 x 10 s; b reported 40 s ago but has no interval yet (60 s window).
        clock.Now = Arrival.AddSeconds(20 + 40);
        Assert.Equal(1, await sweep.SweepAsync());
        var snapshot = (await cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(machine.Id)))!;
        Assert.Null(snapshot.SpindleRpm);
        Assert.Null(snapshot.TotalPartsProduced);
        Assert.Equal(70.0, snapshot.TemperatureC);
        Assert.Equal(new[] { sourceB }, snapshot.Sources.Keys);

        Assert.Equal(oscillations + 1, client.StationOscillations.Count);
        var clear = client.StationOscillations[^1].Data;
        Assert.Equal(sourceA, clear.Source);
        Assert.Null(clear.SpindleRpm);
        Assert.Null(client.StationKpis[^1].Kpi.TotalPartsProduced);

        // b goes silent as well: the station has no source left and is no longer swept.
        clock.Now = Arrival.AddSeconds(20 + 61);
        Assert.Equal(1, await sweep.SweepAsync());
        Assert.Null((await cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(machine.Id)))!.TemperatureC);
        Assert.Equal(sourceB, client.StationOscillations[^1].Data.Source);
        Assert.Empty(registry.Stations);
    }

    [Fact]
    public async Task SnapshotsFromBeforeARestart_AreSwept()
    {
        var (factory, machine, _) = await StationTelemetryAndTenantRealtimeTests.SeedStationAsync("org-a");
        var cache = new FakeMemoryCacheService();
        var hub = new TestHubContext();
        await Ingestion(factory, cache, hub, new StationSourceRegistry()).ProcessPlcMemoryAsync("IPC-20", Block(Arrival), receivedAt: Arrival);

        // A new process: its registry is empty until it loads the bound stations.
        var registry = new StationSourceRegistry();
        var sweep = new StationSourceExpiryService(ScopeFactory(factory), NullLogger<StationSourceExpiryService>.Instance,
            new ConfigurationBuilder().Build(), cache, hub, registry, new Clock { Now = Arrival.AddMinutes(5) });
        await sweep.TrackBoundStationsAsync();
        Assert.Equal(machine.Id, Assert.Single(registry.Stations).Id);
        Assert.Equal(1, await sweep.SweepAsync());
        Assert.Null((await cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(machine.Id)))!.SpindleRpm);
    }

    [Fact]
    public void StaleWindow_IsAFewReportIntervals_NeverBelowTheKeepAlive()
    {
        var defaults = StationSourceStaleness.FromConfiguration(new ConfigurationBuilder().Build());
        Assert.Equal(TimeSpan.FromSeconds(60), defaults.StaleAfter(null));
        Assert.Equal(TimeSpan.FromSeconds(30), defaults.StaleAfter(1));    // a fast block is forwarded at least once per keep-alive
        Assert.Equal(TimeSpan.FromSeconds(180), defaults.StaleAfter(60));
        Assert.Equal(StationTelemetrySnapshot.SourceExpiry, defaults.StaleAfter(7200));

        var configured = StationSourceStaleness.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Telemetry:Station:SourceStaleMissedReports"] = "5",
            ["Telemetry:PlcMemory:KeepAliveSeconds"] = "20"
        }).Build());
        Assert.Equal(TimeSpan.FromSeconds(100), configured.StaleAfter(2));
        Assert.Equal(TimeSpan.FromSeconds(100), configured.StaleAfter(null));

        var fixedWindow = StationSourceStaleness.FromConfiguration(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Telemetry:Station:SourceStaleSeconds"] = "45"
        }).Build());
        Assert.Equal(TimeSpan.FromSeconds(45), fixedWindow.StaleAfter(600));
        Assert.Equal(TimeSpan.FromSeconds(45), fixedWindow.StaleAfter(null));
    }
}
