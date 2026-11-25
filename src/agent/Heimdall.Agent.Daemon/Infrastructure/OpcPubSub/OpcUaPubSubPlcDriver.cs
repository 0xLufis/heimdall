namespace Heimdall.Agent.Daemon.Infrastructure.OpcPubSub;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using global::Opc.Ua;
using Microsoft.Extensions.Logging;

/// <summary>
/// OPC UA PubSub (Part 14) subscriber driver (<c>Kind: "OpcUaPubSub"</c>). It receives NetworkMessages
/// from an MQTT broker (JSON or UADP) or on a UDP address (UADP, multicast or unicast), decodes them with
/// the OPC Foundation PubSub stack (<see cref="OpcUaPubSubDecoder"/>) and stores the fields of the
/// selected DataSet in the points whose <see cref="PlcPointConfig.Address"/> is the field name; the
/// driver host publishes them like any other driver. "Connected" means the broker session (or the bound
/// socket) is up; when no DataSetMessage arrived for <c>MessageTimeoutMs</c> the values are marked bad.
/// When the publisher's DataSetMetaData (MetaDataSource Publisher) no longer has a point's field, that
/// point is marked bad and the error recorded, instead of keeping its last value as good.
/// Signed or encrypted UADP messages are refused and counted.
/// </summary>
public sealed class OpcUaPubSubPlcDriver : PlcDriverBase
{
    /// <summary>Largest NetworkMessage accepted (1 MiB); larger ones are decode errors.</summary>
    public const int MaxMessageBytes = 1 << 20;

    /// <summary>
    /// Most (PublisherId, DataSetWriterId) pairs whose sequence numbers are tracked. The ids come from
    /// unauthenticated messages, so a sender cycling PublisherIds must not grow the table without bound:
    /// a new pair beyond this starts the tracking over (only the gap counter is affected).
    /// </summary>
    public const int MaxTrackedWriters = 64;

    private readonly Func<IOpcUaPubSubTransport> _transportFactory;
    private readonly OpcUaPubSubDecoder _decoder;
    private readonly ILookup<string, PlcPointConfig> _pointsByField;
    private readonly Dictionary<(string? Publisher, ushort Writer), uint> _lastSequence = new();
    private readonly object _messageLock = new();
    private long _messages, _dataSets, _metaData, _filtered, _decodeErrors, _secured, _awaiting, _gaps;
    private DateTimeOffset? _lastMessageAt, _lastDataSetAt;
    private long _lastDataSetTimestamp; // monotonic, for the message timeout (wall-clock steps do not count)
    private bool _stale;
    private string? _metaDataFields; // the field names of the publisher metadata last checked against the points

    public OpcUaPubSubPlcDriver(PlcDriverConfig config, ITelemetryContext telemetry, string? agentTrustedCaPem, ILogger logger,
        Func<IOpcUaPubSubTransport>? transportFactory = null, TimeProvider? timeProvider = null, Func<int, TimeSpan>? backoff = null)
        : base(config, logger, timeProvider, backoff)
    {
        _decoder = new OpcUaPubSubDecoder(Options, config.Points, telemetry, logger);
        _pointsByField = config.Points.Where(p => p != null).ToLookup(p => p.Address.Trim(), StringComparer.Ordinal);
        _transportFactory = transportFactory ?? (() => CreateTransport(config, agentTrustedCaPem, logger));
    }

    private OpcUaPubSubDriverOptions Options => Config.OpcUaPubSub ?? new OpcUaPubSubDriverOptions();

    /// <summary>The (PublisherId, DataSetWriterId) pairs whose sequence numbers are tracked now.</summary>
    public int TrackedWriters
    {
        get { lock (_messageLock) return _lastSequence.Count; }
    }

    /// <summary>The MQTT or UDP transport for the configured endpoint.</summary>
    public static IOpcUaPubSubTransport CreateTransport(PlcDriverConfig config, string? agentTrustedCaPem, ILogger logger)
    {
        var endpoint = OpcUaPubSubEndpoint.Parse(config.Endpoint);
        return endpoint.Transport == PubSubTransportKind.Udp
            ? new UdpPubSubTransport(config, endpoint, logger)
            : new MqttPubSubTransport(config, endpoint, agentTrustedCaPem, logger);
    }

