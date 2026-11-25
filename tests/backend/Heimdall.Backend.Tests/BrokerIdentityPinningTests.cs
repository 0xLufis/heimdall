using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Infrastructure;
using Heimdall.Backend.Api.Services.Pki;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Entities;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using MQTTnet.Server;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Review finding sweep-08: with MQTT TLS on, an agent accepted as its broker any certificate for the broker's host name
/// from any CA of its trust bundle, and any tenant IT administrator could get the Heimdall CA to issue one. The agent now
/// requires a broker certificate the Heimdall CA issued (or an explicit pin), and the backend issues a tenant's computer
/// certificates only for its own client PCs, never for the platform's host names.
/// </summary>
public class BrokerIdentityPinningTests
{
    private const string BrokerHost = "localhost";
    private const string ServerAuth = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuth = "1.3.6.1.5.5.7.3.2";

    private static readonly Lazy<(X509Certificate2 Heimdall, X509Certificate2 Ad)> Cas = new(() =>
        (PkiTrustAndMappingTests.MakeCa("CN=Heimdall Project Industrial Root CA"), PkiTrustAndMappingTests.MakeCa("CN=Factory AD Issuing CA")));

    private static string MarkedBundle => TrustBundle.Format(new[]
    {
        new TrustedCa(Cas.Value.Heimdall, TrustSources.HeimdallSelfSigned),
        new TrustedCa(Cas.Value.Ad, TrustSources.ActiveDirectory)
    });

    private static string PlainBundle => Cas.Value.Heimdall.ExportCertificatePem() + "\n" + Cas.Value.Ad.ExportCertificatePem() + "\n";

