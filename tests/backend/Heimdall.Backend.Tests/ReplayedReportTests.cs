using System.Text.Json;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.ClientPcMetrics;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Protos;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Reports an agent replays from its offline spool after an outage (review finding main-11) are old: they keep the client
/// PC's current state and their resource values go under the minute they were collected, not the minute they arrived.
/// </summary>
public class ReplayedReportTests
{
    private static readonly DateTimeOffset Arrival = DateTimeOffset.UtcNow;

    // ---- agent ------------------------------------------------------------------------------------------------

    private sealed class OneReportSpool : ITelemetrySpooler
    {
        public string? Payload { get; set; }
        public int PendingCount => Payload == null ? 0 : 1;
        public long TotalSizeBytes => Payload?.Length ?? 0;
        public Task SpoolPayloadAsync(string payloadJson) { Payload = payloadJson; return Task.CompletedTask; }
        public async Task<int> DrainSpoolAsync(Func<string, Task<bool>> sendDelegate)
        {
            if (Payload == null) return 0;
            var sent = await sendDelegate(Payload);
            if (sent) Payload = null;
            return sent ? 1 : 0;
        }
    }

    private sealed class RecordingMqtt : IMqttAgentClient
    {
        public readonly List<SystemInfoRequest> Published = new();
        public readonly TaskCompletionSource Second = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsConnected => true;
        public string BrokerHost => "test";
        public int BrokerPort => 1883;
        public Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task<bool> PublishProtobufAsync<T>(string topic, T message, int qos = 1, CancellationToken cancellationToken = default) where T : Google.Protobuf.IMessage
        {
            lock (Published)
            {
                Published.Add(SystemInfoRequest.Parser.ParseFrom(Google.Protobuf.MessageExtensions.ToByteArray(message)));
                if (Published.Count == 2) Second.TrySetResult();
            }
            return Task.FromResult(true);
        }
        public Task<bool> PublishRawAsync(string topic, byte[] payload, int qos = 1, CancellationToken cancellationToken = default) => Task.FromResult(true);
        public Task SubscribeToCommandsAsync(string machineIdentifier, Func<ServerCommand, Task> onCommandReceived, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private static SystemInfoData AgentReport(DateTimeOffset at) => new()
    {
        Hostname = "IPC-07",
        MachineIdentifier = "7c9e6679-7425-40de-944b-e07fc1f90ae7",
        MacAddress = "02:91:48:86:5B:7B",
        LastOnline = at,
        Disk = new DiskData { TotalFreeGB = 120, OsDriveFreeGB = 80 },
        LiveTelemetry = new LiveTelemetryData { CpuLoad = "12.5%", CpuUsagePercent = 12.5, RamUsage = "40.0%", RamUsagePercent = 40, Timestamp = at }
    };

    [Fact]
    public async Task Agent_MarksTheReportsItDrainsFromItsSpool_AsReplayed()
    {
        var mqtt = new RecordingMqtt();
        var spool = new OneReportSpool { Payload = JsonSerializer.Serialize(AgentReport(Arrival.AddHours(-1))) };
        var reporter = new SystemInfoReporter(NullLogger<SystemInfoReporter>.Instance,
            new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig()), mqtt, spooler: spool);

        await reporter.ReportInfoAsync(AgentReport(Arrival)); // a live report gets through, then the spool drains
        await mqtt.Second.Task.WaitAsync(TimeSpan.FromSeconds(10));

        lock (mqtt.Published)
        {
            var live = mqtt.Published[0];
            Assert.True(live.HasReplayed);
            Assert.False(live.Replayed);
            var drained = mqtt.Published[1];
            Assert.True(drained.Replayed);
            Assert.Equal(Arrival.AddHours(-1), drained.LastOnline.ToDateTimeOffset());
        }
    }

    // ---- backend ----------------------------------------------------------------------------------------------

    private sealed class RecordingMetrics : IClientPcMetricsSink
    {
        public readonly List<(DateTimeOffset At, ClientPcResourceSample Sample)> Samples = new();
        public void Record(Guid clientPcId, string? organizationId, DateTimeOffset receivedAt, ClientPcResourceSample sample) => Samples.Add((receivedAt, sample));
    }