    protected override async Task RunSessionAsync(CancellationToken cancellationToken)
    {
        lock (_messageLock)
        {
            _lastSequence.Clear();
            _stale = false;
        }
        await using var transport = _transportFactory();
        using var session = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var watchdog = WatchMessageTimeoutAsync(session.Token);
        try
        {
            await transport.RunAsync(MarkConnected, HandleMessage, session.Token).ConfigureAwait(false);
        }
        finally
        {
            await session.CancelAsync().ConfigureAwait(false);
            try
            {
                await watchdog.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // The watchdog ends by cancellation of the session token cancelled just above.
            }
        }
    }

    /// <summary>Decodes one NetworkMessage and stores the values of the selected DataSet (called by the transport).</summary>
    public void HandleMessage(PubSubRawMessage message)
    {
        var now = Time.GetUtcNow();
        PubSubDecodeResult result;
        (List<PlcPointConfig> Points, string MetaData)? missing = null;
        lock (_messageLock)
        {
            _messages++;
            _lastMessageAt = now;
            long length = message.RefusedLength ?? message.Payload.Length;
            result = length > MaxMessageBytes
                ? PubSubDecodeResult.Of(PubSubMessageOutcome.DecodeError, $"message of {length} bytes exceeds {MaxMessageBytes}")
                : _decoder.Decode(message.Payload);

            switch (result.Outcome)
            {
                case PubSubMessageOutcome.Data:
                    _dataSets += result.DataSets.Count;
                    _lastDataSetAt = now;
                    _lastDataSetTimestamp = Time.GetTimestamp();
                    _stale = false;
                    foreach (var dataSet in result.DataSets) TrackSequence(dataSet);
                    break;
                case PubSubMessageOutcome.MetaData:
                    _metaData++;
                    missing = PointsMissingFromNewMetaData();
                    break;
                case PubSubMessageOutcome.Filtered: _filtered++; break;
                case PubSubMessageOutcome.AwaitingMetaData: _awaiting++; break;
                case PubSubMessageOutcome.SecuredRefused: _secured++; break;
                case PubSubMessageOutcome.DecodeError: _decodeErrors++; break;
            }
        }

        switch (result.Outcome)
        {
            case PubSubMessageOutcome.Data:
                foreach (var dataSet in result.DataSets) Apply(dataSet, now);
                break;
            case PubSubMessageOutcome.MetaData when missing is { Points.Count: > 0 } gone:
                // No DataSetMessage will carry these fields any more: their last values must not stay good.
                foreach (var point in gone.Points) StoreValue(point, null, false);
                string fields = string.Join(", ", gone.Points.Select(p => p.Address.Trim()).Distinct(StringComparer.Ordinal));
                RecordError($"the publisher's DataSetMetaData {gone.MetaData} has no field {fields}: no value for those points");
                Logger.LogWarning("OPC UA PubSub driver {Driver}: DataSetMetaData {MetaData} has no field {Fields}", Config.Name, gone.MetaData, fields);
                break;
            case PubSubMessageOutcome.SecuredRefused:
            case PubSubMessageOutcome.DecodeError:
                RecordError($"{message.Source}: {result.Detail}");
                Logger.LogDebug("OPC UA PubSub driver {Driver}: {Outcome} from {Source}: {Detail}", Config.Name, result.Outcome, message.Source, result.Detail);
                break;
        }
    }

    /// <summary>
    /// After an accepted DataSetMetaData (called under the message lock): the points whose field the new
    /// field list does not have, or null when the field list is the one checked before.
    /// </summary>
    private (List<PlcPointConfig> Points, string MetaData)? PointsMissingFromNewMetaData()
    {
        var metaData = _decoder.MetaData;
        if (metaData?.Fields == null) return null;
        var names = metaData.Fields.Where(f => f?.Name != null).Select(f => f.Name).ToHashSet(StringComparer.Ordinal);
        string key = string.Join('\n', names.Order(StringComparer.Ordinal));
        if (key == _metaDataFields) return null;
        _metaDataFields = key;
        var missing = Config.Points.Where(p => p != null && !names.Contains(p.Address.Trim())).ToList();
        string version = $"'{metaData.Name}' {metaData.ConfigurationVersion?.MajorVersion ?? 0}.{metaData.ConfigurationVersion?.MinorVersion ?? 0}";
        return (missing, version);
    }

