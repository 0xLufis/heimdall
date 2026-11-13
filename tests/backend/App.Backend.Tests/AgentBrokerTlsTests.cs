using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using App.Agent.Daemon;
using App.Agent.Daemon.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet.Server;
using Xunit;

namespace App.Backend.Tests;

/// <summary>
/// TLS to the MQTT broker independent of client-certificate auth (MQTT_USE_TLS / AgentConfig.MqttUseTls),
/// with the broker certificate checked against TrustedCaCertificatesPem.
/// </summary>
public class AgentBrokerTlsTests
{
    private static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private static MqttAgentClient Client(AgentConfig config, Dictionary<string, string?> environment) =>
        new(NullLogger<MqttAgentClient>.Instance, new ConfigurationService(NullLogger<ConfigurationService>.Instance, config),
            environment: name => environment.TryGetValue(name, out var value) ? value : null);

    [Theory]
    [InlineData(null, false, false, 1883)]
    [InlineData(null, true, true, 8883)]
    [InlineData("true", false, true, 8883)]
    [InlineData("1", false, true, 8883)]
    [InlineData("false", true, false, 1883)]
    [InlineData("no", true, false, 1883)]
    [InlineData("maybe", true, true, 8883)] // unreadable value: the configuration decides
    public void UseTls_ComesFromTheEnvironment_ElseTheConfiguration_AndChangesTheDefaultPort(string? env, bool configured, bool expected, int expectedPort)
    {
        var client = Client(new AgentConfig { BackendUrl = "http://broker.plant.local:5001", MqttUseTls = configured },
            new() { ["MQTT_USE_TLS"] = env });
        Assert.Equal(expected, client.UseTls);
        Assert.Equal("broker.plant.local", client.BrokerHost);
        Assert.Equal(expectedPort, client.BrokerPort);

        // An explicit port always wins.
        var explicitPort = Client(new AgentConfig { MqttUseTls = configured },
            new() { ["MQTT_USE_TLS"] = env, ["MQTT_BROKER_HOST"] = "10.0.0.10", ["MQTT_BROKER_PORT"] = "18883" });
        Assert.Equal(18883, explicitPort.BrokerPort);
    }

    [Fact]
    public async Task Tls_ConnectsOnlyWhenTheBrokerCertificateIsTrusted_WithoutAClientCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName("localhost");
        request.CertificateExtensions.Add(san.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        using var serverCertificate = X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pfx), null);

        int tlsPort = FreeTcpPort();
        var factory = new MqttServerFactory();
        using var broker = factory.CreateMqttServer(factory.CreateServerOptionsBuilder()
            .WithEncryptedEndpoint().WithEncryptedEndpointBoundIPAddress(IPAddress.Loopback).WithEncryptedEndpointPort(tlsPort)
            .WithEncryptionCertificate(serverCertificate).Build());
        var published = new List<string>();
        broker.InterceptingPublishAsync += e => { lock (published) published.Add(e.ApplicationMessage.Topic); return Task.CompletedTask; };
        await broker.StartAsync();
        try
        {
            var environment = new Dictionary<string, string?>
            {
                ["MQTT_BROKER_HOST"] = "localhost",
                ["MQTT_BROKER_PORT"] = tlsPort.ToString(),
                ["MQTT_USE_TLS"] = "true"
            };

            // Broker certificate not in TrustedCaCertificatesPem (and not trusted by the OS): refused.
            await using (var untrusted = Client(new AgentConfig { AuthType = "NoAuth" }, environment))
            {
                Assert.False(await untrusted.EnsureConnectedAsync());
            }

            // Trusted through the agent's CA bundle: TLS without client-certificate authentication.
            await using (var trusted = Client(new AgentConfig { AuthType = "NoAuth", TrustedCaCertificatesPem = certificate.ExportCertificatePem() }, environment))
            {
                Assert.True(await trusted.EnsureConnectedAsync());
                Assert.True(await trusted.PublishRawAsync("heimdall/devices/tls-test/events", new byte[] { 1 }));
            }

            // Plain MQTT to the TLS port does not get through either.
            environment["MQTT_USE_TLS"] = "false";
            await using (var plain = Client(new AgentConfig { AuthType = "NoAuth", TrustedCaCertificatesPem = certificate.ExportCertificatePem() }, environment))
            {
                Assert.False(await plain.EnsureConnectedAsync());
            }
        }
        finally
        {
            await broker.StopAsync();
        }

        lock (published) Assert.Equal(new[] { "heimdall/devices/tls-test/events" }, published);
    }
}
