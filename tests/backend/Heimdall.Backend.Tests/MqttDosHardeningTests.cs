using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Heimdall.Backend.Api.Services.Mqtt;
using Heimdall.Backend.Api.Services.TelemetryHistory;
using Heimdall.Contracts.Mqtt;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Protocol;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// MQTT denial-of-service bounds (2026-11 security review, round 2): maximum packet size of the embedded
/// broker, bounded ingestion lanes for non-coalescable messages, capped and expiring quarantine records.
/// </summary>
public class MqttDosHardeningTests
{
    private static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public void LimitingStream_FollowsTheFraming_AndRefusesAnOverlongPacket()
    {
        var stream = new MqttPacketSizeLimitingStream(Stream.Null, maxPacketSize: 200);
        // PINGREQ (no body), then a PUBLISH of 127 + 2 bytes in two pieces, then a 128-byte length (two length bytes).
        stream.Inspect([0xC0, 0x00]);
        var publish = new byte[] { 0x30, 0x7F }.Concat(new byte[127]).ToArray();
        stream.Inspect(publish.AsSpan(0, 50));
        stream.Inspect(publish.AsSpan(50));
        stream.Inspect([0x30, 0x80, 0x01]);
        stream.Inspect(new byte[128]);
        // 0x30, length 300 (0xAC 0x02): over the limit as soon as the length is complete.
        var ex = Assert.Throws<MqttPacketTooLargeException>(() => stream.Inspect([0x30, 0xAC, 0x02]));
        Assert.Equal(303, ex.PacketSize);
        Assert.Throws<IOException>(() => new MqttPacketSizeLimitingStream(Stream.Null, 1 << 30).Inspect([0x30, 0xFF, 0xFF, 0xFF, 0xFF]));
    }

