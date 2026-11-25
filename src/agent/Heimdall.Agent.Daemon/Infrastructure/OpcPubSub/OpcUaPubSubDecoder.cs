namespace Heimdall.Agent.Daemon.Infrastructure.OpcPubSub;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Heimdall.Agent.Daemon.Configuration;
using global::Opc.Ua;
using global::Opc.Ua.PubSub;
using global::Opc.Ua.PubSub.Encoding;
using JsonNetworkMessage = global::Opc.Ua.PubSub.Encoding.JsonNetworkMessage;
using Microsoft.Extensions.Logging;

/// <summary>What became of one received NetworkMessage.</summary>
public enum PubSubMessageOutcome
{
    /// <summary>One or more DataSetMessages of the selected writer were decoded.</summary>
    Data,
    /// <summary>A DataSetMetaData message of the selected writer was accepted.</summary>
    MetaData,
    /// <summary>Another publisher, writer group or writer, a discovery message, or metadata that is not used.</summary>
    Filtered,
    /// <summary>A DataSetMessage arrived before the publisher's DataSetMetaData (MetaDataSource Publisher).</summary>
    AwaitingMetaData,
    /// <summary>A signed or encrypted UADP message: refused, not decoded.</summary>
    SecuredRefused,
    /// <summary>The message could not be decoded.</summary>
    DecodeError
}

/// <summary>One decoded field of a DataSetMessage.</summary>
/// <param name="Unsupported">The field had a good status but a value without a plain form (a structure): it is bad.</param>
public sealed record PubSubFieldValue(string Name, object? Value, bool IsGood, DateTimeOffset? SourceTimestamp, bool Unsupported = false);

/// <summary>One decoded DataSetMessage.</summary>
/// <param name="SequenceModulus">2^16 for UADP, 2^32 for JSON (the width of the sequence number).</param>
public sealed record PubSubDataSet(string? PublisherId, ushort DataSetWriterId, uint SequenceNumber, long SequenceModulus,
    DateTimeOffset? Timestamp, IReadOnlyList<PubSubFieldValue> Fields);

/// <summary>Result of <see cref="OpcUaPubSubDecoder.Decode"/>.</summary>
public sealed record PubSubDecodeResult(PubSubMessageOutcome Outcome, IReadOnlyList<PubSubDataSet> DataSets, string? Detail = null)
{
    public static PubSubDecodeResult Of(PubSubMessageOutcome outcome, string? detail = null) => new(outcome, Array.Empty<PubSubDataSet>(), detail);
}

/// <summary>
/// Decodes OPC UA PubSub NetworkMessages (UADP binary or JSON) with the OPC Foundation PubSub stack
/// (<see cref="UadpNetworkMessage"/>, <see cref="JsonNetworkMessage"/>) against one DataSetReader built
/// from the driver configuration: PublisherId (compared as text), WriterGroupId (UADP) and
/// DataSetWriterId filters and the DataSet's metadata, either configured or taken from the publisher's
/// DataSetMetaData messages. A UADP NetworkMessage whose header announces message security is refused
/// before its payload is decoded, because the stack does not verify signatures or decrypt.
/// Not thread-safe: one transport delivers its messages one at a time.
/// </summary>
public sealed class OpcUaPubSubDecoder
{
    private const ushort AnyWriterGroup = 0;

    private readonly OpcUaPubSubDriverOptions _options;
    private readonly IServiceMessageContext _context;
    private readonly ILogger _logger;
    private readonly bool _uadp;
    private readonly bool _publisherMetaData;
    private readonly string? _publisherId;
    private DataSetMetaDataType? _metaData;

