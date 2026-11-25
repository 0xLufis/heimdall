using Heimdall.Agent.Daemon.Infrastructure.OpcPubSub;
using Microsoft.Extensions.Logging.Abstractions;
using Opc.Ua;
using Opc.Ua.PubSub;

namespace Heimdall.Backend.Tests;

/// <summary>
/// An OPC UA PubSub publisher built with the OPC Foundation PubSub stack (the publisher side of the
/// package the agent's driver decodes with): one connection, one WriterGroup, one DataSetWriter
/// publishing the DataSet <c>Telemetry</c> (SpindleRpm Double, TemperatureC Double, PartsProduced UInt32,
/// MachineState String). <see cref="Encode"/> produces the NetworkMessages of one publishing cycle
/// without a network; <see cref="Start"/> publishes through the configured transport.
/// </summary>
internal sealed class OpcUaPubSubTestPublisher : IDisposable
{
    public const ushort WriterGroupId = 7;
    public const ushort DataSetWriterId = 3;
    public const ushort DataNamespace = 2;
    public const string DataSetName = "Telemetry";

    public static readonly ITelemetryContext Telemetry = new OpcUaPubSubTelemetryContext(NullLoggerFactory.Instance);

    private readonly WriterGroupPublishState _state = new();

    public OpcUaPubSubTestPublisher(string transportProfile, string url, object publisherId, string? topic = null, string? metaDataTopic = null,
        double publishingIntervalMs = 100, uint majorVersion = 1, DataSetFieldContentMask fieldMask = DataSetFieldContentMask.None,
        bool singleDataSetMessage = false, IReadOnlyCollection<string>? omitFields = null)
    {
        Configuration = CreateConfiguration(transportProfile, url, publisherId, topic, metaDataTopic, publishingIntervalMs, majorVersion, fieldMask, singleDataSetMessage,
            omitFields ?? Array.Empty<string>());
        Application = UaPubSubApplication.Create(Configuration, Telemetry);
        if (omitFields?.Contains("SpindleRpm") != true) Write("SpindleRpm", 1500.5);
        if (omitFields?.Contains("TemperatureC") != true) Write("TemperatureC", 41.25);
        if (omitFields?.Contains("PartsProduced") != true) Write("PartsProduced", 1234u);
        if (omitFields?.Contains("MachineState") != true) Write("MachineState", "RUNNING");
    }

    public PubSubConfigurationDataType Configuration { get; }

    public UaPubSubApplication Application { get; }

    private IUaPubSubConnection Connection => Application.PubSubConnections[0];

    private WriterGroupDataType WriterGroup => Configuration.Connections[0].WriterGroups[0];

    public static DataSetMetaDataType MetaData(uint majorVersion) => new()
    {
        Name = DataSetName,
        DataSetClassId = Uuid.Empty,
        ConfigurationVersion = new ConfigurationVersionDataType { MajorVersion = majorVersion, MinorVersion = 1 },
        Fields =
        [
            Field("SpindleRpm", BuiltInType.Double, DataTypeIds.Double),
            Field("TemperatureC", BuiltInType.Double, DataTypeIds.Double),
            Field("PartsProduced", BuiltInType.UInt32, DataTypeIds.UInt32),
            Field("MachineState", BuiltInType.String, DataTypeIds.String)
        ]
    };

    private static FieldMetaData Field(string name, BuiltInType type, NodeId dataType) => new()
    {
        Name = name,
        DataSetFieldId = new Uuid(Guid.NewGuid()),
        BuiltInType = (byte)type,
        DataType = dataType,
        ValueRank = ValueRanks.Scalar
    };

    public void Write(string field, object value) =>
        Application.DataStore.WritePublishedDataItem(new NodeId(field, DataNamespace), Attributes.Value, new DataValue(new Variant(value)));

    /// <summary>A field whose source reports a bad status (and no value).</summary>
    public void WriteStatus(string field, StatusCode status) =>
        Application.DataStore.WritePublishedDataItem(new NodeId(field, DataNamespace), Attributes.Value, new DataValue(status));

    /// <summary>The NetworkMessages of one publishing cycle (DataSetMetaData first when it changed), encoded.</summary>
    public List<(byte[] Payload, bool IsMetaData)> Encode()
    {
        var context = new ServiceMessageContext(Telemetry);
        return Connection.CreateNetworkMessages(WriterGroup, _state)
            .Select(m => (m.Encode(context), m.IsMetaDataMessage))
            .ToList();
    }

    /// <summary>The DataSetMessage of one publishing cycle.</summary>
    public byte[] EncodeData() => Encode().Single(m => !m.IsMetaData).Payload;

    public void Start() => Application.Start();

    public void Dispose() => Application.Dispose();