    [Fact]
    public async Task Broker_DisconnectsAClientSendingAPacketOverTheMaximum()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HEIMDALL_AGENT_KEY"] = "k",
            ["MQTT_MAX_PACKET_SIZE"] = "4096"
        }).Build();
        await using var broker = new MqttBrokerService(NullLogger<MqttBrokerService>.Instance,
            Options.Create(new MqttOptions { EmbeddedBrokerPort = FreeTcpPort() }), configuration, new HostingEnvironment { EnvironmentName = "Production" });
        await broker.StartAsync();

        var factory = new MqttClientFactory();
        using var backend = factory.CreateMqttClient();
        await backend.ConnectAsync(factory.CreateClientOptionsBuilder().WithTcpServer("127.0.0.1", broker.Port)
            .WithCredentials(MqttUserNames.BackendUserName, broker.InternalClientPassword).Build());
        var received = new ConcurrentQueue<int>();
        backend.ApplicationMessageReceivedAsync += e =>
        {
            received.Enqueue((int)e.ApplicationMessage.Payload.Length);
            return Task.CompletedTask;
        };
        await backend.SubscribeAsync(MqttTopics.SystemInfoWildcard, MqttQualityOfServiceLevel.AtLeastOnce);

        using var agent = factory.CreateMqttClient();
        await agent.ConnectAsync(factory.CreateClientOptionsBuilder().WithTcpServer("127.0.0.1", broker.Port)
            .WithCredentials(MqttUserNames.AgentUserName("HW-A"), "k").Build());
        await agent.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(MqttTopics.SystemInfo("HW-A")).WithPayload(new byte[1000])
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        try
        {
            await agent.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(MqttTopics.SystemInfo("HW-A")).WithPayload(new byte[64 * 1024])
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        }
        catch (Exception)
        {
            // The broker closes the connection instead of acknowledging.
        }

        var deadline = Environment.TickCount64 + 5000;
        while ((agent.IsConnected || received.IsEmpty) && Environment.TickCount64 < deadline) await Task.Delay(25);
        Assert.False(agent.IsConnected);
        await Task.Delay(200);
        Assert.Equal(new[] { 1000 }, received.ToArray());
        Assert.Equal(1, broker.OversizedPackets);

        // The backend's own client may publish larger commands (plugin packages) to an agent.
        using var commands = factory.CreateMqttClient();
        await commands.ConnectAsync(factory.CreateClientOptionsBuilder().WithTcpServer("127.0.0.1", broker.Port)
            .WithCredentials(MqttUserNames.AgentUserName("HW-A"), "k").Build());
        var command = new TaskCompletionSource<int>();
        commands.ApplicationMessageReceivedAsync += e =>
        {
            command.TrySetResult((int)e.ApplicationMessage.Payload.Length);
            return Task.CompletedTask;
        };
        await commands.SubscribeAsync(MqttTopics.Commands("HW-A"), MqttQualityOfServiceLevel.AtLeastOnce);
        await backend.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(MqttTopics.Commands("HW-A")).WithPayload(new byte[64 * 1024])
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Assert.Equal(64 * 1024, await command.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.True(backend.IsConnected);
    }

    private static MqttIngestionItem Item(string lane, int seq, string channel, int size = 4) =>
        new(lane, $"heimdall/devices/{lane}/{channel}", channel, new byte[Math.Max(4, size)].Select((_, i) => i < 4 ? BitConverter.GetBytes(seq)[i] : (byte)0).ToArray(),
            null, DateTimeOffset.UtcNow);

    [Fact]
    public async Task FullLane_OfSystemInfoAndEvents_OverrunsAtMostTwiceTheCapacity()
    {
        var gate = new TaskCompletionSource();
        var processed = new ConcurrentQueue<int>();
        await using var dispatcher = new MqttIngestionDispatcher(async (item, _) =>
        {
            if (BitConverter.ToInt32(item.Payload) == 0) await gate.Task;
            processed.Enqueue(BitConverter.ToInt32(item.Payload));
        }, NullLogger.Instance, parallelism: 1, laneCapacity: 3);

        dispatcher.Enqueue(Item("ipc", 0, MqttTopics.SystemInfoChannel));
        await Task.Delay(50);
        for (var i = 1; i <= 10; i++) dispatcher.Enqueue(Item("ipc", i, MqttTopics.EventsChannel));
        Assert.Equal(6, dispatcher.GetStats().Pending);
        Assert.Equal(4, dispatcher.GetStats().Overflowed);
        gate.SetResult();
        Assert.True(await dispatcher.WaitForIdleAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { 0, 1, 2, 3, 4, 5, 6 }, processed.ToArray());
        Assert.Equal(0, dispatcher.GetStats().PendingBytes);
    }

    [Fact]
    public async Task PendingBytes_AcrossAllLanes_AreBounded()
    {
        var gate = new TaskCompletionSource();
        await using var dispatcher = new MqttIngestionDispatcher(async (_, _) => await gate.Task,
            NullLogger.Instance, parallelism: 1, laneCapacity: 1000, maxPendingBytes: 10_000);
        dispatcher.Enqueue(Item("hold", 0, MqttTopics.EventsChannel));
        await Task.Delay(50);
        for (var lane = 0; lane < 20; lane++) dispatcher.Enqueue(Item($"ipc-{lane}", lane, MqttTopics.EventsChannel, size: 1000));
        var stats = dispatcher.GetStats();
        Assert.Equal(10, stats.Pending);
        Assert.Equal(10, stats.Overflowed);
        Assert.True(stats.PendingBytes <= 10_000);
        gate.SetResult();
    }

    [Fact]
    public async Task QuarantineRecords_ExpireAfterTheRetention()
    {
        var factory = TestSupport.NewFactory("quarantine-retention");
        await using (var seed = factory.CreateDbContext())
        {
            seed.MalformedTelemetryRecords.AddRange(
                new MalformedTelemetryRecord { IngestionChannel = "MQTT_telemetry", ErrorReason = "old", RawPayload = "x", QuarantinedAt = DateTimeOffset.UtcNow.AddDays(-15) },
                new MalformedTelemetryRecord { IngestionChannel = "MQTT_telemetry", ErrorReason = "new", RawPayload = "y", QuarantinedAt = DateTimeOffset.UtcNow.AddDays(-13) },
                new MalformedTelemetryRecord { IngestionChannel = "MQTT_telemetry", ErrorReason = "kept", RawPayload = "z", QuarantinedAt = DateTimeOffset.UtcNow.AddDays(-20) });
            await seed.SaveChangesAsync();
        }
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<AppDbContext>>(factory);
        var scopes = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        await new TelemetryHistoryRecorder(scopes, NullLogger<TelemetryHistoryRecorder>.Instance,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Telemetry:QuarantineRetentionDays"] = "30" }).Build()).RunOnceAsync();
        await using (var db = factory.CreateDbContext()) Assert.Equal(3, await db.MalformedTelemetryRecords.CountAsync());

        await new TelemetryHistoryRecorder(scopes, NullLogger<TelemetryHistoryRecorder>.Instance).RunOnceAsync();
        await using (var db = factory.CreateDbContext())
        {
            Assert.Equal(new[] { "new" }, await db.MalformedTelemetryRecords.Select(r => r.ErrorReason).ToArrayAsync());
        }
    }

    [Fact]
    public void QuarantinedPayloads_AreCapped()
    {
        Assert.Equal(MalformedTelemetryRecord.MaxStoredPayloadChars, MalformedTelemetryRecord.CapPayload(new byte[1_000_000]).Length);
        Assert.Equal(MalformedTelemetryRecord.MaxStoredPayloadChars, MalformedTelemetryRecord.CapPayload(new string('x', 1_000_000)).Length);
        Assert.Equal("abc", MalformedTelemetryRecord.CapPayload("abc"));
        Assert.Equal(string.Empty, MalformedTelemetryRecord.TruncationNote(10));
        // The cap never keeps half a surrogate pair (follow-up command-outcome-truncation): the row could not be saved.
        string straddling = new string('x', MalformedTelemetryRecord.MaxStoredPayloadChars - 1) + "\U0001F600";
        string capped = MalformedTelemetryRecord.CapPayload(straddling);
        Assert.Equal(MalformedTelemetryRecord.MaxStoredPayloadChars - 1, capped.Length);
        new System.Text.UTF8Encoding(false, throwOnInvalidBytes: true).GetBytes(capped);
    }
}