    private void TrackSequence(PubSubDataSet dataSet)
    {
        var key = (dataSet.PublisherId, dataSet.DataSetWriterId);
        // 0 means "not sent" (or a restarted writer): start over.
        if (dataSet.SequenceNumber == 0)
        {
            _lastSequence.Remove(key);
            return;
        }
        if (_lastSequence.TryGetValue(key, out var last))
        {
            long expected = (last + 1L) % dataSet.SequenceModulus;
            // A writer may skip 0 when its counter wraps.
            if (dataSet.SequenceNumber != expected && !(expected == 0 && dataSet.SequenceNumber == 1)) _gaps++;
        }
        else if (_lastSequence.Count >= MaxTrackedWriters)
        {
            _lastSequence.Clear();
        }
        _lastSequence[key] = dataSet.SequenceNumber;
    }

    private void Apply(PubSubDataSet dataSet, DateTimeOffset received)
    {
        List<string>? unsupported = null;
        foreach (var field in dataSet.Fields)
        {
            foreach (var point in _pointsByField[field.Name])
            {
                StoreValue(point, field.Value, field.IsGood, field.SourceTimestamp ?? dataSet.Timestamp ?? received);
            }
            if (field.Unsupported && _pointsByField.Contains(field.Name)) (unsupported ??= new List<string>()).Add(field.Name);
        }
        if (unsupported != null) RecordError($"field {string.Join(", ", unsupported)}: structure not supported");
    }

    private async Task WatchMessageTimeoutAsync(CancellationToken cancellationToken)
    {
        var timeout = TimeSpan.FromMilliseconds(Math.Max(1_000, Options.MessageTimeoutMs));
        long started = Time.GetTimestamp();
        var period = TimeSpan.FromMilliseconds(Math.Clamp(timeout.TotalMilliseconds / 4, 250, 5_000));
        while (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(period, Time, cancellationToken).ConfigureAwait(false);
            CheckMessageTimeout(started, timeout);
        }
    }

    /// <summary>
    /// Marks the values bad once no DataSetMessage arrived for the message timeout, measured on the
    /// monotonic clock from the session start (<paramref name="sessionStarted"/>, a
    /// <see cref="TimeProvider.GetTimestamp"/>) or the last DataSetMessage.
    /// </summary>
    internal void CheckMessageTimeout(long sessionStarted, TimeSpan timeout)
    {
        bool markBad = false;
        lock (_messageLock)
        {
            long last = _lastDataSetTimestamp > sessionStarted ? _lastDataSetTimestamp : sessionStarted;
            if (!_stale && Time.GetElapsedTime(last) >= timeout)
            {
                _stale = true;
                markBad = true;
                _lastSequence.Clear(); // a publisher that comes back starts a new sequence
            }
        }
        if (markBad)
        {
            MarkAllBad();
            RecordError($"no DataSetMessage for {timeout.TotalSeconds.ToString("0.#", CultureInfo.InvariantCulture)} s");
        }
    }

    protected override PlcDriverHealth CompleteHealth(PlcDriverHealth health)
    {
        lock (_messageLock)
        {
            var metaData = _decoder.MetaData;
            var pubSub = new PlcPubSubHealth
            {
                MessagesReceived = _messages,
                DataSetMessages = _dataSets,
                MetaDataMessages = _metaData,
                Filtered = _filtered,
                DecodeErrors = _decodeErrors,
                SecuredRefused = _secured,
                AwaitingMetaData = _awaiting,
                SequenceGaps = _gaps,
                LastMessageAt = _lastMessageAt,
                LastDataSetAt = _lastDataSetAt,
                MetaDataSource = Options.MetaDataSource,
                MetaData = metaData == null
                    ? null
                    : $"{metaData.Name} {metaData.ConfigurationVersion?.MajorVersion ?? 0}.{metaData.ConfigurationVersion?.MinorVersion ?? 0} ({metaData.Fields?.Count ?? 0} fields)"
            };
            string detail = $"{_messages} messages, {_dataSets} DataSets, {_decodeErrors} decode errors, {_gaps} sequence gaps";
            if (_secured > 0) detail += $", {_secured} secured refused";
            if (metaData == null) detail += ", waiting for DataSetMetaData";
            else if (_stale) detail += ", no recent DataSetMessage";
            return health with { PubSub = pubSub, Detail = detail };
        }
    }
}
