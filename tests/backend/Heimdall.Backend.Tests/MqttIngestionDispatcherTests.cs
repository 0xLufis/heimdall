using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Services.Mqtt;
using Heimdall.Contracts.Mqtt;
using Heimdall.Shared.Protos;
using Heimdall.Shared.Protos.Telemetry;
using Google.Protobuf;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Heimdall.Backend.Tests;

public class MqttIngestionDispatcherTests
{
    private static MqttIngestionItem Item(string lane, int seq, string? key = null, string channel = MqttTopics.PlcMemoryChannel) =>
        new(lane, $"heimdall/devices/{lane}/{channel}", channel, BitConverter.GetBytes(seq), null, DateTimeOffset.UtcNow, key);

    private static int Seq(MqttIngestionItem item) => BitConverter.ToInt32(item.Payload);

    [Fact]
    public async Task MessagesOfOneDevice_StayInOrder_WhileDevicesRunInParallel()
    {
        var perLane = new ConcurrentDictionary<string, List<int>>();
        var active = 0;
        var maxActive = 0;
        await using var dispatcher = new MqttIngestionDispatcher(async (item, _) =>
        {
            var now = Interlocked.Increment(ref active);
            int seen;
            while (now > (seen = Volatile.Read(ref maxActive)) && Interlocked.CompareExchange(ref maxActive, now, seen) != seen) { }
            await Task.Delay(2, CancellationToken.None);
            var list = perLane.GetOrAdd(item.Lane, _ => new List<int>());
            lock (list) list.Add(Seq(item));
            Interlocked.Decrement(ref active);
        }, NullLogger.Instance, parallelism: 4, laneCapacity: 1000);

        for (var i = 0; i < 40; i++)
        {
            for (var lane = 0; lane < 6; lane++) dispatcher.Enqueue(Item($"ipc-{lane}", i));
        }

        Assert.True(await dispatcher.WaitForIdleAsync(TimeSpan.FromSeconds(20)));
        Assert.Equal(6, perLane.Count);
        foreach (var (_, seqs) in perLane) Assert.Equal(Enumerable.Range(0, 40), seqs);
        Assert.True(maxActive > 1, $"expected parallel processing, max concurrency was {maxActive}");
        Assert.True(maxActive <= 4, $"parallelism exceeded: {maxActive}");
        var stats = dispatcher.GetStats();
        Assert.Equal(240, stats.Processed);
        Assert.Equal(0, stats.Pending);
    }

    [Fact]
    public async Task PendingBlockOfSameSymbol_IsReplacedByNewerBlock()
    {
        var gate = new TaskCompletionSource();
        var processed = new ConcurrentQueue<int>();
        await using var dispatcher = new MqttIngestionDispatcher(async (item, _) =>
        {
            if (Seq(item) == 0) await gate.Task; // hold the lane so later blocks queue up
            processed.Enqueue(Seq(item));
        }, NullLogger.Instance, parallelism: 1, laneCapacity: 100);

        dispatcher.Enqueue(Item("ipc", 0, "first"));
        await Task.Delay(50);
        dispatcher.Enqueue(Item("ipc", 1, "sym-a"));
        dispatcher.Enqueue(Item("ipc", 2, "sym-b"));
        dispatcher.Enqueue(Item("ipc", 3, "sym-a"));      // replaces 1, keeps its position
        dispatcher.Enqueue(Item("ipc", 4, null, MqttTopics.SystemInfoChannel));
        dispatcher.Enqueue(Item("ipc", 5, "sym-a"));      // replaces 3
        gate.SetResult();

        Assert.True(await dispatcher.WaitForIdleAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { 0, 5, 2, 4 }, processed.ToArray());
        Assert.Equal(2, dispatcher.GetStats().Coalesced);
    }

