namespace Heimdall.Agent.Daemon.Extensions;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Interfaces;
using Heimdall.Contracts.Mqtt;
using Heimdall.Shared.Protos;
using Heimdall.Shared.Protos.Telemetry;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Forwards what plugins and local integrations post to the extension API (review plugins-14: it was queued without
/// limit and never sent, while the API answered 202):
/// <list type="bullet">
/// <item>metric points as a <c>TelemetryBatchRequest</c> on the device's <c>telemetry</c> topic (a protobuf
/// <c>TelemetryDataBatch</c> of double points with <c>canonical_key</c> <c>Extension:&lt;source&gt;:&lt;key&gt;</c>), in
/// batches of at most <see cref="PointsPerBatch"/> points (what the backend routes per batch); the backend attributes
/// them to a station named in the key, or to the controller's only station, as metric <c>dp.&lt;key&gt;</c>;</item>
/// <item>events as an <c>AgentEventMessage</c> on the <c>events</c> topic with source <c>Extension.&lt;source&gt;</c>
/// (never one of the agent's own sources such as <c>AgentCommand</c>).</item>
/// </list>
/// While the broker is unreachable the data waits in the registry's bounded queues (the oldest is dropped first and
/// counted); a failed publish returns its batch to the front of the queue.
/// </summary>
public sealed class ExtensionForwarder : BackgroundService
{
    public const int PointsPerBatch = 200;
    public const int EventsPerRound = 100;
    public const string EventSourcePrefix = "Extension.";
    public const string CanonicalKeyPrefix = "Extension:";
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(5);

    private readonly IExtensionRegistry _registry;
    private readonly IMqttAgentClient _mqtt;
    private readonly Func<string> _machineIdentifier;
    private readonly ILogger<ExtensionForwarder> _logger;
    private long _reportedDrops;

    public ExtensionForwarder(IExtensionRegistry registry, IMqttAgentClient mqtt, Func<string> machineIdentifier, ILogger<ExtensionForwarder> logger)
    {
        _registry = registry;
        _mqtt = mqtt;
        _machineIdentifier = machineIdentifier;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ForwardAsync(stoppingToken).ConfigureAwait(false);
                await _registry.WaitForQueuedAsync(Interval, stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Forwarding extension telemetry and events failed; retrying.");
                try { await Task.Delay(Interval, stoppingToken).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
            }
        }
    }

    /// <summary>Sends what is queued while the broker takes it. Returns the points and events delivered.</summary>
    public async Task<(int Points, int Events)> ForwardAsync(CancellationToken cancellationToken)
    {
        ReportDrops();
        if (!_mqtt.IsConnected) return (0, 0);
        string machineIdentifier = _machineIdentifier();
        string hostname = Environment.MachineName;
        int points = 0, events = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            var batch = _registry.TakeTelemetry(PointsPerBatch);
            if (batch.Count == 0) break;
            if (!await _mqtt.PublishProtobufAsync(MqttTopics.Telemetry(machineIdentifier), ToBatch(batch, machineIdentifier, hostname), 1, cancellationToken).ConfigureAwait(false))
            {
                _registry.ReturnTelemetry(batch);
                return (points, events);
            }
            points += batch.Count;
        }

        var queued = _registry.TakeEvents(EventsPerRound);
        for (int i = 0; i < queued.Count; i++)
        {
            if (!await _mqtt.PublishProtobufAsync(MqttTopics.Events(machineIdentifier), ToEvent(queued[i], machineIdentifier, hostname), 1, cancellationToken).ConfigureAwait(false))
            {
                _registry.ReturnEvents(queued.Skip(i).ToList());
                break;
            }
            events++;
        }
        return (points, events);
    }

    private void ReportDrops()
    {
        var counters = _registry.Counters;
        long dropped = counters.DroppedPoints + counters.DroppedEvents;
        if (dropped > Interlocked.Read(ref _reportedDrops))
        {
            _logger.LogWarning("Extension API queues were full: {Points} metric points and {Events} events dropped so far (oldest first); the broker has not taken them fast enough.",
                counters.DroppedPoints, counters.DroppedEvents);
            Interlocked.Exchange(ref _reportedDrops, dropped);
        }
    }

    /// <summary>The telemetry message of a batch of points (protobuf <c>TelemetryDataBatch</c> in <c>payload_bytes</c>).</summary>
    public static TelemetryBatchRequest ToBatch(IReadOnlyList<ExtensionMetricPoint> points, string machineIdentifier, string hostname)
    {
        var now = Timestamp.FromDateTimeOffset(DateTimeOffset.UtcNow);
        var batch = new TelemetryDataBatch { MachineIdentifier = machineIdentifier, Hostname = hostname, BatchTimestamp = now };
        foreach (var point in points)
        {
            batch.Points.Add(new TelemetryDataPoint
            {
                PointId = $"{point.Source}:{point.Key}",
                CanonicalKey = CanonicalKeyPrefix + point.Source + ":" + point.Key,
                Timestamp = Timestamp.FromDateTimeOffset(point.Timestamp),
                Quality = QualityCode.QualityGood,
                Value = new TelemetryValue { DoubleValue = point.Value },
                TypeDescriptor = new TypeDescriptor { Classifier = DataTypeClassifier.TypeFloat64, Unit = point.Unit ?? string.Empty }
            });
        }
        return new TelemetryBatchRequest
        {
            MachineIdentifier = machineIdentifier,
            Hostname = hostname,
            BatchTimestamp = now,
            IsCompressed = false,
            CompressionAlgorithm = "none",
            PayloadBytes = batch.ToByteString()
        };
    }

    /// <summary>The event message of an extension event.</summary>
    public static AgentEventMessage ToEvent(ExtensionEvent queued, string machineIdentifier, string hostname) => new()
    {
        MachineIdentifier = machineIdentifier,
        Hostname = hostname,
        EventId = "extension:" + Guid.NewGuid().ToString("N"),
        Source = EventSourcePrefix + queued.Source,
        Level = queued.Level,
        Message = queued.Message,
        Timestamp = Timestamp.FromDateTimeOffset(queued.Timestamp),
        PayloadJson = queued.PayloadJson ?? string.Empty
    };
}
