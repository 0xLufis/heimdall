namespace Heimdall.Backend.Api.Services.Mqtt;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

/// <summary>One received MQTT message, copied out of the client's buffers.</summary>
/// <param name="Lane">Ordering key: messages of one lane run one after another, lanes run in parallel (the device's machine identifier).</param>
/// <param name="Topic">Full MQTT topic.</param>
/// <param name="Channel">Sub-channel (<c>plc_memory</c>, <c>system_info</c>, ...).</param>
/// <param name="Payload">Raw payload.</param>
/// <param name="CallerAuthKey">MQTT 5 <c>x-agent-key</c> user property, if any.</param>
/// <param name="ReceivedAt">When the backend received the message (used for station freshness, not the processing time).</param>
/// <param name="CoalesceKey">Non-null: a newer pending item with the same key replaces this one (only the latest PLC block of a symbol matters).</param>
public sealed record MqttIngestionItem(
    string Lane,
    string Topic,
    string Channel,
    byte[] Payload,
    string? CallerAuthKey,
    DateTimeOffset ReceivedAt,
    string? CoalesceKey = null);

/// <summary>Counters of the dispatcher since start.</summary>
public readonly record struct MqttIngestionStats(
    long Received,
    long Processed,
    long Coalesced,
    long Dropped,
    long Failed,
    int Pending,
    int Lanes,
    int Parallelism,
    TimeSpan LastQueueDelay,
    TimeSpan MaxQueueDelay,
    long Overflowed = 0,
    long PendingBytes = 0);

/// <summary>
/// Decouples MQTT receive from processing. Every device (lane) has its own FIFO, so messages of one
/// controller keep their order (heartbeat before PLC block, change gate per symbol), while up to
/// <c>parallelism</c> devices are processed at the same time. Pending PLC blocks are coalesced: a newer
/// block of the same symbol replaces the queued one, so a slow backend skips intermediate samples
/// instead of falling further behind. Each lane holds at most <c>laneCapacity</c> items; on overflow the
/// oldest coalescable item is dropped. System info and events may overrun the capacity, but only up to
/// twice the capacity per lane and while all lanes together hold less than <c>maxPendingBytes</c>
/// payload bytes; beyond either bound the incoming message is dropped and counted (<c>Overflowed</c>), so a
/// flood of non-coalescable messages cannot exhaust memory.
/// <para>
/// Fairness: a worker processes at most <see cref="SliceSize"/> items of a lane before putting the lane
/// back at the end of the ready queue, so one chatty controller cannot starve the others.
/// </para>
/// </summary>
public sealed class MqttIngestionDispatcher : IAsyncDisposable
{
    public const int SliceSize = 16;

    private sealed class Lane
    {
        public readonly string Name;
        public readonly LinkedList<MqttIngestionItem> Items = new();
        public readonly Dictionary<string, LinkedListNode<MqttIngestionItem>> ByKey = new(StringComparer.Ordinal);
        public bool Scheduled; // in the ready queue or being processed
        public bool Retired;   // pruned from the lane map; enqueuers must look the lane up again
        public DateTimeOffset LastActivity;

        public Lane(string name) => Name = name;
    }

    private readonly Func<MqttIngestionItem, CancellationToken, Task> _process;
    private readonly ILogger _logger;
    private readonly int _laneCapacity;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ConcurrentDictionary<string, Lane> _lanes = new(StringComparer.Ordinal);
    private readonly Channel<Lane> _ready = Channel.CreateUnbounded<Lane>(new UnboundedChannelOptions { SingleWriter = false, SingleReader = false });
    private readonly CancellationTokenSource _cts = new();
    private readonly Task[] _workers;

    private readonly long _maxPendingBytes;
    private long _received, _processed, _coalesced, _dropped, _failed, _pending, _overflowed, _pendingBytes;
    private long _lastDelayTicks, _maxDelayTicks;
    private long _enqueues;

    public int Parallelism { get; }

    public MqttIngestionDispatcher(
        Func<MqttIngestionItem, CancellationToken, Task> process,
        ILogger logger,
        int parallelism,
        int laneCapacity,
        Func<DateTimeOffset>? clock = null,
        long maxPendingBytes = DefaultMaxPendingBytes)
    {
        _process = process ?? throw new ArgumentNullException(nameof(process));
        _logger = logger;
        Parallelism = Math.Max(1, parallelism);
        _laneCapacity = Math.Max(1, laneCapacity);
        _maxPendingBytes = maxPendingBytes > 0 ? maxPendingBytes : DefaultMaxPendingBytes;
        _clock = clock ?? (() => DateTimeOffset.UtcNow);
        _workers = new Task[Parallelism];
        for (var i = 0; i < Parallelism; i++)
        {
            _workers[i] = Task.Run(() => WorkerAsync(_cts.Token));
        }
    }