    public OpcUaPubSubDecoder(OpcUaPubSubDriverOptions options, IReadOnlyList<PlcPointConfig> points, ITelemetryContext telemetry, ILogger logger)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _context = new ServiceMessageContext(telemetry);
        _uadp = string.Equals(options.Encoding, "Uadp", StringComparison.OrdinalIgnoreCase);
        _publisherMetaData = string.Equals(options.MetaDataSource, "Publisher", StringComparison.OrdinalIgnoreCase);
        _publisherId = string.IsNullOrWhiteSpace(options.PublisherId) ? null : options.PublisherId.Trim();
        _metaData = _publisherMetaData ? null : BuildConfiguredMetaData(options, points);
    }

    /// <summary>The metadata DataSetMessages are decoded with; null while the publisher's has not arrived.</summary>
    public DataSetMetaDataType? MetaData => _metaData;

    /// <summary>
    /// The DataSet's field list from <see cref="OpcUaPubSubDriverOptions.DataSetFields"/>, or from the
    /// points' addresses in configuration order when none are configured.
    /// </summary>
    public static DataSetMetaDataType BuildConfiguredMetaData(OpcUaPubSubDriverOptions options, IReadOnlyList<PlcPointConfig> points)
    {
        IEnumerable<(string Name, string? Type)> fields = options.DataSetFields is { Count: > 0 }
            ? options.DataSetFields.Where(f => f != null).Select(f => (f.Name, f.DataType))
            : points.Where(p => p != null).Select(p => (p.Address.Trim(), p.DataType));

        var metaData = new DataSetMetaDataType
        {
            Name = "Heimdall",
            Fields = new FieldMetaDataCollection(),
            ConfigurationVersion = new ConfigurationVersionDataType { MajorVersion = options.ConfigurationMajorVersion, MinorVersion = 0 }
        };
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (name, type) in fields)
        {
            if (!seen.Add(name)) continue;
            var builtIn = OpcUaPubSubEndpoint.ParseFieldType(type) ?? BuiltInType.Variant;
            metaData.Fields.Add(new FieldMetaData
            {
                Name = name,
                BuiltInType = (byte)builtIn,
                DataType = builtIn == BuiltInType.Variant ? DataTypeIds.BaseDataType : new NodeId((uint)builtIn),
                ValueRank = builtIn == BuiltInType.Variant ? ValueRanks.Any : ValueRanks.Scalar
            });
        }
        return metaData;
    }

    /// <summary>Decodes one NetworkMessage (an MQTT payload or a UDP datagram).</summary>
    public PubSubDecodeResult Decode(byte[] payload)
    {
        if (payload == null || payload.Length == 0) return PubSubDecodeResult.Of(PubSubMessageOutcome.DecodeError, "empty message");
        var capture = new DecodeErrorLogger(_logger);
        try
        {
            return _uadp ? DecodeUadp(payload, capture) : DecodeJson(payload, capture);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Untrusted input: whatever the stack throws for a malformed message is a decode error.
            return PubSubDecodeResult.Of(PubSubMessageOutcome.DecodeError, ex.Message);
        }
    }

    private PubSubDecodeResult DecodeUadp(byte[] payload, DecodeErrorLogger capture)
    {
        // Pass 1: the NetworkMessage header only (no readers): message type, security, PublisherId.
        // DataSetMetaData discovery responses are decoded completely in this pass.
        var header = new UadpNetworkMessage(new WriterGroupDataType(), new List<UadpDataSetMessage>(), capture);
        header.Decode(_context, payload, Array.Empty<DataSetReaderDataType>());
        if (capture.Error != null) return PubSubDecodeResult.Of(PubSubMessageOutcome.DecodeError, capture.Error);

        if (header.UADPNetworkMessageType == UADPNetworkMessageType.DataSetMessage &&
            (header.ExtendedFlags1 & ExtendedFlags1EncodingMask.Security) != 0)
        {
            return PubSubDecodeResult.Of(PubSubMessageOutcome.SecuredRefused, "UADP message security (signed / encrypted) is not supported");
        }

        string? publisherId = PublisherIdText(header.PublisherId);
        if (!PublisherMatches(publisherId)) return PubSubDecodeResult.Of(PubSubMessageOutcome.Filtered);

        if (header.UADPNetworkMessageType == UADPNetworkMessageType.DiscoveryResponse)
        {
            return header.IsMetaDataMessage ? AcceptMetaData(header.DataSetWriterId, header.DataSetMetaData) : PubSubDecodeResult.Of(PubSubMessageOutcome.Filtered);
        }
        if (header.UADPNetworkMessageType != UADPNetworkMessageType.DataSetMessage) return PubSubDecodeResult.Of(PubSubMessageOutcome.Filtered);
        if (_metaData == null) return PubSubDecodeResult.Of(PubSubMessageOutcome.AwaitingMetaData);

        // Pass 2: the DataSetMessages, with the reader (WriterGroupId and DataSetWriterId filters, metadata).
        var reader = CreateReader(new UadpDataSetReaderMessageDataType());
        var message = new UadpNetworkMessage(new WriterGroupDataType(), new List<UadpDataSetMessage>(), capture);
        string? versionError = null;
        message.DataSetDecodeErrorOccurred += (_, e) => versionError ??= DescribeDecodeError(e.DecodeErrorReason);
        message.Decode(_context, payload, new[] { reader });

        var dataSets = Collect(message, publisherId, 1L << 16);
        if (dataSets.Count > 0) return new PubSubDecodeResult(PubSubMessageOutcome.Data, dataSets);
        if (versionError != null) return PubSubDecodeResult.Of(PubSubMessageOutcome.DecodeError, versionError);
        if (capture.Error != null) return PubSubDecodeResult.Of(PubSubMessageOutcome.DecodeError, capture.Error);
        if (_options.WriterGroupId != AnyWriterGroup && message.WriterGroupId != _options.WriterGroupId) return PubSubDecodeResult.Of(PubSubMessageOutcome.Filtered);
        if (_options.DataSetWriterId != 0)
        {
            // With a payload header the stack keeps the writer ids it saw; none of them is ours.
            return PubSubDecodeResult.Of(PubSubMessageOutcome.Filtered);
        }
        return PubSubDecodeResult.Of(PubSubMessageOutcome.DecodeError, "no DataSetMessage could be decoded with the DataSet's metadata");
    }

    private PubSubDecodeResult DecodeJson(byte[] payload, DecodeErrorLogger capture)
    {
        var header = new JsonNetworkMessage(capture);
        header.Decode(_context, payload, Array.Empty<DataSetReaderDataType>());
        if (capture.Error != null) return PubSubDecodeResult.Of(PubSubMessageOutcome.DecodeError, capture.Error);

        string? publisherId = string.IsNullOrEmpty(header.PublisherId) ? null : header.PublisherId;
        if (header.IsMetaDataMessage)
        {
            return PublisherMatches(publisherId) ? AcceptMetaData(header.DataSetWriterId, header.DataSetMetaData) : PubSubDecodeResult.Of(PubSubMessageOutcome.Filtered);
        }
        if (header.MessageType == "ua-metadata") return PubSubDecodeResult.Of(PubSubMessageOutcome.DecodeError, "DataSetMetaData message without a decodable MetaData");
        if (header.MessageType != null && header.MessageType != "ua-data") return PubSubDecodeResult.Of(PubSubMessageOutcome.Filtered);
        if (_publisherId != null && publisherId == null) return PubSubDecodeResult.Of(PubSubMessageOutcome.Filtered);
        if (!PublisherMatches(publisherId)) return PubSubDecodeResult.Of(PubSubMessageOutcome.Filtered);
        if (_metaData == null) return PubSubDecodeResult.Of(PubSubMessageOutcome.AwaitingMetaData);

        // The reader accepts every NetworkMessage layout (header, single / array messages); whether the
        // DataSetMessages have a header is not announced in JSON, so both forms are tried.
        string? versionError = null;
        foreach (bool dataSetHeader in new[] { true, false })
        {
            var networkMask = JsonNetworkMessageContentMask.NetworkMessageHeader | JsonNetworkMessageContentMask.SingleDataSetMessage |
                JsonNetworkMessageContentMask.PublisherId | JsonNetworkMessageContentMask.DataSetClassId | JsonNetworkMessageContentMask.ReplyTo;
            if (dataSetHeader) networkMask |= JsonNetworkMessageContentMask.DataSetMessageHeader;
            var reader = CreateReader(new JsonDataSetReaderMessageDataType
            {
                NetworkMessageContentMask = (uint)networkMask,
                DataSetMessageContentMask = (uint)(JsonDataSetMessageContentMask.DataSetWriterId | JsonDataSetMessageContentMask.MetaDataVersion |
                    JsonDataSetMessageContentMask.SequenceNumber | JsonDataSetMessageContentMask.Timestamp | JsonDataSetMessageContentMask.Status)
            });
            var message = new JsonNetworkMessage(capture);
            message.DataSetDecodeErrorOccurred += (_, e) => versionError ??= DescribeDecodeError(e.DecodeErrorReason);
            message.Decode(_context, payload, new[] { reader });
            var dataSets = Collect(message, publisherId, 1L << 32);
            if (dataSets.Count > 0) return new PubSubDecodeResult(PubSubMessageOutcome.Data, dataSets);
        }
        if (versionError != null) return PubSubDecodeResult.Of(PubSubMessageOutcome.DecodeError, versionError);
        if (capture.Error != null) return PubSubDecodeResult.Of(PubSubMessageOutcome.DecodeError, capture.Error);
        if (_options.DataSetWriterId != 0)
        {
            // Most likely DataSetMessages of other writers (JSON does not tell them apart from a mismatch).
            return PubSubDecodeResult.Of(PubSubMessageOutcome.Filtered);
        }
        return PubSubDecodeResult.Of(PubSubMessageOutcome.DecodeError, "no DataSetMessage matched the DataSet's metadata (field names or FieldEncoding)");
    }

    private PubSubDecodeResult AcceptMetaData(ushort? dataSetWriterId, DataSetMetaDataType? metaData)
    {
        if (!_publisherMetaData || metaData == null || dataSetWriterId != _options.DataSetWriterId) return PubSubDecodeResult.Of(PubSubMessageOutcome.Filtered);
        if (metaData.Fields == null || metaData.Fields.Count == 0) return PubSubDecodeResult.Of(PubSubMessageOutcome.DecodeError, "DataSetMetaData without fields");
        bool changed = _metaData == null || !Utils.IsEqual(_metaData.ConfigurationVersion, metaData.ConfigurationVersion);
        _metaData = metaData;
        if (changed)
        {
            _logger.LogInformation("OPC UA PubSub: DataSetMetaData '{Name}' version {Major}.{Minor} with {Count} field(s) for DataSetWriterId {WriterId}",
                metaData.Name, metaData.ConfigurationVersion?.MajorVersion, metaData.ConfigurationVersion?.MinorVersion, metaData.Fields.Count, dataSetWriterId);
        }
        return PubSubDecodeResult.Of(PubSubMessageOutcome.MetaData);
    }

    private DataSetReaderDataType CreateReader(DataSetReaderMessageDataType messageSettings)
    {
        var fieldMask = _options.FieldEncoding?.Trim().ToLowerInvariant() switch
        {
            "rawdata" => DataSetFieldContentMask.RawData,
            "datavalue" => DataSetFieldContentMask.StatusCode | DataSetFieldContentMask.SourceTimestamp | DataSetFieldContentMask.ServerTimestamp |
                DataSetFieldContentMask.SourcePicoSeconds | DataSetFieldContentMask.ServerPicoSeconds,
            _ => DataSetFieldContentMask.None
        };
        return new DataSetReaderDataType
        {
            Name = "Heimdall",
            Enabled = true,
            // The PublisherId is filtered by its text form above, whatever its encoded type.
            PublisherId = Variant.Null,
            WriterGroupId = (ushort)Math.Clamp(_options.WriterGroupId, 0, ushort.MaxValue),
            DataSetWriterId = (ushort)Math.Clamp(_options.DataSetWriterId, 0, ushort.MaxValue),
            DataSetMetaData = _metaData,
            DataSetFieldContentMask = (uint)fieldMask,
            MessageSettings = new ExtensionObject(messageSettings),
            TransportSettings = new ExtensionObject(new BrokerDataSetReaderTransportDataType())
        };
    }

    private List<PubSubDataSet> Collect(UaNetworkMessage message, string? publisherId, long modulus)
    {
        var result = new List<PubSubDataSet>();
        if (message.DataSetMessages == null) return result;
        foreach (var dataSetMessage in message.DataSetMessages)
        {
            var dataSet = dataSetMessage?.DataSet;
            if (dataSet?.Fields == null) continue;
            bool variantFields = dataSetMessage!.FieldContentMask == DataSetFieldContentMask.None;
            var fields = new List<PubSubFieldValue>(dataSet.Fields.Length);
            for (int i = 0; i < dataSet.Fields.Length; i++)
            {
                var field = dataSet.Fields[i];
                if (field == null) continue; // not in this delta frame
                string? name = field.FieldMetaData?.Name ?? (_metaData?.Fields != null && i < _metaData.Fields.Count ? _metaData.Fields[i].Name : null);
                if (name == null) continue;
                var value = field.Value ?? new DataValue(StatusCodes.BadNoData);
                if (variantFields) value = UnwrapVariantField(value, field.FieldMetaData?.BuiltInType);
                bool good = StatusCode.IsGood(value.StatusCode) && value.Value != null;
                DateTimeOffset? sourceTimestamp = value.SourceTimestamp > DateTime.MinValue
                    ? new DateTimeOffset(DateTime.SpecifyKind(value.SourceTimestamp, DateTimeKind.Utc))
                    : null;
                object? plain = null;
                bool unsupported = good && !Opc.OpcUaValueConverter.TryToPlain(value.Value, out plain);
                fields.Add(new PubSubFieldValue(name, good && !unsupported ? plain : null, good && !unsupported && plain != null, sourceTimestamp, unsupported));
            }
            DateTimeOffset? timestamp = dataSetMessage!.Timestamp > DateTime.MinValue
                ? new DateTimeOffset(DateTime.SpecifyKind(dataSetMessage.Timestamp, DateTimeKind.Utc))
                : null;
            result.Add(new PubSubDataSet(publisherId, dataSetMessage.DataSetWriterId, dataSetMessage.SequenceNumber, modulus, timestamp, fields));
        }
        return result;
    }

    /// <summary>
    /// Variant field encoding (OPC UA Part 14) carries a Bad field as a Variant holding its StatusCode and
    /// an Uncertain one as a Variant holding a DataValue (value, status, timestamps). Both are unwrapped so
    /// neither is taken for a good value. A StatusCode is the value itself only in a field whose declared
    /// built-in type is StatusCode.
    /// </summary>
    public static DataValue UnwrapVariantField(DataValue value, byte? builtInType)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value.Value switch
        {
            DataValue inner => inner,
            StatusCode status when builtInType != (byte)BuiltInType.StatusCode => new DataValue(status) { SourceTimestamp = value.SourceTimestamp },
            _ => value
        };
    }

    private bool PublisherMatches(string? publisherId) =>
        _publisherId == null || string.Equals(_publisherId, publisherId, StringComparison.Ordinal);

    private static string? PublisherIdText(object? publisherId) => publisherId switch
    {
        null => null,
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => publisherId.ToString()
    };

    private string DescribeDecodeError(DataSetDecodeErrorReason reason) => reason == DataSetDecodeErrorReason.MetadataMajorVersion
        ? _publisherMetaData
            ? "the DataSetMessage's ConfigurationVersion major version differs from the publisher's DataSetMetaData (waiting for the new metadata)"
            : $"the DataSetMessage's ConfigurationVersion major version is not the configured ConfigurationMajorVersion {_options.ConfigurationMajorVersion}"
        : $"DataSet decode error {reason}";

    /// <summary>
    /// Logger handed to the stack's message classes for one decode: the stack logs (and swallows) decode
    /// exceptions at Error level; the first one is kept as the decode error, everything is passed on at Debug.
    /// </summary>
    private sealed class DecodeErrorLogger : ILogger
    {
        private readonly ILogger _inner;

        public DecodeErrorLogger(ILogger inner) => _inner = inner;

        public string? Error { get; private set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Error || _inner.IsEnabled(LogLevel.Debug);

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            string text = formatter(state, exception);
            if (logLevel >= LogLevel.Error && Error == null)
            {
                Error = exception != null ? $"{text}: {exception.Message}" : text;
            }
            if (_inner.IsEnabled(LogLevel.Debug)) _inner.LogDebug(exception, "OPC UA PubSub stack: {Message}", text);
        }
    }
}