    private static SystemInfoRequest Report(string machineId, DateTimeOffset agentTime, double freeGb, double cpu, string osVersion, bool? replayed)
    {
        var request = new SystemInfoRequest
        {
            Hostname = "ipc-replay",
            MachineIdentifier = machineId,
            MacAddress = "02:00:00:00:11:" + machineId[^2..],
            LastOnline = Timestamp.FromDateTimeOffset(agentTime),
            DiskInfo = new DiskInfo { TotalFreeGb = freeGb, OsDriveFreeGb = freeGb }
        };
        if (replayed is { } flag) request.Replayed = flag;
        request.Components.Add(new InventoryComponent { Name = "Software", Type = "software", Technology = "Agent", DataJson = JsonSerializer.Serialize(new { OsVersion = osVersion }) });
        request.Components.Add(new InventoryComponent { Name = "Live Telemetry", Type = "telemetry", DataJson = JsonSerializer.Serialize(new { CpuUsagePercent = cpu, RamUsagePercent = 50.0 }) });
        return request;
    }

    private static async Task IngestAsync(TestDbContextFactory factory, RecordingMetrics metrics, SystemInfoRequest request, DateTimeOffset receivedAt)
    {
        await using var db = factory.CreateDbContext();
        var ingestion = new TelemetryIngestionService(NullLogger<TelemetryIngestionService>.Instance, new ControllerRepository(db), factory,
            new HostingEnvironment { EnvironmentName = "Test" }, new ConfigurationBuilder().Build(), clientPcMetrics: metrics);
        Assert.True((await ingestion.ProcessSystemInfoAsync(request, receivedAt: receivedAt)).Success);
    }

    private static async Task<ClientPc> StoredAsync(TestDbContextFactory factory)
    {
        await using var db = factory.CreateDbContext();
        return await db.ClientPcs.AsNoTracking().SingleAsync();
    }

    [Theory]
    [InlineData(true)]   // the agent says so
    [InlineData(false)]  // an older agent without the flag: older than its latest live report
    public async Task ReplayedReport_KeepsTheCurrentState_AndIsFiledUnderItsOwnMinute(bool agentFlagsReplays)
    {
        var machineId = "HMD-REPLAY-" + Guid.NewGuid().ToString("N")[..6] + (agentFlagsReplays ? "01" : "02");
        var factory = TestSupport.NewFactory("replay");
        var metrics = new RecordingMetrics();

        await IngestAsync(factory, metrics, Report(machineId, Arrival, freeGb: 100, cpu: 10, "Windows 11 24H2", agentFlagsReplays ? false : null), Arrival);
        // The spool drains: an hour-old report with the values of then.
        await IngestAsync(factory, metrics, Report(machineId, Arrival.AddHours(-1), freeGb: 50, cpu: 90, "Windows 11 23H2", agentFlagsReplays ? true : null), Arrival.AddSeconds(2));

        var pc = await StoredAsync(factory);
        Assert.Equal(100, pc.FreeDiskSpace!.TotalFreeGB);
        Assert.Equal(10, pc.ResourceAverages!.CpuUsageAverage);
        Assert.Equal("Windows 11 24H2", pc.SystemMetadata!.RootElement.GetProperty("OsVersion").GetString());
        Assert.Equal(Arrival.AddSeconds(2), pc.LastOnline); // the replay's arrival: the device is reachable

        Assert.Equal(2, metrics.Samples.Count);
        Assert.Equal((Arrival, 10d), (metrics.Samples[0].At, metrics.Samples[0].Sample.CpuPercent!.Value));
        Assert.Equal((Arrival.AddHours(-1), 90d), (metrics.Samples[1].At, metrics.Samples[1].Sample.CpuPercent!.Value));
    }

    [Fact]
    public async Task ReplayedReport_IsDatedWithTheAgentsClockOffset()
    {
        var machineId = "HMD-REPLAY-" + Guid.NewGuid().ToString("N")[..6] + "03";
        var factory = TestSupport.NewFactory("replay-offset");
        var metrics = new RecordingMetrics();

        // The agent's clock is ten minutes behind.
        await IngestAsync(factory, metrics, Report(machineId, Arrival.AddMinutes(-10), 100, 10, "Windows 11", replayed: false), Arrival);
        await IngestAsync(factory, metrics, Report(machineId, Arrival.AddMinutes(-70), 50, 90, "Windows 11", replayed: true), Arrival.AddSeconds(1));
        // A replay claiming to be from the future (by the backend's clock) is not filed at all.
        await IngestAsync(factory, metrics, Report(machineId, Arrival.AddMinutes(5), 50, 95, "Windows 11", replayed: true), Arrival.AddSeconds(2));

        Assert.Equal(new[] { Arrival, Arrival.AddHours(-1) }, metrics.Samples.Select(s => s.At));
    }
}
