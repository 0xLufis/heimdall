using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Extensions;
using Heimdall.Agent.Daemon.Infrastructure.Plugins;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.Telemetry;
using Heimdall.Contracts.Extensions;
using Heimdall.Contracts.Mqtt;
using Heimdall.Contracts.Plugins;
using Heimdall.Shared.Protos;
using Google.Protobuf;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using ExtensionRegistry = Heimdall.Agent.Daemon.Extensions.ExtensionRegistry;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Review finding plugins-14: telemetry and events posted to the extension API were queued without limit, never sent,
/// and answered 202. They are now kept in bounded queues (oldest dropped and counted), forwarded on the device's MQTT
/// telemetry and events topics, and the request bodies are limited. With forwarding, the extension API requires its key
/// of every caller (review sweep-03): one is generated on the first start and handed to plugins with 'localapi'.
/// </summary>
public class ExtensionForwardingTests : IDisposable
{
    private const string Key = "extension-key-0123456789";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall_extension_fwd_" + Guid.NewGuid().ToString("N"));
    private readonly InMemoryConfigService _config = new(new AgentConfig { ExtensionPayloadMaxBytes = 4096 });

    public void Dispose() => TestDirectory.TryDelete(_root);

    private ExtensionRegistry Registry() => new(_config, NullLogger<ExtensionRegistry>.Instance);

    private static CustomTelemetrySubmission Telemetry(params (string Key, double Value)[] metrics) => new()
    {
        Source = "custom-sensor",
        Metrics = metrics.Select(m => new CustomMetricPoint { Key = m.Key, Value = m.Value, Unit = "C" }).ToList()
    };

    [Fact]
    public async Task QueuedPoints_GoOutAsATelemetryBatch_ThatTheBackendDecodesAndRoutesToTheStation()
    {
        var registry = Registry();
        Assert.True(registry.EnqueueTelemetry(Telemetry(("OP10.spindle_temp", 71.5), ("vibration", 0.03)), out _));
        var mqtt = new FakeMqtt();
        var forwarder = new ExtensionForwarder(registry, mqtt, () => "pc-1", NullLogger<ExtensionForwarder>.Instance);

        var (points, events) = await forwarder.ForwardAsync(CancellationToken.None);

        Assert.Equal((2, 0), (points, events));
        var (topic, message) = Assert.Single(mqtt.Published);
        Assert.Equal(MqttTopics.Telemetry("pc-1"), topic);
        var batch = Assert.IsType<TelemetryBatchRequest>(message);
        Assert.Equal("pc-1", batch.MachineIdentifier);

        // What the backend's telemetry channel does with it.
        var decoded = TelemetryBatchDecoder.Decode(batch.PayloadBytes.ToByteArray(), batch.IsCompressed, batch.CompressionAlgorithm);
        Assert.Equal(new[] { "Extension:custom-sensor:OP10.spindle_temp", "Extension:custom-sensor:vibration" }, decoded.Select(p => p.CanonicalKey));
        Assert.Equal(71.5, decoded[0].Value.DoubleValue);
        var station = new DataPointStation(Guid.NewGuid(), "org-1", new[] { "OP10" });
        var routed = TelemetryDataPointRouter.Route(decoded, new[] { station }, DateTimeOffset.UtcNow);
        Assert.Equal(2, Assert.Single(routed.Stations).Metrics.Count);
        Assert.Equal(0, registry.Counters.QueuedPoints);
    }

