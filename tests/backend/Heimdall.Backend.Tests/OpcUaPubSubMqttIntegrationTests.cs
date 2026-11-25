using System.Net;
using System.Net.Sockets;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Infrastructure.Beckhoff;
using Heimdall.Agent.Daemon.Infrastructure.Identity;
using Heimdall.Agent.Daemon.Infrastructure.OpcPubSub;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using Heimdall.Backend.Api.Services;
using Heimdall.Shared.Protos.Telemetry;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet.Protocol;
using MQTTnet.Server;
using Opc.Ua;

namespace Heimdall.Backend.Tests;

/// <summary>
/// OPC UA PubSub end to end, hermetic: the OPC Foundation PubSub stack publishes JSON and UADP
/// DataSetMessages (and its retained DataSetMetaData) through MQTTnet's in-process broker on a
/// loopback port; the agent's driver, created by the real <see cref="PlcDriverFactory"/> and run by
/// <see cref="PlcDriverHost"/>, subscribes with credentials and the host publishes the
/// <c>AdsPlcMemoryBlock</c> the backend's station extractor understands.
/// </summary>
public sealed class OpcUaPubSubMqttIntegrationTests : IAsyncLifetime
{
    private const string UserName = "pubsub-reader";
    private const string Password = "s3cret";
    private const string Topic = "plant/line1/pubsub";
    private const string MetaDataTopic = "plant/line1/pubsub/$Metadata";

    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall-pubsub-" + Guid.NewGuid().ToString("N"));
    private readonly int _port = FreeTcpPort();
    private MqttServer? _broker;
    private int _refusedConnections;

    public async Task InitializeAsync()
    {
        var factory = new MqttServerFactory();
        _broker = factory.CreateMqttServer(factory.CreateServerOptionsBuilder().WithDefaultEndpoint()
            .WithDefaultEndpointBoundIPAddress(IPAddress.Loopback).WithDefaultEndpointPort(_port).Build());
        _broker.ValidatingConnectionAsync += e =>
        {
            // The stack's publisher connects anonymously; the agent's subscriber must authenticate.
            if (e.ClientId.StartsWith("heimdall-pubsub-", StringComparison.Ordinal) && (e.UserName != UserName || e.Password != Password))
            {
                e.ReasonCode = MqttConnectReasonCode.BadUserNameOrPassword;
                Interlocked.Increment(ref _refusedConnections);
            }
            return Task.CompletedTask;
        };
        await _broker.StartAsync();
    }

    public async Task DisposeAsync()
    {
        if (_broker != null)
        {
            await _broker.StopAsync();
            _broker.Dispose();
        }
        TestDirectory.TryDelete(_root);
    }

    private static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private PlcDriverConfig Driver(string encoding, string metaDataSource, string password = Password)
    {
        var config = OpcUaPubSubPlcDriverTests.Config(encoding, $"mqtt://127.0.0.1:{_port}", o =>
        {
            o.Topic = Topic;
            o.MetaDataTopic = MetaDataTopic;
            o.MetaDataSource = metaDataSource;
            o.UserName = UserName;
            o.Password = password;
            if (metaDataSource == "Publisher") o.DataSetFields.Clear();
        });
        config.Points.Add(new PlcPointConfig { Field = "MachineState", Address = "MachineState" });
        return config;
    }

    private (PlcDriverHost Host, RecordingMqttClient Mqtt) CreateHost(PlcDriverConfig driver)
    {
        var agentConfig = new AgentConfig { Environment = "Development", PlcDrivers = { driver } };
        Assert.DoesNotContain(AgentConfigValidator.Validate(agentConfig), i => i.IsError);
        var paths = AgentPaths.ForRoot(_root);
        var service = new ConfigurationService(NullLogger<ConfigurationService>.Instance, agentConfig, paths);
        var factory = new PlcDriverFactory(paths, NullLoggerFactory.Instance, new NoAds());
        var mqtt = new RecordingMqttClient();
        return (new PlcDriverHost(service, factory, mqtt, new StubIdentity(), NullLogger<PlcDriverHost>.Instance), mqtt);
    }