    [Fact]
    public async Task FullLane_DropsOldestPlcBlock_NeverSystemInfo()
    {
        var gate = new TaskCompletionSource();
        var processed = new ConcurrentQueue<int>();
        await using var dispatcher = new MqttIngestionDispatcher(async (item, _) =>
        {
            if (Seq(item) == 0) await gate.Task;
            processed.Enqueue(Seq(item));
        }, NullLogger.Instance, parallelism: 1, laneCapacity: 3);

        dispatcher.Enqueue(Item("ipc", 0, "hold"));
        await Task.Delay(50); // 0 is in flight, the queue is empty
        dispatcher.Enqueue(Item("ipc", 1, null, MqttTopics.SystemInfoChannel));
        dispatcher.Enqueue(Item("ipc", 2, "a"));
        dispatcher.Enqueue(Item("ipc", 3, "b"));
        dispatcher.Enqueue(Item("ipc", 4, "c"));          // full: drops 2 (oldest PLC block), not 1
        dispatcher.Enqueue(Item("ipc", 5, null, MqttTopics.EventsChannel)); // full: drops 3
        gate.SetResult();

        Assert.True(await dispatcher.WaitForIdleAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { 0, 1, 4, 5 }, processed.ToArray());
        Assert.Equal(2, dispatcher.GetStats().Dropped);
    }

    [Fact]
    public async Task FailingMessage_DoesNotStopTheLane()
    {
        var processed = new ConcurrentQueue<int>();
        await using var dispatcher = new MqttIngestionDispatcher((item, _) =>
        {
            if (Seq(item) == 1) throw new InvalidOperationException("boom");
            processed.Enqueue(Seq(item));
            return Task.CompletedTask;
        }, NullLogger.Instance, parallelism: 2, laneCapacity: 10);

        for (var i = 0; i < 3; i++) dispatcher.Enqueue(Item("ipc", i));

        Assert.True(await dispatcher.WaitForIdleAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(new[] { 0, 2 }, processed.ToArray());
        Assert.Equal(1, dispatcher.GetStats().Failed);
    }

    [Fact]
    public async Task ChattyDevice_DoesNotStarveOthers()
    {
        var order = new ConcurrentQueue<string>();
        await using var dispatcher = new MqttIngestionDispatcher(async (item, _) =>
        {
            order.Enqueue(item.Lane);
            await Task.Delay(1, CancellationToken.None);
        }, NullLogger.Instance, parallelism: 1, laneCapacity: 10_000);

        for (var i = 0; i < 200; i++) dispatcher.Enqueue(Item("chatty", i));
        dispatcher.Enqueue(Item("quiet", 0));

        Assert.True(await dispatcher.WaitForIdleAsync(TimeSpan.FromSeconds(20)));
        var position = order.ToList().IndexOf("quiet");
        Assert.InRange(position, 0, MqttIngestionDispatcher.SliceSize * 2);
    }

    [Fact]
    public void CoalesceKey_IsPerSymbol_AndNullForBatches()
    {
        var a = new AdsPlcMemoryBlock { AmsNetId = "1.2.3.4.1.1", AmsPort = 851, SymbolName = "GVL.Station", IndexGroup = 0x4020 };
        var b = new AdsPlcMemoryBlock { AmsNetId = "1.2.3.4.1.1", AmsPort = 851, SymbolName = "GVL.Other", IndexGroup = 0x4020 };
        var keyA = MqttIngestionHostedService.PlcCoalesceKey("ipc-1", a.ToByteArray());
        Assert.NotNull(keyA);
        Assert.Equal(keyA, MqttIngestionHostedService.PlcCoalesceKey("ipc-1", a.ToByteArray()));
        Assert.NotEqual(keyA, MqttIngestionHostedService.PlcCoalesceKey("ipc-1", b.ToByteArray()));
        Assert.NotEqual(keyA, MqttIngestionHostedService.PlcCoalesceKey("ipc-2", a.ToByteArray()));
        Assert.Null(MqttIngestionHostedService.PlcCoalesceKey("ipc-1", new byte[] { 0xFF, 0xFF, 0xFF }));
    }
}