    [Fact]
    public async Task Events_GoOutWithAnExtensionSource_ThatCannotPoseAsTheAgentsOwn()
    {
        var registry = Registry();
        Assert.True(registry.EnqueueEvent(new CustomEventSubmission
        {
            Source = "AgentCommand",
            Level = "warning",
            Message = "Glass contamination 85 %",
            Payload = new { index = 85 }
        }, out _));
        var mqtt = new FakeMqtt();
        var forwarder = new ExtensionForwarder(registry, mqtt, () => "pc-1", NullLogger<ExtensionForwarder>.Instance);

        Assert.Equal((0, 1), await forwarder.ForwardAsync(CancellationToken.None));

        var (topic, message) = Assert.Single(mqtt.Published);
        Assert.Equal(MqttTopics.Events("pc-1"), topic);
        var ev = Assert.IsType<AgentEventMessage>(message);
        Assert.Equal("Extension.AgentCommand", ev.Source);   // the backend applies "AgentCommand" events as command results
        Assert.Equal("Warning", ev.Level);
        Assert.Equal("Glass contamination 85 %", ev.Message);
        Assert.Contains("85", ev.PayloadJson);
        Assert.StartsWith("extension:", ev.EventId);
    }

    [Fact]
    public async Task WhileTheBrokerDoesNotTakeThem_PointsAndEventsWait_AndAFailedBatchGoesBackToTheFront()
    {
        var registry = Registry();
        Assert.True(registry.EnqueueTelemetry(Telemetry(("a", 1), ("b", 2)), out _));
        Assert.True(registry.EnqueueEvent(new CustomEventSubmission { Level = "Info", Message = "first" }, out _));
        var mqtt = new FakeMqtt { Connected = false };
        var forwarder = new ExtensionForwarder(registry, mqtt, () => "pc-1", NullLogger<ExtensionForwarder>.Instance);

        Assert.Equal((0, 0), await forwarder.ForwardAsync(CancellationToken.None));
        Assert.Equal((2, 1), (registry.Counters.QueuedPoints, registry.Counters.QueuedEvents));

        mqtt.Connected = true;
        mqtt.Accept = false;
        Assert.Equal((0, 0), await forwarder.ForwardAsync(CancellationToken.None));
        Assert.Equal(2, registry.Counters.QueuedPoints);
        Assert.True(registry.EnqueueTelemetry(Telemetry(("c", 3)), out _));

        mqtt.Accept = true;
        Assert.Equal((3, 1), await forwarder.ForwardAsync(CancellationToken.None));
        var keys = mqtt.Published.Select(p => p.Message).OfType<TelemetryBatchRequest>()
            .SelectMany(b => TelemetryBatchDecoder.Decode(b.PayloadBytes.ToByteArray(), false, "none")).Select(p => p.CanonicalKey).ToList();
        Assert.Equal(new[] { "Extension:custom-sensor:a", "Extension:custom-sensor:b", "Extension:custom-sensor:c" }, keys);   // order kept
        Assert.Equal((0, 0), (registry.Counters.QueuedPoints, registry.Counters.QueuedEvents));
    }

    [Fact]
    public async Task ManyPoints_GoOutInBatchesTheBackendRoutesWhole()
    {
        var registry = Registry();
        Assert.True(registry.EnqueueTelemetry(Telemetry(Enumerable.Range(0, 450).Select(i => ($"m{i}", (double)i)).ToArray()), out _));
        var mqtt = new FakeMqtt();

        Assert.Equal((450, 0), await new ExtensionForwarder(registry, mqtt, () => "pc-1", NullLogger<ExtensionForwarder>.Instance).ForwardAsync(CancellationToken.None));
        Assert.Equal(new[] { 200, 200, 50 }, mqtt.Published.Select(p => TelemetryBatchDecoder.Decode(((TelemetryBatchRequest)p.Message).PayloadBytes.ToByteArray(), false, "none").Count));
        Assert.True(ExtensionForwarder.PointsPerBatch <= TelemetryDataPointRouter.MaxMetricsPerBatch);
    }