    [Theory]
    [InlineData("Json", "Configured")]
    [InlineData("Json", "Publisher")]
    [InlineData("Uadp", "Configured")]
    [InlineData("Uadp", "Publisher")]
    public async Task StackPublisher_ThroughABroker_BecomesAPlcMemoryBlock(string encoding, string metaDataSource)
    {
        using var publisher = new OpcUaPubSubTestPublisher(encoding == "Json" ? Profiles.PubSubMqttJsonTransport : Profiles.PubSubMqttUadpTransport,
            $"mqtt://127.0.0.1:{_port}", 42, Topic, MetaDataTopic, publishingIntervalMs: 100);
        publisher.Start();
        // Publisher metadata: the stack sends its DataSetMetaData once, retained, before the driver subscribes.
        await Task.Delay(500);

        var driver = Driver(encoding, metaDataSource);
        var (host, mqtt) = CreateHost(driver);
        try
        {
            await host.ApplyConfigurationAsync(CancellationToken.None);
            var running = Assert.Single(host.Drivers);
            Assert.IsType<OpcUaPubSubPlcDriver>(running);
            await PlcTestWait.UntilAsync(() => running.GetHealth().PointsGood == 4, TimeSpan.FromSeconds(20),
                () => $"PubSub values ({running.GetHealth().State}, {running.GetHealth().Detail}, {running.GetHealth().LastError})");

            publisher.Write("SpindleRpm", 1720.0);
            await PlcTestWait.UntilAsync(() => Equals(running.Values["SpindleRpm"].Value, 1720.0), TimeSpan.FromSeconds(10), "the new value");

            await host.PublishDueAsync(CancellationToken.None);
            var (topic, message, qos) = Assert.Single(mqtt.Published);
            Assert.Equal("heimdall/devices/ipc-pubsub-1/plc_memory", topic);
            Assert.Equal(0, qos);
            var block = Assert.IsType<AdsPlcMemoryBlock>(message);
            Assert.Equal("OpcUaPubSub.line1-pubsub", block.SymbolName);
            Assert.Equal("Heimdall.OpcUaPubSub", block.PlcTypeName);
            Assert.Equal(QualityCode.QualityGood, block.Quality);
            Assert.Equal("CNC-07", block.Metadata["StationId"]);
            Assert.Equal(1720.0, block.StructuredValue.StructValue.Fields["SpindleRpm"].DoubleValue);
            Assert.Equal("RUNNING", block.StructuredValue.StructValue.Fields["MachineState"].StringValue);

            var snapshot = StationTelemetryExtractor.Extract(block, out _);
            Assert.NotNull(snapshot);
            Assert.Equal(1720.0, snapshot!.SpindleRpm);
            Assert.Equal(41.25, snapshot.TemperatureC);
            Assert.Equal(1234, snapshot.TotalPartsProduced);

            var health = running.GetHealth();
            Assert.True(health.Connected);
            Assert.Equal(0, health.PubSub!.DecodeErrors);
            Assert.Equal(0, health.PubSub.SequenceGaps);
            Assert.True(health.PubSub.DataSetMessages >= 2);
            if (metaDataSource == "Publisher")
            {
                Assert.True(health.PubSub.MetaDataMessages >= 1);
                Assert.StartsWith("Telemetry 1.1", health.PubSub.MetaData, StringComparison.Ordinal);
            }
        }
        finally
        {
            await host.StopDriversAsync();
        }
    }

    [Fact]
    public void OversizedMqttPayload_IsNotCopied_AndCountsAsADecodeError()
    {
        int size = OpcUaPubSubPlcDriver.MaxMessageBytes + 1;
        var oversized = MqttPubSubTransport.ToRawMessage(new System.Buffers.ReadOnlySequence<byte>(new byte[size]), Topic);
        Assert.Empty(oversized.Payload); // refused by its length, before a second copy is made
        Assert.Equal(size, oversized.RefusedLength);
        var small = MqttPubSubTransport.ToRawMessage(new System.Buffers.ReadOnlySequence<byte>(new byte[] { 1, 2, 3 }), Topic);
        Assert.Equal(new byte[] { 1, 2, 3 }, small.Payload);
        Assert.Null(small.RefusedLength);

        var driver = new OpcUaPubSubPlcDriver(OpcUaPubSubPlcDriverTests.Config(), OpcUaPubSubTestPublisher.Telemetry, null, NullLogger.Instance);
        driver.HandleMessage(oversized);
        Assert.Equal(1, driver.GetHealth().PubSub!.DecodeErrors);
        Assert.Contains($"message of {size} bytes exceeds", driver.GetHealth().LastError, StringComparison.Ordinal);
    }