    /// <summary>Default bound of the payload bytes waiting in all lanes together: 256 MiB.</summary>
    public const long DefaultMaxPendingBytes = 256L * 1024 * 1024;

    /// <summary>Default parallelism for <c>Mqtt:IngestionParallelism = 0</c>: the core count, between 2 and 8.</summary>
    public static int DefaultParallelism => Math.Clamp(Environment.ProcessorCount, 2, 8);

    /// <summary>Queues an item. Never blocks and never runs processing on the caller's thread.</summary>
    public void Enqueue(MqttIngestionItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        Interlocked.Increment(ref _received);
        var schedule = false;
        Lane lane;
        while (true)
        {
            lane = _lanes.GetOrAdd(item.Lane, static name => new Lane(name));
            Monitor.Enter(lane);
            if (!lane.Retired) break;
            Monitor.Exit(lane); // pruned between lookup and lock: use the replacement lane
        }

        try
        {
            lane.LastActivity = item.ReceivedAt;
            if (item.CoalesceKey is { } key && lane.ByKey.TryGetValue(key, out var existing))
            {
                // Keep the queue position of the superseded block (it was due first) but carry the newest data.
                Interlocked.Add(ref _pendingBytes, item.Payload.Length - existing.Value.Payload.Length);
                existing.Value = item;
                Interlocked.Increment(ref _coalesced);
            }
            else
            {
                var full = lane.Items.Count >= _laneCapacity && !DropOldestCoalescable(lane);
                // Nothing droppable: the lane is full of system info / events. Accept a bounded overrun
                // rather than lose a heartbeat or a lifecycle report, but never beyond twice the capacity
                // or the global byte bound: then the incoming message is the one dropped.
                if ((full && lane.Items.Count >= 2 * _laneCapacity) ||
                    Interlocked.Read(ref _pendingBytes) + item.Payload.Length > _maxPendingBytes)
                {
                    var overflowed = Interlocked.Increment(ref _overflowed);
                    if (overflowed == 1 || overflowed % 1000 == 0)
                    {
                        _logger.LogWarning(
                            "MQTT ingestion lane {Lane} or the ingestion queue is full ({Pending} pending, {Bytes} bytes); dropped a {Channel} message ({Overflowed} dropped so far)",
                            lane.Name, lane.Items.Count, Interlocked.Read(ref _pendingBytes), item.Channel, overflowed);
                    }
                }
                else
                {
                    var node = lane.Items.AddLast(item);
                    if (item.CoalesceKey is { } k) lane.ByKey[k] = node;
                    Interlocked.Increment(ref _pending);
                    Interlocked.Add(ref _pendingBytes, item.Payload.Length);
                }
            }

            if (!lane.Scheduled)
            {
                lane.Scheduled = true;
                schedule = true;
            }
        }
        finally
        {
            Monitor.Exit(lane);
        }

        if (schedule) _ready.Writer.TryWrite(lane);
        if ((Interlocked.Increment(ref _enqueues) & 0xFFF) == 0) PruneIdleLanes();
    }

    private bool DropOldestCoalescable(Lane lane)
    {
        for (var node = lane.Items.First; node != null; node = node.Next)
        {
            if (node.Value.CoalesceKey is not { } key) continue;
            lane.Items.Remove(node);
            lane.ByKey.Remove(key);
            Interlocked.Decrement(ref _pending);
            Interlocked.Add(ref _pendingBytes, -node.Value.Payload.Length);
            var dropped = Interlocked.Increment(ref _dropped);
            if (dropped == 1 || dropped % 1000 == 0)
            {
                _logger.LogWarning(
                    "MQTT ingestion lane {Lane} is full ({Capacity} pending); dropped the oldest PLC block ({Dropped} dropped so far)",
                    lane.Name, _laneCapacity, dropped);
            }
            return true;
        }
        return false;
    }