    private static X509Certificate2 Leaf(X509Certificate2 issuer, string host = BrokerHost, string usage = ServerAuth)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + host, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(usage) }, false));
        using var cert = request.Create(issuer, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddDays(30), RandomNumberGenerator.GetBytes(8));
        using var withKey = cert.CopyWithPrivateKey(key);
        return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pfx), null);
    }

    // What SslStream reports for a certificate the operating system does not trust but whose name matches.
    private const SslPolicyErrors Untrusted = SslPolicyErrors.RemoteCertificateChainErrors;

    [Fact]
    public void WithTheMarkedBundle_OnlyAServerCertificateTheHeimdallCaIssued_IsTheBroker()
    {
        var trust = MqttBrokerTrust.For(new AgentConfig { TrustedCaCertificatesPem = MarkedBundle });
        Assert.Equal(BrokerTrustMode.HeimdallCa, trust.Mode);
        Assert.Null(trust.Warning);

        using var heimdallIssued = Leaf(Cas.Value.Heimdall);
        using var adIssued = Leaf(Cas.Value.Ad);
        using var userCertificate = Leaf(Cas.Value.Heimdall, usage: ClientAuth);
        Assert.True(trust.Validate(heimdallIssued, null, Untrusted));
        Assert.False(trust.Validate(adIssued, null, Untrusted));            // any other CA of the bundle
        Assert.False(trust.Validate(userCertificate, null, Untrusted));     // a Heimdall certificate without server authentication
        Assert.False(trust.Validate(heimdallIssued, null, Untrusted | SslPolicyErrors.RemoteCertificateNameMismatch));
        Assert.False(trust.Validate(null, null, SslPolicyErrors.None));
    }

    [Fact]
    public void APin_ReplacesTheHeimdallCheck_AndABundleWithoutMarks_KeepsTheOldCheckWithAWarning()
    {
        using var heimdallIssued = Leaf(Cas.Value.Heimdall);
        using var adIssued = Leaf(Cas.Value.Ad);

        var pinned = MqttBrokerTrust.For(new AgentConfig { TrustedCaCertificatesPem = MarkedBundle, MqttTrustedBrokerCertificatesPem = Cas.Value.Ad.ExportCertificatePem() });
        Assert.Equal(BrokerTrustMode.Pinned, pinned.Mode);
        Assert.True(pinned.Validate(adIssued, null, Untrusted));
        Assert.False(pinned.Validate(heimdallIssued, null, Untrusted));

        // Before the backend's current bundle is pushed: the connection the push travels on stays up, and it is logged.
        var unpinned = MqttBrokerTrust.For(new AgentConfig { TrustedCaCertificatesPem = PlainBundle });
        Assert.Equal(BrokerTrustMode.UnpinnedBundle, unpinned.Mode);
        Assert.Contains("push the backend's trust bundle", unpinned.Warning);
        Assert.True(unpinned.Validate(adIssued, null, Untrusted));

        var system = MqttBrokerTrust.For(new AgentConfig());
        Assert.Equal(BrokerTrustMode.OperatingSystem, system.Mode);
        Assert.False(system.Validate(heimdallIssued, null, Untrusted));
        Assert.True(system.Validate(heimdallIssued, null, SslPolicyErrors.None));
    }

    [Fact]
    public async Task TheAgent_ConnectsOverTls_OnlyToTheBrokerWithTheHeimdallIssuedCertificate()
    {
        foreach (var (issuer, expected) in new[] { (Cas.Value.Heimdall, true), (Cas.Value.Ad, false) })
        {
            using var brokerCertificate = Leaf(issuer);
            int port = FreeTcpPort();
            var factory = new MqttServerFactory();
            using var broker = factory.CreateMqttServer(factory.CreateServerOptionsBuilder()
                .WithEncryptedEndpoint().WithEncryptedEndpointBoundIPAddress(IPAddress.Loopback).WithEncryptedEndpointPort(port)
                .WithEncryptionCertificate(brokerCertificate).Build());
            await broker.StartAsync();
            try
            {
                var environment = new Dictionary<string, string?> { ["MQTT_BROKER_HOST"] = BrokerHost, ["MQTT_BROKER_PORT"] = port.ToString(), ["MQTT_USE_TLS"] = "true" };
                var config = new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig { AuthType = "NoAuth", TrustedCaCertificatesPem = MarkedBundle });
                await using var client = new MqttAgentClient(NullLogger<MqttAgentClient>.Instance, config, environment: name => environment.TryGetValue(name, out var value) ? value : null);
                Assert.Equal(expected, await client.EnsureConnectedAsync());
            }
            finally
            {
                await broker.StopAsync();
            }
        }
    }

    private static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    // ---------------------------------------------------------------- backend issuance

    private static async Task<(PkiService Pki, PkiTrustAndMappingTests.Factory Db, ClientPc Own, ClientPc Foreign)> Pki(Dictionary<string, string?>? settings = null)
    {
        var db = new PkiTrustAndMappingTests.Factory();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings ?? new Dictionary<string, string?>
        {
            [PkiService.PlatformHostnamesConfigKey] = "mqtt.plant.example, heimdall.plant.example.",
        }).Build();
        var pki = new PkiService(db, NullLogger<PkiService>.Instance, configuration);
        var own = new ClientPc { Id = Guid.NewGuid(), Name = "IPC-A1", Hostname = "IPC-A1", MachineIdentifier = "hw-a1", OrganizationId = "org-a", MacAddress = "02:00:00:00:00:A1" };
        var foreign = new ClientPc { Id = Guid.NewGuid(), Name = "IPC-B1", Hostname = "IPC-B1", MachineIdentifier = "hw-b1", OrganizationId = "org-b", MacAddress = "02:00:00:00:00:B1" };
        var squatter = new ClientPc { Id = Guid.NewGuid(), Name = "mqtt", Hostname = "mqtt.plant.example", MachineIdentifier = "hw-a2", OrganizationId = "org-a", MacAddress = "02:00:00:00:00:A2" };
        await using (var ctx = db.CreateDbContext())
        {
            ctx.ClientPcs.AddRange(own, foreign, squatter);
            await ctx.SaveChangesAsync();
        }
        return (pki, db, own, foreign);
    }

    private static IssueCertificateRequest Computer(string? hostname = null, string? machineIdentifier = null, Guid? clientPcId = null, string? commonName = null) =>
        new() { Kind = "computer", Hostname = hostname, MachineIdentifier = machineIdentifier, ClientPcId = clientPcId, CommonName = commonName };

    [Fact]
    public async Task ATenantsComputerCertificate_NamesOneOfItsOwnClientPcs()
    {
        var (pki, _, own, foreign) = await Pki();

        Assert.NotNull(await pki.IssueAsync(Computer("IPC-A1"), "it@org-a", "org-a"));
        Assert.NotNull(await pki.IssueAsync(Computer("ipc-a1.plant-a.local", "hw-a1"), "it@org-a", "org-a"));
        Assert.NotNull(await pki.IssueAsync(Computer(machineIdentifier: "HW-A1", clientPcId: own.Id), "it@org-a", "org-a"));

        foreach (var refused in new[]
        {
            Computer("IPC-B1"),                                  // another organisation's host name
            Computer(machineIdentifier: "hw-b1"),                 // another organisation's machine identifier
            Computer("IPC-A1", clientPcId: foreign.Id),           // another organisation's client PC
            Computer("IPC-A1", "hw-b1"),                          // a name and an identifier of different PCs
            Computer("heimdall.corp.example"),                    // nobody's
            Computer(machineIdentifier: "hw-a1", commonName: "heimdall.corp.example"),   // a common name a TLS client could match
        })
        {
            await Assert.ThrowsAsync<ArgumentException>(() => pki.IssueAsync(refused, "it@org-a", "org-a"));
        }
    }

    [Fact]
    public async Task ThePlatformsHostNames_AreReservedForPlatformAdministrators()
    {
        var (pki, _, _, _) = await Pki();

        // org-a registered a client PC under the broker's host name: still no certificate for it.
        var refused = await Assert.ThrowsAsync<ArgumentException>(() => pki.IssueAsync(Computer("mqtt.plant.example", "hw-a2"), "it@org-a", "org-a"));
        Assert.Contains("platform", refused.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => pki.IssueAsync(Computer("MQTT.plant.example."), "it@org-a", "org-a"));
        await Assert.ThrowsAsync<ArgumentException>(() => pki.IssueAsync(Computer(machineIdentifier: "hw-a2", commonName: "heimdall.plant.example"), "it@org-a", "org-a"));

        // A platform administrator issues the broker's certificate.
        var broker = await pki.IssueAsync(Computer("mqtt.plant.example"), "admin@platform");
        Assert.Contains("mqtt.plant.example", CertificateIdentity.FromCertificate(X509Certificate2.CreateFromPem(broker.CertificatePem)).DnsNames);

        Assert.Equal(new[] { "mqtt.plant.example", "heimdall.plant.example", "pki.plant.example", "broker.plant.example" },
            PkiService.PlatformHostnames(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [PkiService.PlatformHostnamesConfigKey] = "mqtt.plant.example;heimdall.plant.example",
                [PkiService.PublicUrlConfigKey] = "https://PKI.plant.example:8443/heimdall",
                ["MQTT_BROKER_HOST"] = "127.0.0.1",
                ["Mqtt:BrokerHost"] = "broker.plant.example"
            }).Build()));
    }
}