    private static PubSubConfigurationDataType CreateConfiguration(string profile, string url, object publisherId, string? topic, string? metaDataTopic,
        double publishingIntervalMs, uint majorVersion, DataSetFieldContentMask fieldMask, bool singleDataSetMessage, IReadOnlyCollection<string> omitFields)
    {
        var connection = new PubSubConnectionDataType
        {
            Name = "Test publisher",
            Enabled = true,
            PublisherId = new Variant(publisherId),
            TransportProfileUri = profile,
            Address = new ExtensionObject(new NetworkAddressUrlDataType { NetworkInterface = string.Empty, Url = url })
        };

        bool uadp = profile != Profiles.PubSubMqttJsonTransport;
        bool mqtt = profile != Profiles.PubSubUdpUadpTransport;
        var writerGroup = new WriterGroupDataType
        {
            Name = "WriterGroup 7",
            Enabled = true,
            WriterGroupId = WriterGroupId,
            PublishingInterval = publishingIntervalMs,
            KeepAliveTime = 5000,
            MaxNetworkMessageSize = 1500,
            MessageSettings = uadp
                ? new ExtensionObject(new UadpWriterGroupMessageDataType
                {
                    DataSetOrdering = DataSetOrderingType.AscendingWriterId,
                    GroupVersion = 0,
                    NetworkMessageContentMask = (uint)(UadpNetworkMessageContentMask.PublisherId | UadpNetworkMessageContentMask.GroupHeader |
                        UadpNetworkMessageContentMask.WriterGroupId | UadpNetworkMessageContentMask.GroupVersion |
                        UadpNetworkMessageContentMask.NetworkMessageNumber | UadpNetworkMessageContentMask.SequenceNumber |
                        UadpNetworkMessageContentMask.PayloadHeader)
                })
                : new ExtensionObject(new JsonWriterGroupMessageDataType
                {
                    NetworkMessageContentMask = (uint)(JsonNetworkMessageContentMask.NetworkMessageHeader | JsonNetworkMessageContentMask.DataSetMessageHeader |
                        JsonNetworkMessageContentMask.PublisherId | (singleDataSetMessage ? JsonNetworkMessageContentMask.SingleDataSetMessage : 0))
                }),
            TransportSettings = mqtt
                ? new ExtensionObject(new BrokerWriterGroupTransportDataType { QueueName = topic })
                : new ExtensionObject(new DatagramWriterGroupTransportDataType())
        };

        var writer = new DataSetWriterDataType
        {
            Name = "Writer 3",
            DataSetWriterId = DataSetWriterId,
            Enabled = true,
            DataSetFieldContentMask = (uint)fieldMask,
            DataSetName = DataSetName,
            KeyFrameCount = 1,
            MessageSettings = uadp
                ? new ExtensionObject(new UadpDataSetWriterMessageDataType
                {
                    DataSetMessageContentMask = (uint)(UadpDataSetMessageContentMask.Status | UadpDataSetMessageContentMask.MajorVersion |
                        UadpDataSetMessageContentMask.MinorVersion | UadpDataSetMessageContentMask.SequenceNumber | UadpDataSetMessageContentMask.Timestamp)
                })
                : new ExtensionObject(new JsonDataSetWriterMessageDataType
                {
                    DataSetMessageContentMask = (uint)(JsonDataSetMessageContentMask.DataSetWriterId | JsonDataSetMessageContentMask.MetaDataVersion |
                        JsonDataSetMessageContentMask.SequenceNumber | JsonDataSetMessageContentMask.Timestamp | JsonDataSetMessageContentMask.Status)
                })
        };
        if (mqtt)
        {
            writer.TransportSettings = new ExtensionObject(new BrokerDataSetWriterTransportDataType
            {
                QueueName = topic,
                MetaDataQueueName = metaDataTopic,
                MetaDataUpdateTime = 0
            });
        }
        writerGroup.DataSetWriters.Add(writer);
        connection.WriterGroups.Add(writerGroup);

        var metaData = MetaData(majorVersion);
        metaData.Fields = new FieldMetaDataCollection(metaData.Fields.Where(f => !omitFields.Contains(f.Name)));
        var source = new PublishedDataItemsDataType { PublishedData = [] };
        foreach (var field in metaData.Fields)
        {
            source.PublishedData.Add(new PublishedVariableDataType { PublishedVariable = new NodeId(field.Name, DataNamespace), AttributeId = Attributes.Value });
        }

        return new PubSubConfigurationDataType
        {
            Connections = [connection],
            PublishedDataSets = [new PublishedDataSetDataType { Name = DataSetName, DataSetMetaData = metaData, DataSetSource = new ExtensionObject(source) }]
        };
    }
}