    [Fact]
    public async Task WrongBrokerPassword_KeepsTheDriverReconnecting_WithTheReason()
    {
        var (host, _) = CreateHost(Driver("Json", "Configured", password: "wrong"));
        try
        {
            await host.ApplyConfigurationAsync(CancellationToken.None);
            var running = Assert.Single(host.Drivers);
            await PlcTestWait.UntilAsync(() => running.GetHealth().ErrorCount > 0, TimeSpan.FromSeconds(10), "a refused connection");

            var health = running.GetHealth();
            Assert.False(health.Connected);
            Assert.True(Volatile.Read(ref _refusedConnections) > 0);
            Assert.Contains("BadUserNameOrPassword", health.LastError, StringComparison.Ordinal);
        }
        finally
        {
            await host.StopDriversAsync();
        }
    }

    [Fact]
    public async Task Mqtts_ConnectsOnlyWhenTheBrokerCertificateIsTrusted()
    {
        using var key = System.Security.Cryptography.RSA.Create(2048);
        var request = new System.Security.Cryptography.X509Certificates.CertificateRequest("CN=localhost", key,
            System.Security.Cryptography.HashAlgorithmName.SHA256, System.Security.Cryptography.RSASignaturePadding.Pkcs1);
        var san = new System.Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        // The broker needs the certificate with its private key, loaded from PKCS #12.
        using var serverCertificate = System.Security.Cryptography.X509Certificates.X509CertificateLoader.LoadPkcs12(
            certificate.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx), null);
        int tlsPort = FreeTcpPort();
        var factory = new MqttServerFactory();
        using var tlsBroker = factory.CreateMqttServer(factory.CreateServerOptionsBuilder()
            .WithEncryptedEndpoint().WithEncryptedEndpointBoundIPAddress(IPAddress.Loopback).WithEncryptedEndpointPort(tlsPort)
            .WithEncryptionCertificate(serverCertificate).Build());
        await tlsBroker.StartAsync();
        try
        {
            async Task<PlcDriverHealth> Run(string? trustedPem)
            {
                var driver = Driver("Json", "Configured");
                driver.Endpoint = $"mqtts://localhost:{tlsPort}";
                driver.OpcUaPubSub!.TrustedBrokerCertificatesPem = trustedPem;
                var (host, _) = CreateHost(driver);
                try
                {
                    await host.ApplyConfigurationAsync(CancellationToken.None);
                    var running = Assert.Single(host.Drivers);
                    await PlcTestWait.UntilAsync(() => running.GetHealth().Connected || running.GetHealth().ErrorCount > 0, TimeSpan.FromSeconds(10), "a TLS verdict");
                    return running.GetHealth();
                }
                finally
                {
                    await host.StopDriversAsync();
                }
            }

            var untrusted = await Run(null);
            Assert.False(untrusted.Connected);
            Assert.Contains("certificate", untrusted.LastError, StringComparison.OrdinalIgnoreCase);

            var trusted = await Run(certificate.ExportCertificatePem());
            Assert.True(trusted.Connected, trusted.LastError);
        }
        finally
        {
            await tlsBroker.StopAsync();
        }
    }

    private sealed class StubIdentity : IMachineIdentity
    {
        public string MachineIdentifier => "ipc-pubsub-1";
        public string Source => "test";
        public string ResolveMacAddress(IEnumerable<NetworkAdapterInfo>? adapters = null) => string.Empty;
    }

    private sealed class NoAds : IAdsConnectionFactory
    {
        public IAdsConnection Create(PlcDriverConfig config) => throw new NotSupportedException("no ADS in this test");
    }
}