    [Fact]
    public void Queues_AreBounded_TheOldestIsDroppedAndCounted()
    {
        var registry = Registry();
        Assert.True(registry.EnqueueTelemetry(Telemetry(Enumerable.Range(0, ExtensionRegistry.MaxQueuedPoints + 5).Select(i => ($"m{i}", (double)i)).ToArray()), out _));
        Assert.Equal((ExtensionRegistry.MaxQueuedPoints, 5L), (registry.Counters.QueuedPoints, registry.Counters.DroppedPoints));
        Assert.Equal("m5", registry.TakeTelemetry(1).Single().Key);

        for (int i = 0; i < ExtensionRegistry.MaxQueuedEvents + 3; i++)
            Assert.True(registry.EnqueueEvent(new CustomEventSubmission { Level = "Info", Message = $"e{i}" }, out _));
        Assert.Equal((ExtensionRegistry.MaxQueuedEvents, 3L), (registry.Counters.QueuedEvents, registry.Counters.DroppedEvents));
        Assert.Equal("e3", registry.TakeEvents(1).Single().Message);

        // Bytes bound the queue as well: large events push out the oldest.
        var bytes = Registry();
        string big = new('x', ExtensionRegistry.MaxMessageLength);
        for (int i = 0; i < 1000; i++) Assert.True(bytes.EnqueueEvent(new CustomEventSubmission { Level = "Info", Message = big }, out _));
        Assert.True(bytes.Counters.DroppedEvents > 0);
        Assert.True(bytes.Counters.QueuedEvents * (long)(2 * big.Length) <= ExtensionRegistry.MaxQueuedEventBytes);
    }

    [Fact]
    public void InvalidSubmissions_AreRefusedWithTheReason()
    {
        var registry = Registry();
        Assert.False(registry.EnqueueTelemetry(new CustomTelemetrySubmission(), out var empty));
        Assert.Contains("at least one", empty);
        Assert.False(registry.EnqueueTelemetry(Telemetry(("", 1)), out _));
        Assert.False(registry.EnqueueTelemetry(Telemetry((new string('k', ExtensionRegistry.MaxKeyLength + 1), 1)), out _));
        Assert.False(registry.EnqueueTelemetry(Telemetry(("t", double.NaN)), out var nan));
        Assert.Contains("finite", nan);
        Assert.False(registry.EnqueueEvent(new CustomEventSubmission { Level = "Info", Message = " " }, out _));
        Assert.False(registry.EnqueueEvent(new CustomEventSubmission { Level = "Panic", Message = "x" }, out var level));
        Assert.Contains("Info, Warning, High, Critical", level);
        Assert.Equal((0, 0), (registry.Counters.QueuedPoints, registry.Counters.QueuedEvents));
    }

    [Fact]
    public async Task Api_NeedsTheKey_LimitsTheBody_AndAnswersWhatWasQueued()
    {
        var registry = Registry();
        await using var app = await StartApiAsync(registry);
        using var client = app.GetTestClient();

        async Task<HttpResponseMessage> Post(string path, string body, string? key = Key)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
            if (key != null) request.Headers.Add("X-Extension-Key", key);
            return await client.SendAsync(request);
        }

        const string telemetry = """{"source":"probe","metrics":[{"key":"OP10.temp","value":21.5},{"key":"OP10.rpm","value":1200}]}""";
        Assert.Equal(HttpStatusCode.Unauthorized, (await Post("/api/v1/extensions/telemetry", telemetry, key: null)).StatusCode);
        var accepted = await Post("/api/v1/extensions/telemetry", telemetry);
        Assert.Equal(HttpStatusCode.Accepted, accepted.StatusCode);
        Assert.Contains("\"queued\":2", await accepted.Content.ReadAsStringAsync());
        Assert.Equal(2, registry.Counters.QueuedPoints);

