using System.Net;
using System.Net.Sockets;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.OpcPubSub;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using Heimdall.Shared.Protos.Telemetry;
using Microsoft.Extensions.Logging.Abstractions;
using Opc.Ua;

namespace Heimdall.Backend.Tests;

/// <summary>
/// OPC UA PubSub driver (hermetic): endpoint parsing and validation, decoding of JSON and UADP
/// NetworkMessages produced by the OPC Foundation PubSub stack's publisher side (configured and
/// publisher metadata, PublisherId / WriterGroupId / DataSetWriterId filters, secured messages refused,
/// decode errors, sequence gaps), the mapping to points and the plc_memory block, the message timeout,
/// and the UDP transport on a loopback port.
/// </summary>
public sealed class OpcUaPubSubPlcDriverTests
{
    private const string JsonProfile = Profiles.PubSubMqttJsonTransport;
    private const string MqttUadpProfile = Profiles.PubSubMqttUadpTransport;

    internal static PlcDriverConfig Config(string encoding = "Json", string endpoint = "mqtt://broker:1883", Action<OpcUaPubSubDriverOptions>? configure = null)
    {
        var options = new OpcUaPubSubDriverOptions
        {
            Encoding = encoding,
            Topic = endpoint.StartsWith("mqtt", StringComparison.Ordinal) ? "plant/line1/pubsub" : null,
            PublisherId = "42",
            DataSetWriterId = OpcUaPubSubTestPublisher.DataSetWriterId,
            ConfigurationMajorVersion = 1,
            AllowUnsecured = true,
            DataSetFields =
            {
                new PubSubFieldConfig { Name = "SpindleRpm", DataType = "Double" },
                new PubSubFieldConfig { Name = "TemperatureC", DataType = "Double" },
                new PubSubFieldConfig { Name = "PartsProduced", DataType = "UInt32" },
                new PubSubFieldConfig { Name = "MachineState", DataType = "String" }
            }
        };
        configure?.Invoke(options);
        return new PlcDriverConfig
        {
            Name = "line1-pubsub",
            Kind = PlcDriverKinds.OpcUaPubSub,
            Endpoint = endpoint,
            StationId = "CNC-07",
            PublishIntervalMs = 100,
            OpcUaPubSub = options,
            Points =
            {
                new PlcPointConfig { Field = "SpindleRpm", Address = "SpindleRpm" },
                new PlcPointConfig { Field = "TemperatureC", Address = "TemperatureC" },
                new PlcPointConfig { Field = "PartsProduced", Address = "PartsProduced" }
            }
        };
    }

    private static OpcUaPubSubDecoder Decoder(PlcDriverConfig config) =>
        new(config.OpcUaPubSub!, config.Points, OpcUaPubSubTestPublisher.Telemetry, NullLogger.Instance);

    private static OpcUaPubSubPlcDriver Driver(PlcDriverConfig config, Func<IOpcUaPubSubTransport>? transport = null, TimeProvider? time = null) =>
        new(config, OpcUaPubSubTestPublisher.Telemetry, null, NullLogger.Instance, transport, time);

    private static List<ConfigIssue> Errors(AgentConfig config) => AgentConfigValidator.Validate(config).Where(i => i.IsError).ToList();

    // ------------------------------------------------------------------ endpoint and validation

    [Theory]
    [InlineData("mqtt://broker", PubSubTransportKind.Mqtt, "broker", 1883, false)]
    [InlineData("mqtts://broker.plant.local:8884", PubSubTransportKind.Mqtt, "broker.plant.local", 8884, true)]
    [InlineData("mqtts://10.0.0.5", PubSubTransportKind.Mqtt, "10.0.0.5", 8883, true)]
    [InlineData("opc.udp://239.0.0.1:4840", PubSubTransportKind.Udp, "239.0.0.1", 4840, false)]
    [InlineData("opc.udp://0.0.0.0:4841", PubSubTransportKind.Udp, "0.0.0.0", 4841, false)]
    public void Endpoint_IsParsedPerScheme(string text, PubSubTransportKind transport, string host, int port, bool tls)
    {
        var endpoint = OpcUaPubSubEndpoint.Parse(text);
        Assert.Equal(new OpcUaPubSubEndpoint(transport, host, port, tls), endpoint);
        Assert.Equal(host.StartsWith("239", StringComparison.Ordinal), endpoint.IsMulticast);
    }

    [Theory]
    [InlineData("opc.tcp://plc:4840")]
    [InlineData("opc.udp://plc-hostname:4840")]
    [InlineData("mqtt://broker/topic")]
    [InlineData("mqtt://user:pw@broker")]
    [InlineData("broker:1883")]
    public void Endpoint_RejectsOtherForms(string text) => Assert.Throws<ArgumentException>(() => OpcUaPubSubEndpoint.Parse(text));

