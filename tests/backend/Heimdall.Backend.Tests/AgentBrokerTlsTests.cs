using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Infrastructure;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet.Server;
using Xunit;

namespace Heimdall.Backend.Tests;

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

    // ------------------------------------------------------------ client certificate (HeimdallCert / UserCert)

    private static CertificateRequest ClientRequest(string subject, RSA key, string usage)
    {
        var request = new CertificateRequest(subject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(usage) }, false));
        return request;
    }

    private static X509Certificate2 Ca(string subject)
    {
        var request = new CertificateRequest(subject, RSA.Create(2048), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        return request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-10), DateTimeOffset.Now.AddYears(3));
    }

    private static X509Certificate2 Issued(X509Certificate2 ca, string subject, string usage, int days, bool withKey = true)
    {
        var key = RSA.Create(2048);
        using var certificate = ClientRequest(subject, key, usage)
            .Create(ca, DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(days), RandomNumberGenerator.GetBytes(8));
        return withKey ? certificate.CopyWithPrivateKey(key) : X509CertificateLoader.LoadCertificate(certificate.RawData);
    }

    private const string ServerAuthentication = "1.3.6.1.5.5.7.3.1";

    [Fact]
    public void ClientCertificate_FromPkcs12OrPem_IsLoadedWithItsPrivateKey_OrNotAtAll()
    {
        string dir = Path.Combine(Path.GetTempPath(), "heimdall_clientcert_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            using var key = RSA.Create(2048);
            using var certificate = ClientRequest("CN=HW-AGENT-1", key, MqttClientCertificate.ClientAuthenticationOid)
                .CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(30));
            X509Certificate2? Load(AgentConfig config, out string? error) => MqttClientCertificate.Load(config, null, DateTime.Now, out error);

            // PKCS#12 with a password: the old loader refused it (and never loaded a key at all).
            string pfx = Path.Combine(dir, "agent.pfx");
            File.WriteAllBytes(pfx, certificate.Export(X509ContentType.Pkcs12, "pfx-pass"));
            using (var fromPfx = Load(new AgentConfig { AuthType = "HeimdallCert", ClientCertificatePath = pfx, ClientCertificatePassword = "pfx-pass" }, out var error))
            {
                Assert.Null(error);
                Assert.True(fromPfx!.HasPrivateKey);
                Assert.Equal(certificate.Thumbprint, fromPfx.Thumbprint);
            }
            Assert.Null(Load(new AgentConfig { AuthType = "HeimdallCert", ClientCertificatePath = pfx, ClientCertificatePassword = "wrong" }, out var wrongPassword));
            Assert.Contains("could not be loaded", wrongPassword);

            // PEM certificate with its key in a separate file, or in the same file.
            string certPem = Path.Combine(dir, "agent.crt");
            string keyPem = Path.Combine(dir, "agent.key");
            File.WriteAllText(certPem, certificate.ExportCertificatePem());
            File.WriteAllText(keyPem, key.ExportPkcs8PrivateKeyPem());
            using (var fromPem = Load(new AgentConfig { AuthType = "UserCert", ClientCertificatePath = certPem, ClientCertificateKeyPath = keyPem }, out var error))
            {
                Assert.Null(error);
                Assert.True(fromPem!.HasPrivateKey);
            }
            string combined = Path.Combine(dir, "agent.pem");
            File.WriteAllText(combined, certificate.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem());
            using (var fromCombined = Load(new AgentConfig { AuthType = "HeimdallCert", ClientCertificatePath = combined }, out _))
            {
                Assert.True(fromCombined!.HasPrivateKey);
            }

            // A certificate without its key (PEM or DER) is no client certificate: the TLS handshake would send none.
            Assert.Null(Load(new AgentConfig { AuthType = "HeimdallCert", ClientCertificatePath = certPem }, out var noKey));
            Assert.NotNull(noKey);
            string der = Path.Combine(dir, "agent.cer");
            File.WriteAllBytes(der, certificate.Export(X509ContentType.Cert));
            Assert.Null(Load(new AgentConfig { AuthType = "HeimdallCert", ClientCertificatePath = der }, out var derError));
            Assert.NotNull(derError);

            // Nothing configured: a clear reason instead of a silent connection without the certificate.
            Assert.Null(Load(new AgentConfig { AuthType = "HeimdallCert" }, out var missing));
            Assert.Contains("ClientCertificatePath", missing);
            Assert.False(MqttClientCertificate.IsRequired(new AgentConfig { AuthType = "NoAuth" }));
        }
        finally
        {
            TestDirectory.TryDelete(dir);
        }
    }

    [Fact]
    public void UserCert_FromTheMachineStore_PresentsOnlyTheClientCertificateOfTheTrustedCa()
    {
        using var heimdallCa = Ca("CN=Heimdall Test CA");
        using var otherCa = Ca("CN=Configuration Manager CA");
        using var iis = ClientRequest("CN=ipc.plant.local", RSA.Create(2048), ServerAuthentication)
            .CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(2));
        using var configurationManager = Issued(otherCa, "CN=SCCM client", MqttClientCertificate.ClientAuthenticationOid, 400);
        using var withoutKey = Issued(heimdallCa, "CN=HW-AGENT-1 (no key)", MqttClientCertificate.ClientAuthenticationOid, 300, withKey: false);
        using var older = Issued(heimdallCa, "CN=HW-AGENT-1 old", MqttClientCertificate.ClientAuthenticationOid, 20);
        using var current = Issued(heimdallCa, "CN=HW-AGENT-1", MqttClientCertificate.ClientAuthenticationOid, 200);
        var store = new[] { iis, configurationManager, withoutKey, older, current };
        var config = new AgentConfig { AuthType = "UserCert", TrustedCaCertificatesPem = heimdallCa.ExportCertificatePem() };

        // The old code took the store's first time-valid certificate: here the web server's.
        Assert.Equal(current.Thumbprint, MqttClientCertificate.Select(store, config, DateTime.Now, out var error)!.Thumbprint);
        Assert.Null(error);

        // A configured thumbprint, as copied from the certificate dialog, selects that certificate.
        config.ClientCertificateThumbprint = "\u200e" + string.Join(" ", older.Thumbprint.ToLowerInvariant().Chunk(2).Select(c => new string(c)));
        Assert.Equal(older.Thumbprint, MqttClientCertificate.Select(store, config, DateTime.Now, out _)!.Thumbprint);
        config.ClientCertificateThumbprint = withoutKey.Thumbprint;
        Assert.Null(MqttClientCertificate.Select(store, config, DateTime.Now, out var keyless));
        Assert.Contains(withoutKey.Thumbprint, keyless);

        // Nothing issued by the trusted CA, or no CA to tell: no certificate, and the reason says why.
        Assert.Null(MqttClientCertificate.Select(new[] { iis, configurationManager },
            new AgentConfig { AuthType = "UserCert", TrustedCaCertificatesPem = heimdallCa.ExportCertificatePem() }, DateTime.Now, out var foreign));
        Assert.NotNull(foreign);
        Assert.Null(MqttClientCertificate.Select(store, new AgentConfig { AuthType = "UserCert" }, DateTime.Now, out var noCa));
        Assert.Contains("TrustedCaCertificatesPem", noCa);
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