        Assert.Equal(HttpStatusCode.Accepted, (await Post("/api/v1/extensions/events", """{"source":"probe","level":"High","message":"Door open"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/api/v1/extensions/events", """{"level":"High"}""")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Post("/api/v1/extensions/telemetry", "not json")).StatusCode);

        // ExtensionPayloadMaxBytes (4096 here) limits the body; nothing of it is queued.
        string huge = """{"source":"probe","metrics":[""" + string.Join(",", Enumerable.Range(0, 200).Select(i => $$"""{"key":"k{{i}}","value":{{i}}}""")) + "]}";
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await Post("/api/v1/extensions/telemetry", huge)).StatusCode);
        Assert.Equal(2, registry.Counters.QueuedPoints);
    }

    [Fact]
    public async Task AgentStatus_ReportsTheBrokerConnectionAndTheLastDeliveredReport_NotInventedOnes()
    {
        // Review plugins-11: backendConnected was always true and lastReportTimeUtc the time of the request.
        var registry = Registry();
        var mqtt = new FakeMqtt { Connected = false };
        var reporter = new FixedReporter(_config);
        var plugins = new PluginManager(_config, TestPlugins.UnconfinedSandbox(_config), registry, NullLogger<PluginManager>.Instance);
        await using var app = await StartApiAsync(registry, new FixedSystemInfo(), reporter, plugins, mqtt);
        using var client = app.GetTestClient();

        using (var before = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/api/v1/agent/status")))
        {
            Assert.False(before.RootElement.GetProperty("backendConnected").GetBoolean());
            Assert.Equal(System.Text.Json.JsonValueKind.Null, before.RootElement.GetProperty("lastReportTimeUtc").ValueKind);
        }

        mqtt.Connected = true;
        reporter.Delivered = new DateTimeOffset(2026, 11, 18, 6, 30, 0, TimeSpan.Zero);
        using var after = System.Text.Json.JsonDocument.Parse(await client.GetStringAsync("/api/v1/agent/status"));
        Assert.True(after.RootElement.GetProperty("backendConnected").GetBoolean());
        Assert.Equal(reporter.Delivered, after.RootElement.GetProperty("lastReportTimeUtc").GetDateTimeOffset());
    }

    private sealed class FixedSystemInfo : ISystemInfoService
    {
        public SystemInfoData GetSystemInfo() => new() { Hostname = "ipc-07", MachineIdentifier = "m-7", LastOnline = DateTimeOffset.UtcNow };
        public List<Heimdall.Contracts.Drivers.DeviceDriver> GetInstalledDrivers() => new();
    }

    private sealed class FixedReporter : ISystemInfoReporter
    {
        private readonly IConfigurationService _config;
        public FixedReporter(IConfigurationService config) => _config = config;
        public DateTimeOffset? Delivered { get; set; }
        public DateTimeOffset? LastReportDeliveredUtc => Delivered;
        public Task<SystemInfoResponse?> ReportInfoAsync(SystemInfoData data) => Task.FromResult<SystemInfoResponse?>(null);
        public IConfigurationService GetConfigService() => _config;
        public Task<SystemInfoResponse?> TriggerSyncAsync() => Task.FromResult<SystemInfoResponse?>(null);
    }

    [Fact]
    public void Key_IsGeneratedOnTheFirstStart_KeptAcrossRestarts_AndAgentJsonWins()
    {
        string file = Path.Combine(_root, "state", ExtensionApiKey.KeyFileName);
        var first = ExtensionApiKey.Resolve(_ => null, file);
        Assert.Equal("generated", first.Source);
        string generated = first.Current(new AgentConfig());
        Assert.True(generated.Length >= 40);
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(file));

        var restarted = ExtensionApiKey.Resolve(_ => null, file);
        Assert.Equal(("file", generated), (restarted.Source, restarted.Current(new AgentConfig())));
        Assert.Equal("from-env-0123456789", ExtensionApiKey.Resolve(n => n == ExtensionApiKey.EnvironmentVariable ? "from-env-0123456789" : null, file).Current(new AgentConfig()));
        Assert.Equal("from-agent-json", restarted.Current(new AgentConfig { ExtensionApiKey = "from-agent-json" }));
        Assert.True(restarted.Matches(new AgentConfig(), generated));
        Assert.False(restarted.Matches(new AgentConfig { ExtensionApiKey = "from-agent-json" }, generated));
    }

    [Fact]
    public async Task PluginsWithLocalApi_ReceiveTheGeneratedKey_OthersDoNot()
    {
        var key = ExtensionApiKey.Resolve(_ => null, Path.Combine(_root, "state", ExtensionApiKey.KeyFileName));
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "sb") }.Trusting());
        var sandbox = TestPlugins.UnconfinedSandbox(config);
        var manager = new PluginManager(config, sandbox, new ExtensionRegistry(config, NullLogger<ExtensionRegistry>.Instance), NullLogger<PluginManager>.Instance, agentVersion: "2.0.0");
        var launcher = new FakeProcessLauncher();
        var host = new PluginHost(manager, config, sandbox, NullLogger<PluginHost>.Instance, NullLoggerFactory.Instance, launcher,
            dataRoot: Path.Combine(_root, "plugins"), tuneOptions: o => PluginTestDoubles.FastOptions(o.RestartPolicy), extensionKey: key);

        foreach (var (id, capability) in new[] { ("reporter", "localapi"), ("quiet", "network") })
        {
            var manifest = new PluginManifest
            {
                PluginId = id,
                Version = "1.0.0",
                Entrypoint = "run.sh",
                ManifestSchemaVersion = 2,
                Kind = PluginKinds.Service,
                Capabilities = new List<string> { capability },
                Confinement = new PluginConfinementOptions { Level = "none" }
            };
            Assert.True((await manager.InstallPluginAsync(TestPluginSigning.Sign(new PluginPackageBundle { Manifest = manifest, Files = new() { ["run.sh"] = "sleep 100" } }))).Success);
        }
        await host.ReconcileAsync();
        await PluginTestDoubles.WaitUntilAsync(() => launcher.Started.Count == 2);

        var started = launcher.Started.ToDictionary(p => p.StartInfo.Environment["HEIMDALL_PLUGIN_ID"]!);
        Assert.Equal(key.Current(config.Config), started["reporter"].StartInfo.Environment["HEIMDALL_EXTENSION_KEY"]);
        Assert.False(started["quiet"].StartInfo.Environment.ContainsKey("HEIMDALL_EXTENSION_KEY"));
        await host.StopAllAsync();
    }

    private async Task<WebApplication> StartApiAsync(ExtensionRegistry registry, ISystemInfoService? systemInfo = null, ISystemInfoReporter? reporter = null,
        IPluginManager? plugins = null, IMqttAgentClient? mqtt = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IConfigurationService>(_config);
        builder.Services.AddSingleton<IExtensionApiKey>(ExtensionApiKey.Resolve(n => n == ExtensionApiKey.EnvironmentVariable ? Key : null, "unused"));
        builder.Services.AddSingleton<IExtensionRegistry>(registry);
        // Services of routes a test does not call just have to be known.
        builder.Services.AddSingleton<ISystemInfoService>(_ => systemInfo!);
        builder.Services.AddSingleton<ISystemInfoReporter>(_ => reporter!);
        builder.Services.AddSingleton<IPluginManager>(_ => plugins!);
        builder.Services.AddSingleton<IMqttAgentClient>(_ => mqtt!);
        var app = builder.Build();
        app.MapExtensionApi();
        await app.StartAsync();
        return app;
    }

    private sealed class FakeMqtt : IMqttAgentClient
    {
        public ConcurrentQueue<(string Topic, IMessage Message)> Published { get; } = new();
        public bool Connected { get; set; } = true;
        public bool Accept { get; set; } = true;
        public bool IsConnected => Connected;
        public string BrokerHost => "test";
        public int BrokerPort => 1883;
        public Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken = default) => Task.FromResult(Connected);

        public Task<bool> PublishProtobufAsync<T>(string topic, T message, int qos = 1, CancellationToken cancellationToken = default) where T : IMessage
        {
            if (!Connected || !Accept) return Task.FromResult(false);
            Published.Enqueue((topic, message));
            return Task.FromResult(true);
        }

        public Task<bool> PublishRawAsync(string topic, byte[] payload, int qos = 1, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task SubscribeToCommandsAsync(string machineIdentifier, Func<ServerCommand, Task> onCommandReceived, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