    [Fact]
    public void ValidMqttAndUdpConfigurations_PassAndAreNormalised()
    {
        var mqtt = Config("json");
        mqtt.Kind = "opcuapubsub";
        mqtt.OpcUaPubSub!.MetaDataSource = "configured";
        var udp = Config("uadp", "opc.udp://239.0.0.1:4840", o => o.NetworkInterface = "eth1");
        udp.Name = "line2-udp";
        var config = new AgentConfig { PlcDrivers = { mqtt, udp } };

        Assert.Empty(AgentConfigValidator.Validate(config).Where(i => i.Field.StartsWith("PlcDrivers", StringComparison.Ordinal)).Select(i => $"{i.Field}: {i.Problem}"));
        Assert.Equal(PlcDriverKinds.OpcUaPubSub, mqtt.Kind);
        Assert.Equal("Json", mqtt.OpcUaPubSub.Encoding);
        Assert.Equal("Configured", mqtt.OpcUaPubSub.MetaDataSource);
        Assert.Equal("Uadp", udp.OpcUaPubSub!.Encoding);
    }

    [Theory]
    [InlineData("topic", "plant/#/x", "OpcUaPubSub.Topic")]
    [InlineData("topic", "plant/li+ne", "OpcUaPubSub.Topic")]
    [InlineData("topic", "", "OpcUaPubSub.Topic")]
    [InlineData("encoding", "Protobuf", "OpcUaPubSub.Encoding")]
    [InlineData("udp-json", "", "OpcUaPubSub.Encoding")]
    [InlineData("publisher-without-writer", "", "OpcUaPubSub.DataSetWriterId")]
    [InlineData("writer-range", "", "OpcUaPubSub.DataSetWriterId")]
    [InlineData("rawdata-without-type", "", "OpcUaPubSub.DataSetFields[0].DataType")]
    [InlineData("unknown-type", "", "OpcUaPubSub.DataSetFields[0].DataType")]
    [InlineData("point-not-in-dataset", "", "Points[0].Address")]
    [InlineData("password-without-user", "", "OpcUaPubSub.Password")]
    [InlineData("timeout", "", "OpcUaPubSub.MessageTimeoutMs")]
    [InlineData("bad-pem", "", "OpcUaPubSub.TrustedBrokerCertificatesPem")]
    public void BrokenSettings_AreErrors(string problem, string value, string field)
    {
        var driver = Config();
        var options = driver.OpcUaPubSub!;
        switch (problem)
        {
            case "topic": options.Topic = value; break;
            case "encoding": options.Encoding = "Protobuf"; break;
            case "udp-json": driver.Endpoint = "opc.udp://239.0.0.1:4840"; options.Topic = null; break;
            case "publisher-without-writer": options.MetaDataSource = "Publisher"; options.DataSetWriterId = 0; options.DataSetFields.Clear(); break;
            case "writer-range": options.DataSetWriterId = 70_000; break;
            case "rawdata-without-type": options.FieldEncoding = "RawData"; options.DataSetFields[0].DataType = null; break;
            case "unknown-type": options.DataSetFields[0].DataType = "Decimal128"; break;
            case "point-not-in-dataset": driver.Points[0].Address = "SpindleSpeed"; break;
            case "password-without-user": options.Password = "secret"; break;
            case "timeout": options.MessageTimeoutMs = 10; break;
            case "bad-pem": driver.Endpoint = "mqtts://broker"; options.TrustedBrokerCertificatesPem = "-----BEGIN CERTIFICATE-----\nnope\n-----END CERTIFICATE-----"; break;
        }

        var errors = Errors(new AgentConfig { PlcDrivers = { driver } });
        Assert.Contains(errors, e => e.Field.EndsWith(field, StringComparison.Ordinal));
    }

    [Fact]
    public void Production_NeedsAllowUnsecured_ForPlainMqttAndUdp_ButNotForMqtts()
    {
        var plain = Config();
        var tls = Config(endpoint: "mqtts://broker:8883");
        tls.Name = "tls";
        var udp = Config("Uadp", "opc.udp://239.0.0.1:4840");
        udp.Name = "udp";
        foreach (var driver in new[] { plain, tls, udp }) driver.OpcUaPubSub!.AllowUnsecured = false;

        var errors = Errors(new AgentConfig { Environment = "Production", PlcDrivers = { plain, tls, udp } });
        Assert.Equal(2, errors.Count(e => e.Field.EndsWith("OpcUaPubSub.AllowUnsecured", StringComparison.Ordinal)));
        Assert.DoesNotContain(errors, e => e.Field.Contains("(tls)", StringComparison.Ordinal));

        plain.OpcUaPubSub!.AllowUnsecured = true;
        udp.OpcUaPubSub!.AllowUnsecured = true;
        Assert.Empty(Errors(new AgentConfig { Environment = "Production", PlcDrivers = { plain, tls, udp } }));
    }

