using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.Identity;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using Heimdall.Backend.Api.Services;
using Heimdall.Shared.Protos.Telemetry;
using Microsoft.Extensions.Logging.Abstractions;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The shared PLC driver machinery: connection loop with back-off, value scaling, the plc_memory
/// block a driver's values become (and that the backend's station extractor understands), and the
/// host that runs the configured drivers and publishes them.
/// </summary>
public sealed class PlcDriverHostTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall-plchost-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        TestDirectory.TryDelete(_root);
    }

    private static PlcDriverConfig Config(string name = "line1", params string[] fields) => new()
    {
        Name = name,
        Kind = PlcDriverKinds.OpcUa,
        Endpoint = "opc.tcp://plc:4840",
        PublishIntervalMs = 100,
        Points = (fields.Length == 0 ? new[] { "SpindleRpm", "TemperatureC" } : fields)
            .Select(f => new PlcPointConfig { Field = f, Address = $"ns=2;s={f}" }).ToList()
    };

    [Fact]
    public void Backoff_DoublesFromOneSecond_AndIsCappedAtSixtySeconds()
    {
        Assert.InRange(PlcDriverBase.DefaultBackoff(0).TotalSeconds, 0.8, 1.2);
        Assert.InRange(PlcDriverBase.DefaultBackoff(3).TotalSeconds, 6.4, 9.6);
        Assert.InRange(PlcDriverBase.DefaultBackoff(30).TotalSeconds, 48, 60);
    }

    [Fact]
    public async Task Driver_ReconnectsWithGrowingBackoff_AndResetsItAfterASessionThatDeliveredAndStayedConnected()
    {
        var clock = new PlcTestClock();
        var attempts = new List<int>();
        var delivered = new TaskCompletionSource();
        var driver = new ScriptedPlcDriver(Config(), async (d, session, ct) =>
        {
            if (session <= 3) throw new IOException($"refused {session}");
            d.Connected();
            d.Store("SpindleRpm", 1200.0);
            if (session == 4)
            {
                clock.Advance(PlcDriverBase.MinHealthySession); // the session ran for a minute
                throw new IOException("lost after delivering");
            }
            delivered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }, clock, attempt => { lock (attempts) attempts.Add(attempt); return TimeSpan.FromMilliseconds(5); });

        using var cts = new CancellationTokenSource();
        var run = driver.RunAsync(cts.Token);
        await delivered.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var health = driver.GetHealth();
        Assert.True(health.Connected);
        Assert.Equal(4, health.ErrorCount);
        Assert.Equal(4, health.ReconnectCount);
        Assert.Equal("lost after delivering", health.LastError);
        // Three failures in a row back off further each time; the session that delivered and lasted resets it.
        lock (attempts) Assert.Equal(new[] { 0, 1, 2, 0 }, attempts);

        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(nameof(PlcConnectionState.Stopped), driver.GetHealth().State);
        Assert.False(driver.Values["SpindleRpm"].IsGood); // a stopped connection does not keep "good" values
    }

    [Fact]
    public async Task Driver_KeepsBackingOff_WhenASessionFailsRightAfterDeliveringAValue()
    {
        // E.g. an ADS symbol that reads but cannot be monitored, or a Modbus range that times out after the
        // first good poll: every session delivers once and fails at once. That is not a healthy session.
        var attempts = new List<int>();
        var lastSession = new TaskCompletionSource();
        var driver = new ScriptedPlcDriver(Config(), async (d, session, ct) =>
        {
            if (session <= 2) throw new IOException($"refused {session}");
            d.Connected();
            d.Store("SpindleRpm", 1200.0);
            if (session <= 4) throw new IOException("lost right after delivering");
            lastSession.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        }, backoff: attempt => { lock (attempts) attempts.Add(attempt); return TimeSpan.FromMilliseconds(5); });

        using var cts = new CancellationTokenSource();
        var run = driver.RunAsync(cts.Token);
        await lastSession.Task.WaitAsync(TimeSpan.FromSeconds(10));

        lock (attempts) Assert.Equal(new[] { 0, 1, 2, 3 }, attempts);
        cts.Cancel();
        await run.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void Scaling_AppliesToNumbersOnly()
    {
        var point = new PlcPointConfig { Field = "t", Scale = 0.1, Offset = -40 };
        Assert.Equal(10.0, (double)PlcValueScaling.Apply(point, (short)500)!, 6);
        Assert.Equal("text", PlcValueScaling.Apply(point, "text"));
        Assert.Equal(true, PlcValueScaling.Apply(point, true));
        Assert.Equal((ushort)7, PlcValueScaling.Apply(new PlcPointConfig { Field = "n" }, (ushort)7));
    }

    [Fact]
    public void Block_CarriesGoodValuesInConfigurationOrder_AndTheBackendExtractsStationFields()
    {
        var config = Config("line1", "SpindleRpm", "TemperatureC", "MachineState", "PartsProduced");
        config.StationId = "CNC-07";
        var now = DateTimeOffset.UtcNow;
        var values = new Dictionary<string, PlcPointSample>
        {
            ["PartsProduced"] = new("PartsProduced", 1234u, true, now),
            ["TemperatureC"] = new("TemperatureC", 61.5, true, now.AddSeconds(-1)),
            ["SpindleRpm"] = new("SpindleRpm", 1480.0, true, now),
            ["MachineState"] = new("MachineState", "Running", false, now)
        };

        var block = PlcMemoryBlockBuilder.Build(config, values)!;

        Assert.Equal(new[] { "SpindleRpm", "TemperatureC", "PartsProduced" }, block.StructuredValue.StructValue.Fields.Keys);
        Assert.Equal(QualityCode.QualityUncertain, block.Quality); // one point is bad
        Assert.Equal("CNC-07", block.Metadata["StationId"]);
        Assert.Equal("line1", block.Metadata["Driver"]);
        Assert.Equal("OpcUa.line1", block.SymbolName);
        Assert.Equal(0, block.RawMemory.Length);

        var snapshot = StationTelemetryExtractor.Extract(block, out var metrics);
        Assert.NotNull(snapshot);
        Assert.Equal(1480.0, snapshot!.SpindleRpm);
        Assert.Equal(61.5, snapshot.TemperatureC);
        Assert.Equal(1234, snapshot.TotalPartsProduced);
        Assert.Contains(metrics, m => m.Metric == "spindle_rpm");
    }

    [Fact]
    public void OpcNodes_MapNonFiniteValuesToNull_SoTheReportStillSerializes()
    {
        var driver = new ScriptedPlcDriver(Config("line1", "TemperatureC", "SpindleRpm", "Torque", "Flow"), (_, _, _) => Task.CompletedTask);
        driver.Store("TemperatureC", double.NaN);           // a server's "no reading", a PLC division by zero
        driver.Store("SpindleRpm", 1480.0);
        driver.Store("Torque", double.PositiveInfinity);
        driver.Store("Flow", float.NegativeInfinity);

        var nodes = OpcNodeMap.Build(new[] { driver }, goodOnly: true);
        Assert.Null(nodes["line1/TemperatureC"]);
        Assert.Null(nodes["line1/Torque"]);
        Assert.Null(nodes["line1/Flow"]);
        Assert.Equal(1480.0, nodes["line1/SpindleRpm"]);

        // The IndustrialOT component (with every driver's health) and the spooled report serialize.
        var data = new SystemInfoData
        {
            Hostname = "IPC-07",
            IndustrialOt = new IndustrialOtData { AdsState = "DISABLED", OpcNodes = nodes, PlcDrivers = new() { driver.GetHealth() } }
        };
        var component = new Heimdall.Agent.Daemon.Reporting.IndustrialOtComponentContributor().CreateComponent(data);
        using var json = System.Text.Json.JsonDocument.Parse(component!.DataJson);
        Assert.Equal(System.Text.Json.JsonValueKind.Null, json.RootElement.GetProperty("OpcNodes").GetProperty("line1/TemperatureC").ValueKind);
        Assert.Equal("line1", json.RootElement.GetProperty("PlcDrivers")[0].GetProperty("Name").GetString());
        Assert.NotEmpty(System.Text.Json.JsonSerializer.Serialize(data));
    }

    [Fact]
    public void OpcNodes_OfDriversWhoseNamesAndFieldsContainDots_DoNotCollide()
    {
        // Both pass the validator; with "{driver}.{field}" both were "press.line.Speed" and every report cycle threw.
        var press = new ScriptedPlcDriver(Config("press", "line.Speed"), (_, _, _) => Task.CompletedTask);
        var pressLine = new ScriptedPlcDriver(Config("press.line", "Speed"), (_, _, _) => Task.CompletedTask);
        Assert.DoesNotContain(AgentConfigValidator.Validate(new AgentConfig { PlcDrivers = { press.Config, pressLine.Config } }),
            i => i.IsError && (i.Field.EndsWith(".Name", StringComparison.Ordinal) || i.Field.EndsWith(".Field", StringComparison.Ordinal)));
        press.Store("line.Speed", 12.0);
        pressLine.Store("Speed", 34.0);

        var nodes = OpcNodeMap.Build(new IPlcDriver[] { press, pressLine }, goodOnly: true);
        Assert.Equal(12.0, nodes["press/line.Speed"]);
        Assert.Equal(34.0, nodes["press.line/Speed"]);
        Assert.Equal(2, OpcNodeMap.Build(new IPlcDriver[] { press, pressLine }, goodOnly: false).Count);
    }

    [Fact]
    public void Block_IsNotBuilt_BeforeAnyPointWasRead()
    {
        Assert.Null(PlcMemoryBlockBuilder.Build(Config(), new Dictionary<string, PlcPointSample>()));
    }

    /// <summary>
    /// Every point bad: the block still goes out with the same source identity but no value (never a bad point's last
    /// one) and bad quality, so the backend clears the block's station values at once (follow-up plc-all-bad-clear).
    /// </summary>
    [Fact]
    public void Block_WithEveryPointBad_IsSentEmpty_WithTheSameSource_AndBadQuality()
    {
        var config = Config("line1", "SpindleRpm", "TemperatureC");
        config.StationId = "CNC-07";
        var now = DateTimeOffset.UtcNow;
        var good = PlcMemoryBlockBuilder.Build(config, new Dictionary<string, PlcPointSample>
        {
            ["SpindleRpm"] = new("SpindleRpm", 1480.0, true, now),
            ["TemperatureC"] = new("TemperatureC", 61.5, true, now)
        })!;
        var bad = PlcMemoryBlockBuilder.Build(config, new Dictionary<string, PlcPointSample>
        {
            // MarkAllBad keeps the last value on a bad sample: it must not be sent.
            ["SpindleRpm"] = new("SpindleRpm", 1480.0, false, now.AddSeconds(5)),
            ["TemperatureC"] = new("TemperatureC", 61.5, false, now.AddSeconds(4))
        });

        Assert.NotNull(bad);
        Assert.Equal(QualityCode.QualityBad, bad!.Quality);
        Assert.Empty(bad.StructuredValue.StructValue.Fields);
        Assert.False(PlcMemoryBlockBuilder.CarriesValues(bad));
        Assert.True(PlcMemoryBlockBuilder.CarriesValues(good));
        Assert.Equal(PlcMemoryChangeGate.Source("ipc-1", good), PlcMemoryChangeGate.Source("ipc-1", bad));
        Assert.Equal(good.Metadata, bad.Metadata);
        Assert.Equal(now.AddSeconds(5), bad.Timestamp.ToDateTimeOffset());
        Assert.Null(StationTelemetryExtractor.Extract(bad, out _)); // the backend's "no station field left" path
    }

    [Fact]
    public void AdsAddress_IsSplitIntoNetIdAndPort()
    {
        Assert.Equal(("5.80.201.44.1.1", 852u), PlcMemoryBlockBuilder.SplitAmsAddress("5.80.201.44.1.1:852"));
        Assert.Equal(("5.80.201.44.1.1", 851u), PlcMemoryBlockBuilder.SplitAmsAddress("5.80.201.44.1.1"));
    }

    private sealed class StubIdentity : IMachineIdentity
    {
        public string MachineIdentifier => "ipc-test-1";
        public string Source => "test";
        public string ResolveMacAddress(IEnumerable<NetworkAdapterInfo>? adapters = null) => string.Empty;
    }

    private sealed class ScriptedFactory : IPlcDriverFactory
    {
        public List<ScriptedPlcDriver> Created { get; } = new();

        /// <summary>The agent CA bundle each driver was created with.</summary>
        public List<string?> TrustBundles { get; } = new();

        /// <summary>The session every created driver runs; by default it connects, stores 42 and waits.</summary>
        public Func<ScriptedPlcDriver, int, CancellationToken, Task>? Session { get; set; }

        public IPlcDriver? Create(PlcDriverConfig config, AgentConfig agentConfig)
        {
            lock (TrustBundles) TrustBundles.Add(agentConfig.TrustedCaCertificatesPem);
            var driver = new ScriptedPlcDriver(config, Session ?? (async (d, _, ct) =>
            {
                d.Connected();
                foreach (var p in d.Config.Points) d.Store(p.Field, 42.0);
                await Task.Delay(Timeout.Infinite, ct);
            }));
            lock (Created) Created.Add(driver);
            return driver;
        }
    }

    private (PlcDriverHost Host, ConfigurationService Config, ScriptedFactory Factory, RecordingMqttClient Mqtt) CreateHost(params PlcDriverConfig[] drivers) =>
        CreateHost(null, drivers);

    private (PlcDriverHost Host, ConfigurationService Config, ScriptedFactory Factory, RecordingMqttClient Mqtt) CreateHost(TimeProvider? clock, params PlcDriverConfig[] drivers)
    {
        var config = new AgentConfig { PlcDrivers = drivers.ToList() };
        var service = new ConfigurationService(NullLogger<ConfigurationService>.Instance, config,
            Heimdall.Agent.Daemon.Infrastructure.Persistence.AgentPaths.ForRoot(_root));
        var factory = new ScriptedFactory();
        var mqtt = new RecordingMqttClient();
        return (new PlcDriverHost(service, factory, mqtt, new StubIdentity(), NullLogger<PlcDriverHost>.Instance, clock), service, factory, mqtt);
    }

    [Fact]
    public async Task StopDrivers_CancelsEveryDriverFirst_AndAwaitsThemTogether()
    {
        // Each driver needs a moment to close; here: until every driver has been told to stop. Stopped one
        // after another, the first would wait out the stop timeout for a cancellation that has not come yet.
        int cancelled = 0;
        var allCancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var (host, _, factory, _) = CreateHost(Config("line1"), Config("line2"), Config("line3"));
        factory.Session = async (d, _, ct) =>
        {
            d.Connected();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                if (Interlocked.Increment(ref cancelled) == 3) allCancelled.TrySetResult();
                await allCancelled.Task;
                throw;
            }
        };
        await host.ApplyConfigurationAsync(CancellationToken.None);
        await PlcTestWait.UntilAsync(() => factory.Created.Count == 3 && factory.Created.All(d => d.State == PlcConnectionState.Connected),
            TimeSpan.FromSeconds(5), "three connected drivers");

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await host.StopDriversAsync().WaitAsync(TimeSpan.FromSeconds(60));

        Assert.True(stopwatch.Elapsed < TimeSpan.FromSeconds(5), $"stopping took {stopwatch.Elapsed}");
        Assert.All(factory.Created, d => Assert.Equal(PlcConnectionState.Stopped, d.State));
        Assert.Empty(host.Drivers);
    }

    [Fact]
    public async Task Host_RestartsTheDrivers_WhenTheAgentCaBundleChanges()
    {
        using var rsa = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=Plant CA 2027", rsa,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new System.Security.Cryptography.X509Certificates.X509BasicConstraintsExtension(true, false, 0, true));
        using var ca = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
        string rotated = ca.ExportCertificatePem();

        var (host, service, factory, _) = CreateHost(Config("line1"));
        await host.ApplyConfigurationAsync(CancellationToken.None);
        Assert.Single(factory.Created);

        // A signed UPDATE_CONFIG that rotates only the agent's CA bundle.
        Assert.True(service.TryUpdate(c => c.TrustedCaCertificatesPem = rotated, out var problems), string.Join("; ", problems));
        await host.ApplyConfigurationAsync(CancellationToken.None);

        Assert.Equal(2, factory.Created.Count);
        lock (factory.TrustBundles) Assert.Equal(new[] { null, rotated }, factory.TrustBundles);
        await PlcTestWait.UntilAsync(() => factory.Created[0].State == PlcConnectionState.Stopped, TimeSpan.FromSeconds(5), "the old driver to stop");
        await host.ApplyConfigurationAsync(CancellationToken.None); // unchanged: no restart
        Assert.Equal(2, factory.Created.Count);
        await host.StopDriversAsync();
    }

    [Fact]
    public async Task Host_KeepsPublishing_WhenTheWallClockStepsBack()
    {
        var clock = new PlcTestClock();
        var line1 = Config("line1");
        line1.PublishIntervalMs = 60_000;
        var (host, _, _, mqtt) = CreateHost(clock, line1);
        await host.ApplyConfigurationAsync(CancellationToken.None);
        await PlcTestWait.UntilAsync(() => host.Drivers[0].GetHealth().PointsGood == 2, TimeSpan.FromSeconds(5), "driver values");
        await host.PublishDueAsync(CancellationToken.None);
        Assert.Single(mqtt.Published);

        // NTP (or an operator) steps the clock back an hour; then the publish interval passes.
        clock.StepWallClock(TimeSpan.FromHours(-1));
        clock.Advance(TimeSpan.FromSeconds(60));
        var untilNext = await host.PublishDueAsync(CancellationToken.None);

        Assert.Equal(2, mqtt.Published.Count);
        Assert.InRange(untilNext, TimeSpan.Zero, TimeSpan.FromSeconds(5)); // the next wake-up is not an hour away
        await host.StopDriversAsync();
    }

    [Fact]
    public async Task Host_KeepsApplyingConfigurationChanges_WhenTheWallClockStepsBack()
    {
        var clock = new PlcTestClock();
        var (host, service, factory, _) = CreateHost(clock, Config("line1"));
        await host.StartAsync(CancellationToken.None);
        try
        {
            await PlcTestWait.UntilAsync(() => host.Drivers.Count == 1, TimeSpan.FromSeconds(5), "the configured driver");
            clock.StepWallClock(TimeSpan.FromHours(-1));

            Assert.True(service.TryUpdate(c => c.PlcDrivers = new List<PlcDriverConfig> { Config("line1"), Config("line2") }, out var problems), string.Join("; ", problems));
            // Checked every 5 s on the monotonic clock, not an hour later.
            await PlcTestWait.UntilAsync(() => host.Drivers.Count == 2, TimeSpan.FromSeconds(15), "the changed configuration");
            Assert.Equal(3, factory.Created.Count);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    [Fact]
    public async Task Host_RunsEnabledDrivers_AndPublishesTheirValuesOnPlcMemory()
    {
        var disabled = Config("spare");
        disabled.Enabled = false;
        var line1 = Config("line1");
        line1.PublishIntervalMs = 60_000; // the second publish below must not be due yet, however slow the machine
        var (host, _, factory, mqtt) = CreateHost(line1, disabled);

        await host.ApplyConfigurationAsync(CancellationToken.None);
        Assert.Equal(new[] { "line1" }, host.Drivers.Select(d => d.Config.Name));
        await PlcTestWait.UntilAsync(() => host.Drivers[0].GetHealth().PointsGood == 2, TimeSpan.FromSeconds(5), "driver values");

        await host.PublishDueAsync(CancellationToken.None);
        var (topic, message, qos) = Assert.Single(mqtt.Published);
        Assert.Equal("heimdall/devices/ipc-test-1/plc_memory", topic);
        Assert.Equal(0, qos);
        var block = Assert.IsType<AdsPlcMemoryBlock>(message);
        Assert.Equal(42.0, block.StructuredValue.StructValue.Fields["SpindleRpm"].DoubleValue);
        Assert.Equal(1, host.GetHealth()[0].PublishCount);

        // Not due again yet: nothing new is published.
        await host.PublishDueAsync(CancellationToken.None);
        Assert.Single(mqtt.Published);

        await host.StopDriversAsync();
        Assert.Single(factory.Created);
        Assert.Equal(PlcConnectionState.Stopped, factory.Created[0].State);
    }

    [Fact]
    public async Task Host_PublishesTheEmptyBlock_WhenEveryPointIsBad_WithoutCountingItAsPublishedValues()
    {
        var line1 = Config("line1");
        line1.PublishIntervalMs = 100;
        var clock = new PlcTestClock();
        var (host, _, factory, mqtt) = CreateHost(clock, line1);
        factory.Session = async (d, _, ct) =>
        {
            d.Connected();
            foreach (var p in d.Config.Points) d.Store(p.Field, 42.0, good: false);
            await Task.Delay(Timeout.Infinite, ct);
        };
        await host.ApplyConfigurationAsync(CancellationToken.None);
        await PlcTestWait.UntilAsync(() => host.Drivers[0].Values.Count == 2, TimeSpan.FromSeconds(5), "bad driver values");

        await host.PublishDueAsync(CancellationToken.None);

        var block = Assert.IsType<AdsPlcMemoryBlock>(Assert.Single(mqtt.Published).Message);
        Assert.Equal(QualityCode.QualityBad, block.Quality);
        Assert.Empty(block.StructuredValue.StructValue.Fields);
        Assert.Equal(0, host.GetHealth()[0].PublishCount);
        Assert.Null(host.GetHealth()[0].LastPublishedAt);
        await host.StopDriversAsync();
    }

    [Fact]
    public async Task Host_DoesNotPublish_WhileMqttIsDisconnected()
    {
        var (host, _, _, mqtt) = CreateHost(Config("line1"));
        mqtt.IsConnected = false;
        await host.ApplyConfigurationAsync(CancellationToken.None);
        await PlcTestWait.UntilAsync(() => host.Drivers[0].GetHealth().PointsGood == 2, TimeSpan.FromSeconds(5), "driver values");

        await host.PublishDueAsync(CancellationToken.None);

        Assert.Empty(mqtt.Published);
        Assert.Equal(0, host.GetHealth()[0].PublishCount);
        await host.StopDriversAsync();
    }

    [Fact]
    public async Task Host_RestartsDrivers_WhenTheirConfigurationChanges_AndStopsRemovedOnes()
    {
        var (host, service, factory, _) = CreateHost(Config("line1"));
        await host.ApplyConfigurationAsync(CancellationToken.None);
        await host.ApplyConfigurationAsync(CancellationToken.None); // unchanged: no restart
        Assert.Single(factory.Created);

        Assert.True(service.TryUpdate(c => c.PlcDrivers = new List<PlcDriverConfig> { Config("line1", "SpindleRpm"), Config("line2") }, out var problems), string.Join("; ", problems));
        await host.ApplyConfigurationAsync(CancellationToken.None);

        Assert.Equal(3, factory.Created.Count);
        Assert.Equal(new[] { "line1", "line2" }, host.Drivers.Select(d => d.Config.Name));
        await PlcTestWait.UntilAsync(() => factory.Created[0].State == PlcConnectionState.Stopped, TimeSpan.FromSeconds(5), "the old driver to stop");

        Assert.True(service.TryUpdate(c => c.PlcDrivers = new List<PlcDriverConfig>(), out _));
        await host.ApplyConfigurationAsync(CancellationToken.None);
        Assert.Empty(host.Drivers);
        Assert.All(factory.Created, d => Assert.Equal(PlcConnectionState.Stopped, d.State));
    }
}