    private async Task WorkerAsync(CancellationToken ct)
    {
        try
        {
            while (await _ready.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                while (_ready.Reader.TryRead(out var lane))
                {
                    await DrainSliceAsync(lane, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // shutdown
        }
    }

    private async Task DrainSliceAsync(Lane lane, CancellationToken ct)
    {
        for (var i = 0; i < SliceSize; i++)
        {
            MqttIngestionItem item;
            lock (lane)
            {
                var first = lane.Items.First;
                if (first == null)
                {
                    lane.Scheduled = false;
                    return;
                }
                lane.Items.RemoveFirst();
                if (first.Value.CoalesceKey is { } key) lane.ByKey.Remove(key);
                item = first.Value;
            }
            Interlocked.Decrement(ref _pending);
            Interlocked.Add(ref _pendingBytes, -item.Payload.Length);

            var delay = _clock() - item.ReceivedAt;
            if (delay < TimeSpan.Zero) delay = TimeSpan.Zero;
            Interlocked.Exchange(ref _lastDelayTicks, delay.Ticks);
            InterlockedMax(ref _maxDelayTicks, delay.Ticks);

            try
            {
                await _process(item, ct).ConfigureAwait(false);
                Interlocked.Increment(ref _processed);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // The processor quarantines bad payloads itself; anything escaping it must not kill the worker.
                Interlocked.Increment(ref _failed);
                _logger.LogError(ex, "MQTT ingestion failed for {Topic}", item.Topic);
            }
        }

        // Slice used up: give other lanes a turn.
        lock (lane)
        {
            if (lane.Items.Count == 0)
            {
                lane.Scheduled = false;
                return;
            }
        }
        _ready.Writer.TryWrite(lane);
    }

    private void PruneIdleLanes()
    {
        var cutoff = _clock() - TimeSpan.FromMinutes(10);
        foreach (var (name, lane) in _lanes)
        {
            lock (lane)
            {
                if (lane.Scheduled || lane.Items.Count > 0 || lane.LastActivity > cutoff) continue;
                // Retired under the lane lock, so an Enqueue holding this instance retries with a new
                // lane and two lanes of one device never run at the same time.
                if (_lanes.TryRemove(new KeyValuePair<string, Lane>(name, lane))) lane.Retired = true;
            }
        }
    }

    private static void InterlockedMax(ref long target, long value)
    {
        long current;
        while (value > (current = Interlocked.Read(ref target)))
        {
            if (Interlocked.CompareExchange(ref target, value, current) == current) return;
        }
    }

    public MqttIngestionStats GetStats() => new(
        Interlocked.Read(ref _received),
        Interlocked.Read(ref _processed),
        Interlocked.Read(ref _coalesced),
        Interlocked.Read(ref _dropped),
        Interlocked.Read(ref _failed),
        (int)Math.Max(0, Interlocked.Read(ref _pending)),
        _lanes.Count,
        Parallelism,
        TimeSpan.FromTicks(Interlocked.Read(ref _lastDelayTicks)),
        TimeSpan.FromTicks(Interlocked.Read(ref _maxDelayTicks)),
        Interlocked.Read(ref _overflowed),
        Math.Max(0, Interlocked.Read(ref _pendingBytes)));

    /// <summary>Waits until nothing is pending or <paramref name="timeout"/> passes. Returns true when drained.</summary>
    public async Task<bool> WaitForIdleAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            if (Interlocked.Read(ref _pending) <= 0 && AllLanesIdle()) return true;
            await Task.Delay(10, cancellationToken).ConfigureAwait(false);
        }
        return Interlocked.Read(ref _pending) <= 0 && AllLanesIdle();
    }

    private bool AllLanesIdle()
    {
        foreach (var lane in _lanes.Values)
        {
            lock (lane)
            {
                if (lane.Scheduled) return false;
            }
        }
        return true;
    }

    /// <summary>Stops accepting work, lets in-flight items finish (bounded by <paramref name="drainTimeout"/>) and stops the workers.</summary>
    public async Task StopAsync(TimeSpan drainTimeout)
    {
        // No token: the drain is bounded by its timeout and cannot be cancelled.
        await WaitForIdleAsync(drainTimeout).ConfigureAwait(false);
        _ready.Writer.TryComplete();
        await _cts.CancelAsync().ConfigureAwait(false);
        try
        {
            await Task.WhenAll(_workers).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Workers end through the cancellation just requested.
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (!_cts.IsCancellationRequested) await StopAsync(TimeSpan.Zero).ConfigureAwait(false);
        _cts.Dispose();
    }
}