    [Fact]
    public void LocalApi_RedactsTheBrokerAndClientCertificatePasswords()
    {
        var driver = Config(endpoint: "mqtts://broker:8883", configure: o => { o.UserName = "reader"; o.Password = "broker-secret"; o.ClientCertificatePassword = "pfx-secret"; });
        var json = Heimdall.Agent.Daemon.LocalApi.AgentConfigRedactor.Redact(new AgentConfig { PlcDrivers = { driver } }).ToJsonString();

        Assert.DoesNotContain("broker-secret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("pfx-secret", json, StringComparison.Ordinal);
        Assert.Contains("\"reader\"", json, StringComparison.Ordinal);
    }

    [Fact]
    public void ConfiguredMetaData_FollowsDataSetFields_OrThePoints()
    {
        var withFields = OpcUaPubSubDecoder.BuildConfiguredMetaData(Config().OpcUaPubSub!, Config().Points);
        Assert.Equal(new[] { "SpindleRpm", "TemperatureC", "PartsProduced", "MachineState" }, withFields.Fields.Select(f => f.Name));
        Assert.Equal((byte)BuiltInType.UInt32, withFields.Fields[2].BuiltInType);
        Assert.Equal(1u, withFields.ConfigurationVersion.MajorVersion);

        var config = Config(configure: o => o.DataSetFields.Clear());
        config.Points.Add(new PlcPointConfig { Field = "SpindleRpmScaled", Address = "SpindleRpm", Scale = 0.001 });
        var fromPoints = OpcUaPubSubDecoder.BuildConfiguredMetaData(config.OpcUaPubSub!, config.Points);
        Assert.Equal(new[] { "SpindleRpm", "TemperatureC", "PartsProduced" }, fromPoints.Fields.Select(f => f.Name));
        Assert.Equal((byte)BuiltInType.Variant, fromPoints.Fields[0].BuiltInType);
    }

    // ------------------------------------------------------------------ decoding

    [Theory]
    [InlineData("Json", false)]
    [InlineData("Json", true)]
    [InlineData("Uadp", false)]
    public void StackEncodedDataSetMessages_AreDecoded_WithConfiguredMetaData(string encoding, bool singleDataSetMessage)
    {
        using var publisher = new OpcUaPubSubTestPublisher(encoding == "Json" ? JsonProfile : MqttUadpProfile, "mqtt://localhost:1883", 42,
            "plant/line1/pubsub", singleDataSetMessage: singleDataSetMessage);
        var decoder = Decoder(Config(encoding));

        var result = decoder.Decode(publisher.EncodeData());

        Assert.Equal(PubSubMessageOutcome.Data, result.Outcome);
        var dataSet = Assert.Single(result.DataSets);
        Assert.Equal("42", dataSet.PublisherId);
        Assert.Equal(OpcUaPubSubTestPublisher.DataSetWriterId, dataSet.DataSetWriterId);
        Assert.NotNull(dataSet.Timestamp);
        var values = dataSet.Fields.ToDictionary(f => f.Name, f => f.Value);
        Assert.Equal(1500.5, values["SpindleRpm"]);
        Assert.Equal(41.25, values["TemperatureC"]);
        Assert.Equal(1234u, values["PartsProduced"]);
        Assert.Equal("RUNNING", values["MachineState"]);
        Assert.All(dataSet.Fields, f => Assert.True(f.IsGood));
    }

    [Theory]
    [InlineData(DataSetFieldContentMask.RawData)]
    [InlineData(DataSetFieldContentMask.StatusCode | DataSetFieldContentMask.SourceTimestamp)]
    public void JsonRawDataAndDataValueFieldEncodings_AreDecoded(DataSetFieldContentMask mask)
    {
        using var publisher = new OpcUaPubSubTestPublisher(JsonProfile, "mqtt://localhost:1883", 42, "t", fieldMask: mask);
        var decoder = Decoder(Config(configure: o => o.FieldEncoding = mask == DataSetFieldContentMask.RawData ? "RawData" : "DataValue"));

        var result = decoder.Decode(publisher.EncodeData());

        Assert.Equal(PubSubMessageOutcome.Data, result.Outcome);
        Assert.Equal(1500.5, Assert.Single(result.DataSets).Fields.Single(f => f.Name == "SpindleRpm").Value);
    }

    [Theory]
    [InlineData("Json")]
    [InlineData("Uadp")]
    public void MessagesOfOtherPublishersAndWriters_AreFiltered(string encoding)
    {
        using var publisher = new OpcUaPubSubTestPublisher(encoding == "Json" ? JsonProfile : MqttUadpProfile, "mqtt://localhost:1883", 42, "t");
        var payload = publisher.EncodeData();

        Assert.Equal(PubSubMessageOutcome.Filtered, Decoder(Config(encoding, configure: o => o.PublisherId = "43")).Decode(payload).Outcome);
        Assert.Equal(PubSubMessageOutcome.Filtered, Decoder(Config(encoding, configure: o => o.DataSetWriterId = 4)).Decode(payload).Outcome);
        Assert.Equal(PubSubMessageOutcome.Data, Decoder(Config(encoding, configure: o => o.PublisherId = null)).Decode(payload).Outcome);
        if (encoding == "Uadp")
        {
            Assert.Equal(PubSubMessageOutcome.Filtered, Decoder(Config(encoding, configure: o => o.WriterGroupId = 8)).Decode(payload).Outcome);
            Assert.Equal(PubSubMessageOutcome.Data, Decoder(Config(encoding, configure: o => o.WriterGroupId = OpcUaPubSubTestPublisher.WriterGroupId)).Decode(payload).Outcome);
        }
    }

    [Theory]
    [InlineData("Json")]
    [InlineData("Uadp")]
    public void PublisherMetaData_IsWaitedFor_ThenUsed(string encoding)
    {
        using var publisher = new OpcUaPubSubTestPublisher(encoding == "Json" ? JsonProfile : MqttUadpProfile, "mqtt://localhost:1883", 42, "t", "t/meta");
        var decoder = Decoder(Config(encoding, configure: o => { o.MetaDataSource = "Publisher"; o.DataSetFields.Clear(); o.ConfigurationMajorVersion = 0; }));
        var cycle = publisher.Encode();
        var metaData = Assert.Single(cycle, m => m.IsMetaData).Payload;
        var data = Assert.Single(cycle, m => !m.IsMetaData).Payload;

        Assert.Equal(PubSubMessageOutcome.AwaitingMetaData, decoder.Decode(data).Outcome);
        Assert.Null(decoder.MetaData);

        Assert.Equal(PubSubMessageOutcome.MetaData, decoder.Decode(metaData).Outcome);
        Assert.Equal(OpcUaPubSubTestPublisher.DataSetName, decoder.MetaData!.Name);
        Assert.Equal(4, decoder.MetaData.Fields.Count);

        var result = decoder.Decode(data);
        Assert.Equal(PubSubMessageOutcome.Data, result.Outcome);
        Assert.Equal(1234u, Assert.Single(result.DataSets).Fields.Single(f => f.Name == "PartsProduced").Value);

        // Metadata of another writer is not taken.
        var other = Decoder(Config(encoding, configure: o => { o.MetaDataSource = "Publisher"; o.DataSetFields.Clear(); o.DataSetWriterId = 9; }));
        Assert.Equal(PubSubMessageOutcome.Filtered, other.Decode(metaData).Outcome);
        Assert.Null(other.MetaData);
    }

    [Theory]
    [InlineData("Json")]
    [InlineData("Uadp")]
    public void AnotherConfigurationMajorVersion_IsADecodeError(string encoding)
    {
        using var publisher = new OpcUaPubSubTestPublisher(encoding == "Json" ? JsonProfile : MqttUadpProfile, "mqtt://localhost:1883", 42, "t", majorVersion: 5);

        var result = Decoder(Config(encoding)).Decode(publisher.EncodeData());

        Assert.Equal(PubSubMessageOutcome.DecodeError, result.Outcome);
        Assert.Contains("major version", result.Detail, StringComparison.Ordinal);
        Assert.Equal(PubSubMessageOutcome.Data, Decoder(Config(encoding, configure: o => o.ConfigurationMajorVersion = 5)).Decode(publisher.EncodeData()).Outcome);
    }

    [Fact]
    public void SecuredUadpMessages_AreRefused_NotDecoded()
    {
        using var publisher = new OpcUaPubSubTestPublisher(MqttUadpProfile, "mqtt://localhost:1883", 42, "t");
        var payload = publisher.EncodeData();
        // VersionFlags: ExtendedFlags1 present (bit 7); ExtendedFlags1 bit 4 = security header present.
        Assert.NotEqual(0, payload[0] & 0x80);
        payload[1] |= 0x10;

        var result = Decoder(Config("Uadp")).Decode(payload);

        Assert.Equal(PubSubMessageOutcome.SecuredRefused, result.Outcome);
        Assert.Empty(result.DataSets);
    }

    [Theory]
    [InlineData("Json", "{\"MessageId\":\"1\",\"MessageType\":\"ua-data\",\"Messages\":[{\"DataSetWriterId\":3,\"Payload\":{\"Nope\":1}}]}")]
    [InlineData("Json", "{ not json")]
    [InlineData("Uadp", "\u0091ÿ")]
    public void MalformedMessages_AreDecodeErrors(string encoding, string text)
    {
        var bytes = encoding == "Json" ? System.Text.Encoding.UTF8.GetBytes(text) : text.Select(c => (byte)c).ToArray();
        var result = Decoder(Config(encoding, configure: o => { o.DataSetWriterId = 0; o.PublisherId = null; })).Decode(bytes);
        Assert.Equal(PubSubMessageOutcome.DecodeError, result.Outcome);
        Assert.False(string.IsNullOrEmpty(result.Detail));
    }

    // ------------------------------------------------------------------ driver: mapping, health, timeout

    [Fact]
    public async Task Driver_MapsFieldsToPoints_CountsMessagesAndGaps_AndBuildsThePlcMemoryBlock()
    {
        using var publisher = new OpcUaPubSubTestPublisher(MqttUadpProfile, "mqtt://localhost:1883", 42, "t");
        var config = Config("Uadp");
        config.Points.Add(new PlcPointConfig { Field = "SpindleKrpm", Address = "SpindleRpm", Scale = 0.001 });
        var transport = new ScriptedTransport();
        await using var driver = Driver(config, () => transport);
        using var cts = new CancellationTokenSource();
        var run = driver.RunAsync(cts.Token);
        await PlcTestWait.UntilAsync(() => driver.GetHealth().Connected, TimeSpan.FromSeconds(5), "connected");

        var first = publisher.EncodeData();
        publisher.Write("SpindleRpm", 1600.0);
        _ = publisher.EncodeData(); // lost on the way: a sequence gap
        publisher.Write("PartsProduced", 1300u);
        var third = publisher.EncodeData();

        driver.HandleMessage(new PubSubRawMessage(first, "t"));
        driver.HandleMessage(new PubSubRawMessage(third, "t"));
        driver.HandleMessage(new PubSubRawMessage(new byte[] { 0x91, 0xFF }, "t"));
        var secured = (byte[])third.Clone();
        secured[1] |= 0x10;
        driver.HandleMessage(new PubSubRawMessage(secured, "t"));

        var health = driver.GetHealth();
        Assert.Equal(4, health.PointsGood);
        Assert.NotNull(health.PubSub);
        Assert.Equal(4, health.PubSub!.MessagesReceived);
        Assert.Equal(2, health.PubSub.DataSetMessages);
        Assert.Equal(1, health.PubSub.SequenceGaps);
        Assert.Equal(1, health.PubSub.DecodeErrors);
        Assert.Equal(1, health.PubSub.SecuredRefused);
        Assert.Equal(2, health.ErrorCount);
        Assert.Contains("1 sequence gaps", health.Detail, StringComparison.Ordinal);
        Assert.StartsWith("Heimdall 1.0 (4 fields)", health.PubSub.MetaData, StringComparison.Ordinal);

        var block = PlcMemoryBlockBuilder.Build(config, driver.Values)!;
        Assert.Equal(QualityCode.QualityGood, block.Quality);
        Assert.Equal("Heimdall.OpcUaPubSub", block.PlcTypeName);
        Assert.Equal("CNC-07", block.Metadata["StationId"]);
        var fields = block.StructuredValue.StructValue.Fields;
        Assert.Equal(1600.0, fields["SpindleRpm"].DoubleValue);
        Assert.Equal(1.6, fields["SpindleKrpm"].DoubleValue, 6);
        Assert.Equal(41.25, fields["TemperatureC"].DoubleValue);
        Assert.Equal(new[] { "SpindleRpm", "TemperatureC", "PartsProduced", "SpindleKrpm" }, fields.Keys);

        cts.Cancel();
        await run;
    }

    [Theory]
    [InlineData("Json")]
    [InlineData("Uadp")]
    public void VariantFieldEncoding_ABadField_IsBad_NotTheTextOfItsStatus(string encoding)
    {
        using var publisher = new OpcUaPubSubTestPublisher(encoding == "Json" ? JsonProfile : MqttUadpProfile, "mqtt://localhost:1883", 42, "t");
        publisher.WriteStatus("TemperatureC", Opc.Ua.StatusCodes.BadCommunicationError);

        var result = Decoder(Config(encoding)).Decode(publisher.EncodeData());

        Assert.Equal(PubSubMessageOutcome.Data, result.Outcome);
        var fields = Assert.Single(result.DataSets).Fields.ToDictionary(f => f.Name);
        Assert.True(fields["SpindleRpm"].IsGood);
        Assert.True(fields["PartsProduced"].IsGood);
        Assert.False(fields["TemperatureC"].IsGood); // a StatusCode-typed Variant: the field's status, not a value
        Assert.Null(fields["TemperatureC"].Value);
    }

    [Fact]
    public async Task StructuredField_IsBad_AndReported_NotItsTypeName()
    {
        using var publisher = new OpcUaPubSubTestPublisher(JsonProfile, "mqtt://localhost:1883", 42, "t");
        publisher.Write("TemperatureC", new ExtensionObject(new Opc.Ua.Range(120, -20)));
        var config = Config();
        var transport = new ScriptedTransport();
        await using var driver = Driver(config, () => transport);
        using var cts = new CancellationTokenSource();
        var run = driver.RunAsync(cts.Token);
        await PlcTestWait.UntilAsync(() => driver.GetHealth().Connected, TimeSpan.FromSeconds(5), "connected");

        driver.HandleMessage(new PubSubRawMessage(publisher.EncodeData(), "t"));

        Assert.Equal(2, driver.GetHealth().PointsGood);
        Assert.False(driver.Values["TemperatureC"].IsGood);
        Assert.Null(driver.Values["TemperatureC"].Value);
        Assert.Contains("TemperatureC: structure not supported", driver.GetHealth().LastError, StringComparison.Ordinal);
        cts.Cancel();
        await run;
    }

    [Fact]
    public void VariantField_HoldingAStatusCode_IsTheValue_OnlyInAStatusCodeField()
    {
        var bad = new DataValue(new Variant(new StatusCode(Opc.Ua.StatusCodes.BadSensorFailure)));
        Assert.Equal(Opc.Ua.StatusCodes.BadSensorFailure, OpcUaPubSubDecoder.UnwrapVariantField(bad, (byte)BuiltInType.Double).StatusCode.Code);
        Assert.Null(OpcUaPubSubDecoder.UnwrapVariantField(bad, (byte)BuiltInType.Variant).Value);
        Assert.Same(bad, OpcUaPubSubDecoder.UnwrapVariantField(bad, (byte)BuiltInType.StatusCode));
        var uncertain = new DataValue(new Variant(new DataValue(new Variant(1.5), Opc.Ua.StatusCodes.UncertainInitialValue)));
        Assert.Equal(Opc.Ua.StatusCodes.UncertainInitialValue, OpcUaPubSubDecoder.UnwrapVariantField(uncertain, null).StatusCode.Code);
        var good = new DataValue(new Variant(1.5));
        Assert.Same(good, OpcUaPubSubDecoder.UnwrapVariantField(good, (byte)BuiltInType.Double));
    }

    [Fact]
    public async Task SequenceTracking_StaysBounded_WhateverPublisherIdsTheMessagesCarry()
    {
        // Anyone who can publish on the topic (or reach the UDP port) chooses the PublisherId of each message.
        using var publisher = new OpcUaPubSubTestPublisher(JsonProfile, "mqtt://localhost:1883", 42, "t");
        var config = Config(configure: o => o.PublisherId = null); // any publisher (the default)
        var transport = new ScriptedTransport();
        await using var driver = Driver(config, () => transport);
        using var cts = new CancellationTokenSource();
        var run = driver.RunAsync(cts.Token);
        await PlcTestWait.UntilAsync(() => driver.GetHealth().Connected, TimeSpan.FromSeconds(5), "connected");

        string json = System.Text.Encoding.UTF8.GetString(publisher.EncodeData());
        Assert.Contains("\"PublisherId\":\"42\"", json, StringComparison.Ordinal);
        for (int i = 0; i < 1000; i++)
        {
            var spoofed = json.Replace("\"PublisherId\":\"42\"", $"\"PublisherId\":\"sender-{i}\"", StringComparison.Ordinal);
            driver.HandleMessage(new PubSubRawMessage(System.Text.Encoding.UTF8.GetBytes(spoofed), "t"));
            if (i == 9) Assert.Equal(10, driver.TrackedWriters); // tracked while few
        }

        Assert.Equal(1000, driver.GetHealth().PubSub!.DataSetMessages);
        Assert.InRange(driver.TrackedWriters, 1, OpcUaPubSubPlcDriver.MaxTrackedWriters);
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task PublisherMetaData_WithoutAConfiguredField_MarksThatPointBad_InsteadOfFreezingIt()
    {
        // The PLC programmer renames TemperatureC: the publisher sends DataSetMetaData 2.1 without it.
        using var v1 = new OpcUaPubSubTestPublisher(JsonProfile, "mqtt://localhost:1883", 42, "t", "t/meta");
        using var v2 = new OpcUaPubSubTestPublisher(JsonProfile, "mqtt://localhost:1883", 42, "t", "t/meta", majorVersion: 2, omitFields: new[] { "TemperatureC" });
        var config = Config(configure: o => { o.MetaDataSource = "Publisher"; o.DataSetFields.Clear(); o.ConfigurationMajorVersion = 0; });
        var transport = new ScriptedTransport();
        await using var driver = Driver(config, () => transport);
        using var cts = new CancellationTokenSource();
        var run = driver.RunAsync(cts.Token);
        await PlcTestWait.UntilAsync(() => driver.GetHealth().Connected, TimeSpan.FromSeconds(5), "connected");

        foreach (var (payload, _) in v1.Encode()) driver.HandleMessage(new PubSubRawMessage(payload, "t"));
        Assert.Equal(3, driver.GetHealth().PointsGood);
        Assert.Equal(0, driver.GetHealth().ErrorCount);

        var cycle = v2.Encode();
        driver.HandleMessage(new PubSubRawMessage(Assert.Single(cycle, m => m.IsMetaData).Payload, "t/meta"));
        Assert.False(driver.Values["TemperatureC"].IsGood); // no DataSetMessage will carry it any more
        Assert.Contains("no field TemperatureC", driver.GetHealth().LastError, StringComparison.Ordinal);

        driver.HandleMessage(new PubSubRawMessage(Assert.Single(cycle, m => !m.IsMetaData).Payload, "t"));
        Assert.Equal(2, driver.GetHealth().PointsGood);
        Assert.False(driver.Values["TemperatureC"].IsGood);
        Assert.Equal(QualityCode.QualityUncertain, PlcMemoryBlockBuilder.Build(config, driver.Values)!.Quality);

        // The same metadata again (publishers repeat it) is not a new error.
        long errors = driver.GetHealth().ErrorCount;
        driver.HandleMessage(new PubSubRawMessage(Assert.Single(cycle, m => m.IsMetaData).Payload, "t/meta"));
        Assert.Equal(errors, driver.GetHealth().ErrorCount);

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task Driver_MarksValuesBad_WhenNoDataSetMessageArrivesWithinTheTimeout()
    {
        using var publisher = new OpcUaPubSubTestPublisher(JsonProfile, "mqtt://localhost:1883", 42, "t");
        var config = Config(configure: o => o.MessageTimeoutMs = 1_000);
        var transport = new ScriptedTransport();
        await using var driver = Driver(config, () => transport);
        using var cts = new CancellationTokenSource();
        var run = driver.RunAsync(cts.Token);
        await PlcTestWait.UntilAsync(() => driver.GetHealth().Connected, TimeSpan.FromSeconds(5), "connected");

        driver.HandleMessage(new PubSubRawMessage(publisher.EncodeData(), "t"));
        Assert.Equal(3, driver.GetHealth().PointsGood);

        Assert.Equal(1, driver.TrackedWriters);
        await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 0, TimeSpan.FromSeconds(10), "the values to go bad");
        var health = driver.GetHealth();
        Assert.True(health.Connected);
        Assert.Contains("no DataSetMessage", health.LastError, StringComparison.Ordinal);
        Assert.False(PlcMemoryBlockBuilder.CarriesValues(PlcMemoryBlockBuilder.Build(config, driver.Values)!));
        Assert.Equal(0, driver.TrackedWriters); // the sequence tracking starts over

        driver.HandleMessage(new PubSubRawMessage(publisher.EncodeData(), "t"));
        Assert.Equal(3, driver.GetHealth().PointsGood);

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task MessageTimeout_MarksTheValuesBad_WhileTheWallClockRunsBackwards()
    {
        using var publisher = new OpcUaPubSubTestPublisher(JsonProfile, "mqtt://localhost:1883", 42, "t");
        var config = Config(configure: o => o.MessageTimeoutMs = 1_000);
        var transport = new ScriptedTransport();
        var clock = new PlcTestClock { WallStepPerRead = TimeSpan.FromSeconds(-1) };
        await using var driver = Driver(config, () => transport, clock);
        using var cts = new CancellationTokenSource();
        var run = driver.RunAsync(cts.Token);
        await PlcTestWait.UntilAsync(() => driver.GetHealth().Connected, TimeSpan.FromSeconds(5), "connected");

        driver.HandleMessage(new PubSubRawMessage(publisher.EncodeData(), "t"));
        Assert.Equal(3, driver.GetHealth().PointsGood);

        // The watchdog measures the silence on the monotonic clock: the publisher went quiet a second ago.
        await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 0, TimeSpan.FromSeconds(10), "the values to go bad");
        Assert.Contains("no DataSetMessage", driver.GetHealth().LastError, StringComparison.Ordinal);

        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task UdpTransport_ReceivesUadpDatagrams_OnALoopbackPort()
    {
        int port = FreeUdpPort();
        using var publisher = new OpcUaPubSubTestPublisher(Profiles.PubSubUdpUadpTransport, $"opc.udp://127.0.0.1:{port}", (ushort)42);
        var config = Config("Uadp", $"opc.udp://127.0.0.1:{port}");
        await using var driver = Driver(config);
        using var cts = new CancellationTokenSource();
        var run = driver.RunAsync(cts.Token);
        await PlcTestWait.UntilAsync(() => driver.GetHealth().Connected, TimeSpan.FromSeconds(5), "the socket to be bound");

        using var sender = new UdpClient(AddressFamily.InterNetwork);
        await PlcTestWait.UntilAsync(() =>
        {
            var datagram = publisher.EncodeData();
            sender.Send(datagram, datagram.Length, new IPEndPoint(IPAddress.Loopback, port));
            return driver.GetHealth().PointsGood == 3;
        }, TimeSpan.FromSeconds(10), () => $"UDP values ({driver.GetHealth().Detail})");

        Assert.Equal(1500.5, driver.Values["SpindleRpm"].Value);
        cts.Cancel();
        await run;
    }

    [Fact]
    public async Task UdpTransport_OnAMulticastGroup_DropsDatagramsNotSentToTheGroup()
    {
        // The socket is bound to every address of the port; a unicast datagram to that port (from any
        // host that can route to it) is not a message of the group and must not reach the decoder.
        int port = FreeUdpPort();
        var config = Config("Uadp", $"opc.udp://239.255.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}:{port}");
        await using var transport = new UdpPubSubTransport(config, OpcUaPubSubEndpoint.Parse(config.Endpoint), NullLogger.Instance);
        var received = new System.Collections.Concurrent.ConcurrentQueue<PubSubRawMessage>();
        var connected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cts = new CancellationTokenSource();
        var run = transport.RunAsync(() => connected.TrySetResult(), received.Enqueue, cts.Token);
        if (await Task.WhenAny(connected.Task, run.WaitAsync(TimeSpan.FromSeconds(5))) != connected.Task)
        {
            // Joining a group needs a multicast route (CI containers may lack one); nothing to check then.
            Assert.True(run.IsFaulted, "the socket neither joined the group nor failed");
            return;
        }

        using (var sender = new UdpClient(AddressFamily.InterNetwork))
        {
            for (int i = 0; i < 5; i++) await sender.SendAsync(new byte[] { 0x01, 0x02, 0x03 }, new IPEndPoint(IPAddress.Loopback, port));
        }
        await Task.Delay(500);

        Assert.Empty(received);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
    }

    [Fact]
    public void UdpTransport_AcceptsOnlyDatagramsWhoseDestinationIsTheGroup()
    {
        var group = IPAddress.Parse("239.0.0.1");
        Assert.True(UdpPubSubTransport.IsSentToGroup(group, IPAddress.Parse("239.0.0.1")));
        Assert.False(UdpPubSubTransport.IsSentToGroup(group, IPAddress.Parse("239.0.0.2"))); // another group on the same port
        Assert.False(UdpPubSubTransport.IsSentToGroup(group, IPAddress.Parse("10.0.0.5"))); // unicast to the port
        Assert.False(UdpPubSubTransport.IsSentToGroup(group, null));
        Assert.True(UdpPubSubTransport.IsSentToGroup(IPAddress.Parse("ff12::8000:1"), IPAddress.Parse("ff12::8000:1")));
        Assert.False(UdpPubSubTransport.IsSentToGroup(IPAddress.Parse("ff12::8000:1"), IPAddress.Parse("ff12::8000:2")));
    }

    [Fact]
    public void UdpTransport_TurnsIpMulticastAllOff_OnLinux()
    {
        if (!OperatingSystem.IsLinux()) return; // other systems filter multicast per socket
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var value = new byte[4];
        socket.GetRawSocketOption(0, 49, value); // IPPROTO_IP, IP_MULTICAST_ALL
        Assert.Equal(1, BitConverter.ToInt32(value)); // Linux default: every group joined on the host
        Assert.True(UdpPubSubTransport.RestrictToJoinedGroups(socket));
        socket.GetRawSocketOption(0, 49, value);
        Assert.Equal(0, BitConverter.ToInt32(value));
    }

    /// <summary>
    /// UDP multicast with the stack's own UDP publisher (it sends on every non-loopback interface that is
    /// up). Gated: multicast needs a network interface with multicast routing, which CI containers and
    /// some sandboxes lack. Set HEIMDALL_TEST_OPCUA_PUBSUB_MULTICAST to <c>1</c>, or to the interface the
    /// driver should join the group on.
    /// </summary>
    [MulticastFact]
    public async Task UdpMulticast_ReceivesTheStackPublishersDatagrams()
    {
        int port = FreeUdpPort();
        string group = $"opc.udp://239.255.{Random.Shared.Next(1, 250)}.{Random.Shared.Next(1, 250)}:{port}";
        string setting = Environment.GetEnvironmentVariable(MulticastFactAttribute.EnvironmentVariable)!.Trim();
        var config = Config("Uadp", group, o => o.NetworkInterface = setting == "1" ? null : setting);
        await using var driver = Driver(config);
        using var cts = new CancellationTokenSource();
        var run = driver.RunAsync(cts.Token);
        await PlcTestWait.UntilAsync(() => driver.GetHealth().Connected, TimeSpan.FromSeconds(5), "the group to be joined");

        using var publisher = new OpcUaPubSubTestPublisher(Profiles.PubSubUdpUadpTransport, group, (ushort)42, publishingIntervalMs: 200);
        publisher.Start();
        await PlcTestWait.UntilAsync(() => driver.GetHealth().PointsGood == 3, TimeSpan.FromSeconds(15), () => $"multicast values ({driver.GetHealth().Detail})");

        Assert.Equal(1234u, driver.Values["PartsProduced"].Value);
        Assert.Equal(0, driver.GetHealth().PubSub!.DecodeErrors);
        cts.Cancel();
        await run;
    }

    private sealed class MulticastFactAttribute : FactAttribute
    {
        public const string EnvironmentVariable = "HEIMDALL_TEST_OPCUA_PUBSUB_MULTICAST";

        public MulticastFactAttribute()
        {
            if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvironmentVariable)))
            {
                Skip = $"Set {EnvironmentVariable}=1 (or a network interface name) to test UDP multicast.";
            }
        }
    }

    private static int FreeUdpPort()
    {
        using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        return ((IPEndPoint)probe.Client.LocalEndPoint!).Port;
    }

    /// <summary>A transport that connects at once and delivers nothing by itself (the test calls HandleMessage).</summary>
    private sealed class ScriptedTransport : IOpcUaPubSubTransport
    {
        public async Task RunAsync(Action onConnected, Action<PubSubRawMessage> onMessage, CancellationToken cancellationToken)
        {
            onConnected();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
