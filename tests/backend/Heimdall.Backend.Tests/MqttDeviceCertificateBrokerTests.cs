using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Infrastructure;
using Heimdall.Agent.Daemon.Infrastructure.Identity;
using Heimdall.Backend.Api.Controllers.V1;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services.Mqtt;
using Heimdall.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Heimdall.Backend.Api.Services.Pki;
using Heimdall.Contracts.Mqtt;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Protocol;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The embedded broker with its TLS listener and real MQTT clients (security review r10 C-1): a device certificate of the
/// Heimdall CA admits exactly its device, the user name cannot name another one, the TLS port needs a certificate, a device
/// that once used its certificate is refused with the shared key, and <c>CertificateOnly</c> closes the plain port to agents.
/// Ephemeral ports; the test CA lives in an in-memory database.
/// </summary>
public class MqttDeviceCertificateBrokerTests
{
    private const string AgentKey = "device-cert-test-agent-key";

    private static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    private sealed class Fixture : IAsyncDisposable
    {
        public required MqttBrokerService Broker { get; init; }
        public required PkiService Pki { get; init; }
        public required IDbContextFactory<AppDbContext> Db { get; init; }
        public required MqttDeviceAuthenticator Authenticator { get; init; }
        public required ServiceProvider Services { get; init; }
        public MqttDeviceCertificateRenewalService? Renewal { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Broker.DisposeAsync();
            Authenticator.Dispose();
            await Services.DisposeAsync();
        }
    }

    private static async Task<Fixture> StartAsync(MqttDeviceAuthenticationMode mode = MqttDeviceAuthenticationMode.CertificateOrSharedKey,
        IDbContextFactory<AppDbContext>? database = null, string environment = "Production", TimeProvider? clock = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HEIMDALL_AGENT_KEY"] = AgentKey,
            ["MQTT_TLS_HOSTNAMES"] = "localhost",
            ["MQTT_DEVICE_AUTHENTICATION"] = mode.ToString(),
        }).Build();
        var db = database ?? new PkiTrustAndMappingTests.Factory();
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<AppDbContext>>(db);
        services.AddScoped(_ => new PkiService(db, NullLogger<PkiService>.Instance, configuration));
        services.AddSingleton<ICommandSigner>(_ => new CommandSigner(privateKeyPem: null, allowTemporaryKey: true));
        var provider = services.BuildServiceProvider();
        var pki = new PkiService(db, NullLogger<PkiService>.Instance, configuration);
        await pki.EnsureHeimdallCaAsync("test");

        var options = Options.Create(new MqttOptions { EmbeddedBrokerEnabled = true, EmbeddedBrokerPort = FreeTcpPort(), TlsPort = FreeTcpPort() });
        var authenticator = new MqttDeviceAuthenticator(provider.GetRequiredService<IServiceScopeFactory>(), options, configuration, NullLogger<MqttDeviceAuthenticator>.Instance);
        var renewal = new MqttDeviceCertificateRenewalService(provider.GetRequiredService<IServiceScopeFactory>(), authenticator,
            NullLogger<MqttDeviceCertificateRenewalService>.Instance, clock);
        var broker = new MqttBrokerService(NullLogger<MqttBrokerService>.Instance, options, configuration,
            new HostingEnvironment { EnvironmentName = environment }, authenticator, renewal);
        await broker.StartAsync();
        Assert.True(broker.IsRunning);
        Assert.True(broker.TlsPort > 0);
        return new Fixture { Broker = broker, Pki = pki, Db = db, Authenticator = authenticator, Services = provider, Renewal = renewal };
    }

    private static async Task<ClientPc> AddPcAsync(Fixture fixture, string machineIdentifier, string? organizationId = null)
    {
        await using var db = fixture.Db.CreateDbContext();
        var pc = new ClientPc
        {
            Id = Guid.NewGuid(),
            Name = machineIdentifier,
            Hostname = "ipc-" + machineIdentifier.ToLowerInvariant(),
            MachineIdentifier = machineIdentifier,
            MacAddress = "00:00:00:00:" + RandomNumberGenerator.GetHexString(2) + ":01",
            OrganizationId = organizationId
        };
        db.ClientPcs.Add(pc);
        await db.SaveChangesAsync();
        return pc;
    }

    /// <summary>A device certificate as the PKI issues it (key generated by the PKI, returned once as PKCS#12).</summary>
    private static async Task<X509Certificate2> IssueAsync(Fixture fixture, string machineIdentifier, string? organizationId = null, Guid? clientPcId = null)
    {
        var issued = await fixture.Pki.IssueAsync(new IssueCertificateRequest { Kind = "computer", MachineIdentifier = machineIdentifier, ClientPcId = clientPcId },
            "test", organizationId);
        return X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(issued.Pkcs12Base64!), issued.Pkcs12Password);
    }

    private static async Task<(IMqttClient Client, MqttClientConnectResultCode Result)> ConnectAsync(
        Fixture fixture, string? user, string? password, X509Certificate2? certificate = null, bool tls = false)
    {
        var client = new MqttClientFactory().CreateMqttClient();
        var builder = new MqttClientFactory().CreateClientOptionsBuilder()
            .WithTcpServer("localhost", tls ? fixture.Broker.TlsPort : fixture.Broker.Port)
            .WithClientId($"cert_{Guid.NewGuid():N}")
            .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500)
            .WithTimeout(TimeSpan.FromSeconds(5));
        if (user != null) builder.WithCredentials(user, password);
        if (tls)
        {
            builder.WithTlsOptions(o =>
            {
                o.UseTls();
                o.WithTargetHost("localhost");
                // The agent checks the broker against the Heimdall CA (MqttBrokerTrust, tested on its own); here only the client side matters.
                o.WithCertificateValidationHandler(_ => true);
                if (certificate != null) o.WithClientCertificates(new X509Certificate2Collection(certificate));
            });
        }
        try
        {
            var result = await client.ConnectAsync(builder.Build());
            return (client, result.ResultCode);
        }
        catch (MQTTnet.Adapter.MqttConnectingFailedException ex)
        {
            var code = Enum.GetValues<MqttClientConnectResultCode>()
                .Where(c => ex.Message.Contains($"({c})", StringComparison.Ordinal))
                .DefaultIfEmpty(MqttClientConnectResultCode.UnspecifiedError).First();
            return (client, code);
        }
        catch (Exception)
        {
            // TLS refused (handshake failed, connection closed).
            return (client, MqttClientConnectResultCode.UnspecifiedError);
        }
    }

    private static async Task<(IMqttClient Client, ConcurrentQueue<string> Topics)> BackendSubscriberAsync(Fixture fixture)
    {
        var (client, result) = await ConnectAsync(fixture, MqttUserNames.BackendUserName, fixture.Broker.InternalClientPassword);
        Assert.Equal(MqttClientConnectResultCode.Success, result);
        var topics = new ConcurrentQueue<string>();
        client.ApplicationMessageReceivedAsync += e =>
        {
            topics.Enqueue(e.ApplicationMessage.Topic);
            return Task.CompletedTask;
        };
        await client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder().WithTopicFilter(MqttTopics.AllDevicesWildcard, MqttQualityOfServiceLevel.AtLeastOnce).Build());
        return (client, topics);
    }

    private static async Task<bool> EventuallyAsync(Func<bool> condition, int timeoutMs = 3000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            if (condition()) return true;
            await Task.Delay(25);
        }
        return condition();
    }

    private static Task PublishAsync(IMqttClient client, string topic) =>
        client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(topic).WithPayload([1]).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());

    [Fact]
    public async Task ValidCertificate_IsAdmitted_AndLimitedToItsOwnDevice()
    {
        await using var fixture = await StartAsync();
        await AddPcAsync(fixture, "HW-A");
        using var certificate = await IssueAsync(fixture, "HW-A");
        var (backend, received) = await BackendSubscriberAsync(fixture);
        using var _ = backend;

        // No user name at all: the identity comes from the certificate.
        var (agent, result) = await ConnectAsync(fixture, null, null, certificate, tls: true);
        using var __ = agent;
        Assert.Equal(MqttClientConnectResultCode.Success, result);

        var subscriptions = await agent.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(MqttTopics.Commands("HW-B")).WithTopicFilter(MqttTopics.CommandsWildcard).WithTopicFilter(MqttTopics.Commands("HW-A")).Build());
        Assert.Equal(new[] { MqttClientSubscribeResultCode.NotAuthorized, MqttClientSubscribeResultCode.NotAuthorized, MqttClientSubscribeResultCode.GrantedQoS0 },
            subscriptions.Items.Select(i => i.ResultCode));

        await PublishAsync(agent, MqttTopics.SystemInfo("HW-A"));
        Assert.True(await EventuallyAsync(() => received.Contains(MqttTopics.SystemInfo("HW-A"))));

        try { await PublishAsync(agent, MqttTopics.SystemInfo("HW-B")); }
        catch (Exception) { /* closed before the acknowledgement */ }
        Assert.True(await EventuallyAsync(() => !agent.IsConnected));
        await Task.Delay(200);
        Assert.DoesNotContain(MqttTopics.SystemInfo("HW-B"), received);

        var status = fixture.Broker.DeviceAuthenticationStatus;
        Assert.True(status.TlsListening);
        Assert.Equal(MqttDeviceAuthenticationMode.CertificateOrSharedKey, status.Mode);
    }

    [Fact]
    public async Task CertificateOfDeviceA_CannotConnectAsDeviceB()
    {
        await using var fixture = await StartAsync();
        await AddPcAsync(fixture, "HW-A");
        await AddPcAsync(fixture, "HW-B");
        using var certificate = await IssueAsync(fixture, "HW-A");

        var (agent, result) = await ConnectAsync(fixture, MqttUserNames.AgentUserName("HW-B"), AgentKey, certificate, tls: true);
        using var _ = agent;
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, result);

        var (own, ownResult) = await ConnectAsync(fixture, MqttUserNames.AgentUserName("HW-A"), null, certificate, tls: true);
        using var __ = own;
        Assert.Equal(MqttClientConnectResultCode.Success, ownResult);
    }

    [Fact]
    public async Task TlsPort_WithoutACertificate_OrWithTheSharedKeyOnly_IsRefused()
    {
        await using var fixture = await StartAsync();
        var (agent, result) = await ConnectAsync(fixture, MqttUserNames.AgentUserName("HW-A"), AgentKey, certificate: null, tls: true);
        using var _ = agent;
        Assert.NotEqual(MqttClientConnectResultCode.Success, result);
        Assert.False(agent.IsConnected);
        Assert.True(await EventuallyAsync(() => fixture.Broker.DeviceAuthenticationStatus.FailedTlsHandshakes > 0));
    }

    [Fact]
    public async Task UntrustedOrExpiredCertificate_IsRefused()
    {
        await using var fixture = await StartAsync();
        await AddPcAsync(fixture, "HW-A");

        using var foreignCa = PkiTrustAndMappingTests.MakeCa("CN=Somebody Else CA");
        using var foreign = DeviceLeaf(foreignCa, "HW-A", DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
        var (a, untrusted) = await ConnectAsync(fixture, null, null, foreign, tls: true);
        using var _ = a;
        Assert.NotEqual(MqttClientConnectResultCode.Success, untrusted);

        await using (var db = fixture.Db.CreateDbContext())
        {
            var caRow = await db.TrustedCaCertificates.FirstAsync(c => c.Status == "Active");
            using var heimdallCa = X509Certificate2.CreateFromPem(caRow.RawPem!, caRow.PrivateKeyPem!);
            using var expired = DeviceLeaf(heimdallCa, "HW-A", DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddMinutes(-1));
            var (b, result) = await ConnectAsync(fixture, null, null, expired, tls: true);
            using var __ = b;
            Assert.NotEqual(MqttClientConnectResultCode.Success, result);
        }
    }

    [Fact]
    public async Task RevokedCertificate_IsRefusedAtConnect()
    {
        await using var fixture = await StartAsync();
        await AddPcAsync(fixture, "HW-A");
        using var certificate = await IssueAsync(fixture, "HW-A");
        await using (var db = fixture.Db.CreateDbContext())
        {
            var record = await db.ClientCertificates.FirstAsync(c => c.Thumbprint == certificate.Thumbprint);
            record.Status = "Revoked";
            await db.SaveChangesAsync();
        }

        var (agent, result) = await ConnectAsync(fixture, null, null, certificate, tls: true);
        using var _ = agent;
        Assert.Equal(MqttClientConnectResultCode.NotAuthorized, result);
    }

    [Fact]
    public async Task SharedKey_IsRefused_ForADeviceThatConnectedWithItsCertificate_AndItsOpenSharedKeySessionIsClosed()
    {
        await using var fixture = await StartAsync();
        await AddPcAsync(fixture, "HW-A");
        using var certificate = await IssueAsync(fixture, "HW-A");

        // Before the certificate: the shared key still admits the device (migration mode).
        var (before, beforeResult) = await ConnectAsync(fixture, MqttUserNames.AgentUserName("HW-A"), AgentKey);
        using var _ = before;
        Assert.Equal(MqttClientConnectResultCode.Success, beforeResult);
        Assert.Equal(1, fixture.Broker.DeviceAuthenticationStatus.SharedKeySessions);

        var (agent, result) = await ConnectAsync(fixture, null, null, certificate, tls: true);
        using var __ = agent;
        Assert.Equal(MqttClientConnectResultCode.Success, result);
        Assert.True(await EventuallyAsync(() => !before.IsConnected));

        var (after, afterResult) = await ConnectAsync(fixture, MqttUserNames.AgentUserName("HW-A"), AgentKey);
        using var ___ = after;
        Assert.Equal(MqttClientConnectResultCode.NotAuthorized, afterResult);

        // Other devices keep the shared key; the pin is persisted.
        var (other, otherResult) = await ConnectAsync(fixture, MqttUserNames.AgentUserName("HW-C"), AgentKey);
        using var ____ = other;
        Assert.Equal(MqttClientConnectResultCode.Success, otherResult);
        await using var db = fixture.Db.CreateDbContext();
        Assert.True(await db.MqttDevicePins.AnyAsync(p => p.MachineIdentifier == "HW-A" && p.CertificateThumbprint == certificate.Thumbprint));
        Assert.Equal(new MqttDevicePinCounts(1, 0, 30), await fixture.Authenticator.CountAsync());
    }

    [Fact]
    public async Task CertificateOnly_RefusesTheSharedKey_ButKeepsTheBackendClientAndCertificates()
    {
        await using var fixture = await StartAsync(MqttDeviceAuthenticationMode.CertificateOnly);
        await AddPcAsync(fixture, "HW-A");
        using var certificate = await IssueAsync(fixture, "HW-A");

        var (agent, result) = await ConnectAsync(fixture, MqttUserNames.AgentUserName("HW-B"), AgentKey);
        using var _ = agent;
        Assert.Equal(MqttClientConnectResultCode.NotAuthorized, result);

        var (backend, __) = await BackendSubscriberAsync(fixture);
        using var ___ = backend;
        Assert.True(backend.IsConnected);

        var (device, deviceResult) = await ConnectAsync(fixture, null, null, certificate, tls: true);
        using var ____ = device;
        Assert.Equal(MqttClientConnectResultCode.Success, deviceResult);

        // The plain port listens on loopback only: from the network it is closed, not just refusing agents.
        Assert.Equal(IPAddress.Loopback, fixture.Broker.PlainListenerAddress);
        var external = System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
            .SelectMany(n => n.GetIPProperties().UnicastAddresses).Select(a => a.Address)
            .FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a));
        if (external != null)
        {
            using var probe = new TcpClient();
            await Assert.ThrowsAnyAsync<SocketException>(() => probe.ConnectAsync(external, fixture.Broker.Port));
        }
    }

    [Fact]
    public async Task CertificateOrSharedKey_KeepsThePlainPortOnEveryInterface()
    {
        await using var fixture = await StartAsync();
        Assert.NotNull(fixture.Broker.PlainListenerAddress);
        Assert.False(IPAddress.IsLoopback(fixture.Broker.PlainListenerAddress!));
    }

    [Fact]
    public async Task TenantCertificate_IsRefused_OnceTheDeviceIsNotTheTenantsClientPc()
    {
        await using var fixture = await StartAsync();
        var pc = await AddPcAsync(fixture, "HW-T", "org-a");
        using var certificate = await IssueAsync(fixture, "HW-T", "org-a", pc.Id);
        Assert.True((await fixture.Authenticator.CheckCertificateAsync(certificate)).Valid);

        await using (var db = fixture.Db.CreateDbContext())
        {
            var row = await db.ClientPcs.FirstAsync(p => p.Id == pc.Id);
            row.OrganizationId = "org-b";
            await db.SaveChangesAsync();
        }
        var check = await fixture.Authenticator.CheckCertificateAsync(certificate);
        Assert.False(check.Valid);
        Assert.Contains("organisation", check.Reason, StringComparison.Ordinal);

        var (agent, result) = await ConnectAsync(fixture, null, null, certificate, tls: true);
        using var _ = agent;
        Assert.Equal(MqttClientConnectResultCode.NotAuthorized, result);
    }

    [Fact]
    public async Task TenantCertificate_DoesNotReachADeviceWhoseIdentifierDiffersOnlyInCase()
    {
        await using var fixture = await StartAsync();
        var own = await AddPcAsync(fixture, "hw-case", "org-a");
        await AddPcAsync(fixture, "HW-CASE", "org-b");
        // The tenant check compares identifiers case-insensitively; a platform administrator could also have issued it.
        using var certificate = await IssueAsync(fixture, "HW-CASE", "org-a");
        var check = await fixture.Authenticator.CheckCertificateAsync(certificate);
        Assert.False(check.Valid);
        _ = own;
    }

    [Fact]
    public async Task HostNameCertificate_OfATenant_IsNoMqttIdentity()
    {
        await using var fixture = await StartAsync();
        await AddPcAsync(fixture, "HW-H", "org-a");
        var issued = await fixture.Pki.IssueAsync(new IssueCertificateRequest { Kind = "computer", Hostname = "ipc-hw-h" }, "test", "org-a");
        using var certificate = X509CertificateLoader.LoadPkcs12(Convert.FromBase64String(issued.Pkcs12Base64!), issued.Pkcs12Password);
        var check = await fixture.Authenticator.CheckCertificateAsync(certificate);
        Assert.False(check.Valid);
        var (agent, result) = await ConnectAsync(fixture, MqttUserNames.AgentUserName("HW-H"), null, certificate, tls: true);
        using var _ = agent;
        Assert.NotEqual(MqttClientConnectResultCode.Success, result);
    }

    private sealed class FixedIdentity(string id) : IMachineIdentity
    {
        public string MachineIdentifier => id;
        public string Source => "test";
        public string ResolveMacAddress(IEnumerable<NetworkAdapterInfo>? adapters = null) => string.Empty;
    }

    [Fact]
    public async Task Agent_FromSigningRequest_ToCertificateConnection_WithoutTheSharedKey()
    {
        // Development: the agent's development key stands in for the shared key before the certificate arrives.
        await using var fixture = await StartAsync(environment: "Development");
        var pc = await AddPcAsync(fixture, "HW-AGENT");
        string state = Path.Combine(Path.GetTempPath(), "heimdall_mqtt_device_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MqttDeviceCertificateStore(state, () => "HW-AGENT", NullLogger.Instance);
            var config = new ConfigurationService(NullLogger<ConfigurationService>.Instance,
                new AgentConfig { AuthType = "NoAuth", TrustedCaCertificatesPem = await fixture.Pki.GetTrustBundlePemAsync() });
            var environment = new Dictionary<string, string?>
            {
                ["MQTT_BROKER_HOST"] = "localhost",
                ["MQTT_BROKER_PORT"] = fixture.Broker.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ["MQTT_TLS_PORT"] = fixture.Broker.TlsPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
            };
            await using var agent = new MqttAgentClient(NullLogger<MqttAgentClient>.Instance, config, environment: k => environment.GetValueOrDefault(k),
                identity: new FixedIdentity("HW-AGENT"), deviceCertificates: store);

            // No certificate yet: the agent prepares its request and connects with the shared key.
            Assert.True(await agent.EnsureConnectedAsync());
            Assert.False(agent.ConnectedWithCertificate);
            Assert.True(File.Exists(store.RequestPath));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(store.KeyPath));

            // An administrator issues it from the request; the backend queues it for the agent as a signed configuration update.
            using var signer = new CommandSigner(privateKeyPem: null, allowTemporaryKey: true);
            var http = new DefaultHttpContext { User = TestSupport.Caller(null, "u-admin", HeimdallRoles.SystemAdmin) };
            http.Items[TenantScopeMiddleware.ScopeItemKey] = TenantScopeMiddleware.UnscopedCacheScope;
            var controller = new CertificateManagementController(fixture.Db, NullLogger<CertificateManagementController>.Instance, fixture.Pki, signer: signer)
            { ControllerContext = new ControllerContext { HttpContext = http } };
            var answer = Assert.IsType<MqttDeviceCertificateResponse>(Assert.IsType<OkObjectResult>(await controller.IssueMqttDeviceCertificate(
                new MqttDeviceCertificateRequest { ClientPcId = pc.Id, CsrPem = await File.ReadAllTextAsync(store.RequestPath) })).Value);
            Assert.True(answer.CommandQueued);
            using (var key = RSA.Create())
            {
                key.ImportFromPem(await File.ReadAllTextAsync(store.KeyPath));
                Assert.Equal(MqttDeviceCertificateStore.Fingerprint(key), answer.PublicKeySha256);
            }

            QueuedAgentCommand command;
            await using (var db = fixture.Db.CreateDbContext())
            {
                command = await db.QueuedAgentCommands.SingleAsync(c => c.ClientPcId == pc.Id);
                var audit = await db.AuditLogs.SingleAsync(a => a.Action == MqttDeviceCertificateIssuance.IssuedAuditAction && a.EntityId == pc.Id.ToString());
                Assert.Contains(answer.PublicKeySha256, audit.NewValuesJson, StringComparison.Ordinal);
            }
            Assert.Equal("SET_MASTER_POLICY", command.Type);
            Assert.Equal("HW-AGENT", command.TargetMachineIdentifier);
            Assert.True(config.ApplyAuthenticatedConfigUpdate(command.Payload, out var problem), problem);

            // The next publish switches to the certificate on the TLS listener, without a restart and without the shared key.
            Assert.True(await agent.PublishRawAsync(MqttTopics.SystemInfo("HW-AGENT"), [1]));
            Assert.True(agent.ConnectedWithCertificate);
            Assert.True(fixture.Authenticator.IsPinnedCached("HW-AGENT"));
        }
        finally
        {
            if (Directory.Exists(state)) Directory.Delete(state, recursive: true);
        }
    }

    private sealed class DebugLog<T> : Microsoft.Extensions.Logging.ILogger<T>
    {
        public ConcurrentQueue<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Lines.Enqueue($"{logLevel}: {formatter(state, exception)} {exception}");
    }

    private sealed class RenewingAgent : IAsyncDisposable
    {
        public required MqttAgentClient Client { get; init; }
        public required MqttDeviceCertificateStore Store { get; init; }
        public required ConfigurationService Config { get; init; }
        public required ManualClock Clock { get; init; }
        public required string State { get; init; }
        public required string FirstThumbprint { get; init; }

        public async ValueTask DisposeAsync()
        {
            await Client.DisposeAsync();
            if (Directory.Exists(State)) Directory.Delete(State, recursive: true);
        }
    }

    /// <summary>An agent with an enrolled device certificate (key from its own store), connected on the TLS listener.</summary>
    private static async Task<RenewingAgent> EnrolledAgentAsync(Fixture fixture, string machineIdentifier, Guid clientPcId)
    {
        string state = Path.Combine(Path.GetTempPath(), "heimdall_mqtt_renew_" + Guid.NewGuid().ToString("N"));
        var log = new DebugLog<MqttAgentClient>();
        var store = new MqttDeviceCertificateStore(state, () => machineIdentifier, log);
        var issued = await fixture.Pki.IssueAsync(new IssueCertificateRequest { Kind = "computer", MachineIdentifier = machineIdentifier, ClientPcId = clientPcId, CsrPem = store.EnsureRequest() }, "test");
        var config = new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig
        {
            AuthType = "NoAuth",
            TrustedCaCertificatesPem = await fixture.Pki.GetTrustBundlePemAsync(),
            MqttClientCertificatePem = issued.CertificatePem.TrimEnd() + "\n" + issued.IssuerPem
        });
        var environment = new Dictionary<string, string?>
        {
            ["MQTT_BROKER_HOST"] = "localhost",
            ["MQTT_BROKER_PORT"] = fixture.Broker.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["MQTT_TLS_PORT"] = fixture.Broker.TlsPort.ToString(System.Globalization.CultureInfo.InvariantCulture),
        };
        using var leaf = X509Certificate2.CreateFromPem(issued.CertificatePem);
        // Two days before expiry: inside the renewal window.
        var clock = new ManualClock(new DateTimeOffset(leaf.NotAfter.ToUniversalTime()).AddDays(-2));
        var client = new MqttAgentClient(log, config, environment: k => environment.GetValueOrDefault(k),
            identity: new FixedIdentity(machineIdentifier), deviceCertificates: store, clock: clock);
        Assert.True(await client.PublishRawAsync(MqttTopics.SystemInfo(machineIdentifier), [1]), string.Join("\n", log.Lines));
        Assert.True(client.ConnectedWithCertificate);
        return new RenewingAgent { Client = client, Store = store, Config = config, Clock = clock, State = state, FirstThumbprint = leaf.Thumbprint };
    }

    private static async Task<QueuedAgentCommand> RenewalCommandAsync(Fixture fixture, Guid clientPcId)
    {
        QueuedAgentCommand? command = null;
        Assert.True(await EventuallyAsync(() =>
        {
            using var db = fixture.Db.CreateDbContext();
            command = db.QueuedAgentCommands.FirstOrDefault(c => c.ClientPcId == clientPcId);
            return command != null;
        }, 10_000));
        return command!;
    }

    private static string PublicKeyOf(string keyPath)
    {
        using var key = RSA.Create();
        key.ImportFromPem(File.ReadAllText(keyPath));
        return Convert.ToHexString(key.ExportSubjectPublicKeyInfo());
    }

    [Fact]
    public async Task Agent_RenewsItsCertificate_WithAFreshKey_AndSwitchesToIt_KeepingTheOldKeyUntilTheNewConnectionWorked()
    {
        await using var fixture = await StartAsync();
        var pc = await AddPcAsync(fixture, "HW-AGENT-RENEW");
        await using var agent = await EnrolledAgentAsync(fixture, "HW-AGENT-RENEW", pc.Id);
        var oldKey = PublicKeyOf(agent.Store.KeyPath);

        // The next publish finds the certificate due and sends a request for a fresh key over the certificate session.
        Assert.True(await agent.Client.PublishRawAsync(MqttTopics.SystemInfo("HW-AGENT-RENEW"), [1]));
        var command = await RenewalCommandAsync(fixture, pc.Id);
        Assert.True(File.Exists(agent.Store.RenewalKeyPath));
        Assert.Equal(oldKey, PublicKeyOf(agent.Store.KeyPath));
        Assert.NotEqual(oldKey, PublicKeyOf(agent.Store.RenewalKeyPath));

        // The renewed certificate arrives as a signed configuration update; the next publish reconnects with it.
        Assert.True(agent.Config.ApplyAuthenticatedConfigUpdate(command.Payload, out var problem), problem);
        Assert.True(await agent.Client.PublishRawAsync(MqttTopics.SystemInfo("HW-AGENT-RENEW"), [1]));
        Assert.True(agent.Client.ConnectedWithCertificate);

        await using var db = fixture.Db.CreateDbContext();
        var pin = await db.MqttDevicePins.SingleAsync(p => p.MachineIdentifier == "HW-AGENT-RENEW");
        Assert.NotEqual(agent.FirstThumbprint, pin.CertificateThumbprint);
        // Only now the renewal key replaced the old key; the old certificate stays valid until it expires.
        Assert.False(File.Exists(agent.Store.RenewalKeyPath));
        var renewed = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(agent.Store.LastConnectedPath));
        using (renewed)
        {
            Assert.Equal(pin.CertificateThumbprint, renewed.Thumbprint);
            using var renewedKey = renewed.GetRSAPublicKey()!;
            Assert.Equal(Convert.ToHexString(renewedKey.ExportSubjectPublicKeyInfo()), PublicKeyOf(agent.Store.KeyPath));
        }
        Assert.Equal("Active", (await db.ClientCertificates.SingleAsync(c => c.Thumbprint == agent.FirstThumbprint)).Status);
    }

    [Fact]
    public async Task Agent_GoesOnWithThePreviousCertificate_WhenTheRenewedOneCannotConnect()
    {
        await using var fixture = await StartAsync();
        var pc = await AddPcAsync(fixture, "HW-AGENT-FALLBACK");
        await using var agent = await EnrolledAgentAsync(fixture, "HW-AGENT-FALLBACK", pc.Id);
        var oldKey = PublicKeyOf(agent.Store.KeyPath);

        Assert.True(await agent.Client.PublishRawAsync(MqttTopics.SystemInfo("HW-AGENT-FALLBACK"), [1]));
        var command = await RenewalCommandAsync(fixture, pc.Id);
        await using (var db = fixture.Db.CreateDbContext())
        {
            // The renewed certificate is revoked before the agent uses it.
            foreach (var row in await db.ClientCertificates.Where(c => c.ClientPcId == pc.Id && c.Thumbprint != agent.FirstThumbprint).ToListAsync()) row.Status = "Revoked";
            await db.SaveChangesAsync();
        }
        Assert.True(agent.Config.ApplyAuthenticatedConfigUpdate(command.Payload, out var problem), problem);

        // The switch to the renewed certificate is refused by the broker ...
        Assert.False(await agent.Client.PublishRawAsync(MqttTopics.SystemInfo("HW-AGENT-FALLBACK"), [1]));
        // ... and the next attempt goes on with the previous certificate and the old key.
        Assert.True(await agent.Client.PublishRawAsync(MqttTopics.SystemInfo("HW-AGENT-FALLBACK"), [1]));
        Assert.True(agent.Client.ConnectedWithCertificate);
        await using var check = fixture.Db.CreateDbContext();
        Assert.Equal(agent.FirstThumbprint, (await check.MqttDevicePins.SingleAsync(p => p.MachineIdentifier == "HW-AGENT-FALLBACK")).CertificateThumbprint);
        Assert.Equal(oldKey, PublicKeyOf(agent.Store.KeyPath));
        Assert.True(File.Exists(agent.Store.RenewalKeyPath));
    }

    [Fact]
    public void RenewalSchedule_OpensAThirdOfTheLifetimeBeforeExpiry_AtMost30Days_SpreadPerDevice()
    {
        var start = new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var year = MqttDeviceCertificateRenewalSchedule.DueAt(start, start.AddDays(365), "HW-1");
        Assert.InRange((start.AddDays(365) - year).TotalDays, 30, 33);
        var month = MqttDeviceCertificateRenewalSchedule.DueAt(start, start.AddDays(30), "HW-1");
        Assert.InRange((start.AddDays(30) - month).TotalDays, 10, 11);
        Assert.Equal(year, MqttDeviceCertificateRenewalSchedule.DueAt(start, start.AddDays(365), "HW-1"));
        Assert.NotEqual(year, MqttDeviceCertificateRenewalSchedule.DueAt(start, start.AddDays(365), "HW-2"));

        Assert.Equal(TimeSpan.FromMinutes(15), MqttDeviceCertificateRenewalSchedule.RetryDelay(1, jitter: 0.5));
        Assert.Equal(TimeSpan.FromMinutes(30), MqttDeviceCertificateRenewalSchedule.RetryDelay(2, jitter: 0.5));
        Assert.Equal(TimeSpan.FromHours(12), MqttDeviceCertificateRenewalSchedule.RetryDelay(40, jitter: 0.5));
        Assert.Equal(TimeSpan.FromMinutes(12), MqttDeviceCertificateRenewalSchedule.RetryDelay(1, jitter: 0));
    }

    [Fact]
    public async Task AgentStore_UsesACertificateCopiedByHand_WhenThePushedOneExpired()
    {
        await using var fixture = await StartAsync();
        string state = Path.Combine(Path.GetTempPath(), "heimdall_mqtt_device_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MqttDeviceCertificateStore(state, () => "HW-REENROL", NullLogger.Instance);
            var csr = store.EnsureRequest()!;
            string expiredPem;
            await using (var db = fixture.Db.CreateDbContext())
            {
                var caRow = await db.TrustedCaCertificates.FirstAsync(c => c.Status == "Active");
                using var ca = X509Certificate2.CreateFromPem(caRow.RawPem!, caRow.PrivateKeyPem!);
                var request = CertificateRequest.LoadSigningRequestPem(csr, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.UnsafeLoadCertificateExtensions);
                var expiredRequest = new CertificateRequest(new X500DistinguishedName("CN=HW-REENROL"), request.PublicKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                foreach (var extension in request.CertificateExtensions) expiredRequest.CertificateExtensions.Add(extension);
                using var expired = expiredRequest.Create(ca, new DateTimeOffset(ca.NotBefore.ToUniversalTime()), DateTimeOffset.UtcNow.AddMinutes(-1), RandomNumberGenerator.GetBytes(8));
                expiredPem = expired.ExportCertificatePem();
            }
            Assert.Null(store.TryLoad(expiredPem, DateTime.Now, out var problem));
            Assert.Contains("valid from", problem, StringComparison.Ordinal);

            // Re-enrolment: a new certificate for the same request, copied to device.crt, is used although the pushed one remains.
            var issued = await fixture.Pki.IssueAsync(new IssueCertificateRequest { Kind = "computer", MachineIdentifier = "HW-REENROL", CsrPem = csr }, "test");
            await File.WriteAllTextAsync(store.CertificatePath, issued.CertificatePem);
            using var loaded = store.TryLoad(expiredPem, DateTime.Now, out var none);
            Assert.NotNull(loaded);
            Assert.Null(none);
            Assert.Equal(issued.Record.Thumbprint, loaded!.Thumbprint);
        }
        finally
        {
            if (Directory.Exists(state)) Directory.Delete(state, recursive: true);
        }
    }

    [Fact]
    public async Task AgentStore_RefusesACertificateForAnotherKeyOrDevice()
    {
        await using var fixture = await StartAsync();
        await AddPcAsync(fixture, "HW-OTHER");
        string state = Path.Combine(Path.GetTempPath(), "heimdall_mqtt_device_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new MqttDeviceCertificateStore(state, () => "HW-SELF", NullLogger.Instance);
            Assert.NotNull(store.EnsureRequest());
            // Issued with a key generated by the PKI (not this host's): unusable here.
            using var foreignKey = await IssueAsync(fixture, "HW-OTHER");
            Assert.Null(store.TryLoad(foreignKey.ExportCertificatePem(), DateTime.Now, out var otherKey));
            Assert.Contains("another key", otherKey, StringComparison.Ordinal);

            // For this host's key but another device: unusable as well.
            var issued = await fixture.Pki.IssueAsync(new IssueCertificateRequest { Kind = "computer", MachineIdentifier = "HW-OTHER", CsrPem = await File.ReadAllTextAsync(store.RequestPath) }, "test");
            Assert.Null(store.TryLoad(issued.CertificatePem, DateTime.Now, out var otherDevice));
            Assert.Contains("HW-OTHER", otherDevice, StringComparison.Ordinal);
            Assert.Null(store.TryLoad(null, DateTime.Now, out var none));
            Assert.Null(none);
        }
        finally
        {
            if (Directory.Exists(state)) Directory.Delete(state, recursive: true);
        }
    }

    [Fact]
    public async Task Ingestion_AcceptsWhatTheRunningEmbeddedBrokerVouchesFor_WithoutTheSharedKey()
    {
        await using var fixture = await StartAsync();
        var factory = TestSupport.NewFactory("broker-attestation");
        await using var db = factory.CreateDbContext();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["HEIMDALL_AGENT_KEY"] = AgentKey }).Build();
        var production = new HostingEnvironment { EnvironmentName = "Production" };
        var ingestion = new Heimdall.Backend.Api.Services.TelemetryIngestionService(NullLogger<Heimdall.Backend.Api.Services.TelemetryIngestionService>.Instance,
            new Heimdall.Infrastructure.Repositories.ControllerRepository(db), factory, production, configuration, broker: fixture.Broker);

        Assert.True(ingestion.ValidateCallerAuthentication(fixture.Broker.InternalClientPassword));
        Assert.True(ingestion.ValidateCallerAuthentication(AgentKey));
        Assert.False(ingestion.ValidateCallerAuthentication(null));
        Assert.False(ingestion.ValidateCallerAuthentication("guess"));

        // A broker that does not run vouches for nothing.
        var stopped = new MqttBrokerService(NullLogger<MqttBrokerService>.Instance, Options.Create(new MqttOptions { EmbeddedBrokerEnabled = false }),
            configuration, production);
        var withoutBroker = new Heimdall.Backend.Api.Services.TelemetryIngestionService(NullLogger<Heimdall.Backend.Api.Services.TelemetryIngestionService>.Instance,
            new Heimdall.Infrastructure.Repositories.ControllerRepository(db), factory, production, configuration, broker: stopped);
        Assert.False(withoutBroker.ValidateCallerAuthentication(fixture.Broker.InternalClientPassword));
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static string RenewalRequest(string machineIdentifier, out RSA key)
    {
        key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + machineIdentifier, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        return request.CreateSigningRequestPem();
    }

    private static async Task<MqttClientPublishResult?> PublishRenewalAsync(IMqttClient client, string machineIdentifier, string payload)
    {
        try
        {
            return await client.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(MqttTopics.CertificateRenewal(machineIdentifier))
                .WithPayload(System.Text.Encoding.UTF8.GetBytes(payload)).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        }
        catch (Exception)
        {
            return null; // closed before the acknowledgement
        }
    }

    [Fact]
    public async Task Renewal_OverTheCertificateSession_IssuesForTheSameDeviceAndOrganisation_QueuesIt_AndIsNeverForwarded()
    {
        await using var fixture = await StartAsync();
        var pc = await AddPcAsync(fixture, "HW-RENEW", "org-a");
        using var certificate = await IssueAsync(fixture, "HW-RENEW", "org-a", pc.Id);
        var (backend, received) = await BackendSubscriberAsync(fixture);
        using var _ = backend;
        var (agent, result) = await ConnectAsync(fixture, null, null, certificate, tls: true);
        using var __ = agent;
        Assert.Equal(MqttClientConnectResultCode.Success, result);

        var csr = RenewalRequest("ignored-name", out var newKey);
        using (newKey)
        {
            var ack = await PublishRenewalAsync(agent, "HW-RENEW", csr);
            Assert.Equal(MqttClientPublishReasonCode.Success, ack?.ReasonCode);
            Assert.True(agent.IsConnected);

            await using var db = fixture.Db.CreateDbContext();
            var renewed = await db.ClientCertificates.SingleAsync(c => c.ClientPcId == pc.Id && c.Thumbprint != certificate.Thumbprint);
            Assert.Equal("org-a", renewed.OrganizationId);
            using var leaf = X509Certificate2.CreateFromPem(renewed.RawPem!);
            Assert.Equal("HW-RENEW", MqttDeviceCertificate.TryReadMachineIdentifier(leaf, out var _ignored));
            Assert.Equal(newKey.ExportSubjectPublicKeyInfo(), leaf.PublicKey.ExportSubjectPublicKeyInfo());
            // Same lifetime as the certificate it replaces (365 days by default).
            Assert.InRange((leaf.NotAfter - leaf.NotBefore).TotalDays, 364.9, 365.1);
            // The replaced certificate stays valid until it expires.
            Assert.Equal("Active", (await db.ClientCertificates.SingleAsync(c => c.Thumbprint == certificate.Thumbprint)).Status);

            var command = await db.QueuedAgentCommands.SingleAsync(c => c.ClientPcId == pc.Id);
            Assert.Equal("SET_MASTER_POLICY", command.Type);
            Assert.Equal("HW-RENEW", command.TargetMachineIdentifier);
            var delivered = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string>>(command.Payload)!;
            Assert.StartsWith(leaf.ExportCertificatePem().TrimEnd(), delivered[MqttDeviceCertificateIssuance.ConfigKey], StringComparison.Ordinal);
            var audit = await db.AuditLogs.SingleAsync(a => a.Action == MqttDeviceCertificateIssuance.RenewedAuditAction);
            Assert.Equal(pc.Id.ToString(), audit.EntityId);
            Assert.Equal("org-a", audit.OrganizationId);
            Assert.Contains(certificate.Thumbprint, audit.NewValuesJson, StringComparison.Ordinal);
        }

        // A second request right away: refused (one per minute), nothing issued.
        var again = await PublishRenewalAsync(agent, "HW-RENEW", RenewalRequest("x", out var otherKey));
        otherKey.Dispose();
        Assert.Equal(MqttClientPublishReasonCode.QuotaExceeded, again?.ReasonCode);

        // The renewed certificate connects, and the request never reached a subscriber.
        await Task.Delay(200);
        Assert.DoesNotContain(received, t => t.EndsWith(MqttTopics.CertificateRenewalChannel, StringComparison.Ordinal));
        await using var check = fixture.Db.CreateDbContext();
        Assert.Equal(2, await check.ClientCertificates.CountAsync(c => c.ClientPcId == pc.Id));
    }

    [Fact]
    public async Task Renewal_IsLimitedToOneIssuedCertificatePerDevicePer12Hours_AcrossRequests()
    {
        var clock = new ManualClock(DateTimeOffset.UtcNow);
        await using var fixture = await StartAsync(clock: clock);
        var pc = await AddPcAsync(fixture, "HW-LIMIT");
        using var certificate = await IssueAsync(fixture, "HW-LIMIT", clientPcId: pc.Id);
        await fixture.Authenticator.PinAsync("HW-LIMIT", certificate.Thumbprint);

        string Csr() { var pem = RenewalRequest("HW-LIMIT", out var key); key.Dispose(); return pem; }
        var first = await fixture.Renewal!.RenewAsync("HW-LIMIT", certificate.RawData, System.Text.Encoding.UTF8.GetBytes(Csr()));
        Assert.Equal(MqttDeviceCertificateRenewalStatus.Issued, first.Status);

        clock.Now = clock.Now.AddMinutes(2);
        var second = await fixture.Renewal.RenewAsync("HW-LIMIT", certificate.RawData, System.Text.Encoding.UTF8.GetBytes(Csr()));
        Assert.Equal(MqttDeviceCertificateRenewalStatus.RateLimited, second.Status);
        Assert.Contains("12 h", second.Reason, StringComparison.Ordinal);

        // The window is counted from the audit rows, whose time is the real one: move them back instead of the clock.
        await using (var db = fixture.Db.CreateDbContext())
        {
            foreach (var row in await db.AuditLogs.Where(a => a.Action == MqttDeviceCertificateIssuance.RenewedAuditAction).ToListAsync())
                row.Timestamp = row.Timestamp.AddHours(-13);
            await db.SaveChangesAsync();
        }
        clock.Now = clock.Now.AddMinutes(2);
        Assert.Equal(MqttDeviceCertificateRenewalStatus.Issued,
            (await fixture.Renewal.RenewAsync("HW-LIMIT", certificate.RawData, System.Text.Encoding.UTF8.GetBytes(Csr()))).Status);
    }

    [Fact]
    public async Task Renewal_IsRefused_ToASharedKeySession_ToAnotherDevicesTopic_AndForAnUnusableRequest()
    {
        await using var fixture = await StartAsync();
        await AddPcAsync(fixture, "HW-A");
        await AddPcAsync(fixture, "HW-B");
        using var certificate = await IssueAsync(fixture, "HW-A");

        // The shared key proves no device: the publish is refused and the session closed.
        var (keyed, keyedResult) = await ConnectAsync(fixture, MqttUserNames.AgentUserName("HW-B"), AgentKey);
        using var _ = keyed;
        Assert.Equal(MqttClientConnectResultCode.Success, keyedResult);
        await PublishRenewalAsync(keyed, "HW-B", RenewalRequest("HW-B", out var k1));
        k1.Dispose();
        Assert.True(await EventuallyAsync(() => !keyed.IsConnected));

        // A certificate session of HW-A on HW-B's renewal topic: refused and closed.
        var (agent, result) = await ConnectAsync(fixture, null, null, certificate, tls: true);
        using var __ = agent;
        Assert.Equal(MqttClientConnectResultCode.Success, result);
        await PublishRenewalAsync(agent, "HW-B", RenewalRequest("HW-B", out var k2));
        k2.Dispose();
        Assert.True(await EventuallyAsync(() => !agent.IsConnected));

        // Its own topic with something that is not a signing request: refused, the session stays.
        var (again, againResult) = await ConnectAsync(fixture, null, null, certificate, tls: true);
        using var ___ = again;
        Assert.Equal(MqttClientConnectResultCode.Success, againResult);
        Assert.Equal(MqttClientPublishReasonCode.PayloadFormatInvalid, (await PublishRenewalAsync(again, "HW-A", "not a request"))?.ReasonCode);
        Assert.True(again.IsConnected);

        await using var db = fixture.Db.CreateDbContext();
        Assert.Equal(1, await db.ClientCertificates.CountAsync(c => c.CommonName == "HW-A" || c.CommonName == "HW-B"));
        Assert.False(await db.QueuedAgentCommands.AnyAsync());
    }

    [Fact]
    public async Task Renewal_IsRefused_OnceTheCertificateIsRevoked_OrTheDeviceUnpinned_AndForAnExpiredCertificate()
    {
        await using var fixture = await StartAsync();
        await AddPcAsync(fixture, "HW-R");
        using var certificate = await IssueAsync(fixture, "HW-R");

        // Revoked after the session opened: refused and the session is closed.
        var (agent, result) = await ConnectAsync(fixture, null, null, certificate, tls: true);
        using var _ = agent;
        Assert.Equal(MqttClientConnectResultCode.Success, result);
        await using (var db = fixture.Db.CreateDbContext())
        {
            (await db.ClientCertificates.SingleAsync(c => c.Thumbprint == certificate.Thumbprint)).Status = "Revoked";
            await db.SaveChangesAsync();
        }
        var revoked = await PublishRenewalAsync(agent, "HW-R", RenewalRequest("HW-R", out var k1));
        k1.Dispose();
        Assert.True(revoked == null || revoked.ReasonCode == MqttClientPublishReasonCode.NotAuthorized);
        Assert.True(await EventuallyAsync(() => !agent.IsConnected));

        // Another device whose pin was removed (an operator's way back to the shared key): no renewal.
        await AddPcAsync(fixture, "HW-U");
        using var unpinnedCertificate = await IssueAsync(fixture, "HW-U");
        var (pinned, pinnedResult) = await ConnectAsync(fixture, null, null, unpinnedCertificate, tls: true);
        using var __ = pinned;
        Assert.Equal(MqttClientConnectResultCode.Success, pinnedResult);
        await using (var db = fixture.Db.CreateDbContext())
        {
            db.MqttDevicePins.RemoveRange(db.MqttDevicePins);
            await db.SaveChangesAsync();
        }
        var unpinned = await PublishRenewalAsync(pinned, "HW-U", RenewalRequest("HW-U", out var k2));
        k2.Dispose();
        Assert.True(unpinned == null || unpinned.ReasonCode == MqttClientPublishReasonCode.NotAuthorized);
        Assert.True(await EventuallyAsync(() => !pinned.IsConnected));

        // An expired certificate (a session that outlived it) cannot renew either.
        await using (var db = fixture.Db.CreateDbContext())
        {
            var caRow = await db.TrustedCaCertificates.FirstAsync(c => c.Status == "Active");
            using var heimdallCa = X509Certificate2.CreateFromPem(caRow.RawPem!, caRow.PrivateKeyPem!);
            using var expired = DeviceLeaf(heimdallCa, "HW-E", DateTimeOffset.UtcNow.AddDays(-30), DateTimeOffset.UtcNow.AddMinutes(-1));
            db.ClientPcs.Add(new ClientPc { Id = Guid.NewGuid(), Name = "HW-E", MachineIdentifier = "HW-E", MacAddress = "00:00:00:00:77:01" });
            db.ClientCertificates.Add(new ClientCertificateRecord { CommonName = "HW-E", Thumbprint = expired.Thumbprint, Status = "Active", RawPem = expired.ExportCertificatePem() });
            await db.SaveChangesAsync();
            await fixture.Authenticator.PinAsync("HW-E", expired.Thumbprint);
            var outcome = await fixture.Renewal!.RenewAsync("HW-E", expired.RawData, System.Text.Encoding.UTF8.GetBytes(RenewalRequest("HW-E", out var k3)));
            k3.Dispose();
            Assert.Equal(MqttDeviceCertificateRenewalStatus.NotAuthorized, outcome.Status);
            Assert.Contains("no longer valid", outcome.Reason, StringComparison.Ordinal);
        }

        await using var check = fixture.Db.CreateDbContext();
        Assert.False(await check.QueuedAgentCommands.AnyAsync());
    }

    /// <summary>
    /// The real authenticator, except that the first <see cref="IsPinnedAsync"/> waits for the test: it holds a shared-key
    /// connect between reading "not pinned" and registering its session.
    /// </summary>
    private sealed class GatedPinReads(IMqttDeviceAuthenticator inner) : IMqttDeviceAuthenticator
    {
        public TaskCompletionSource PinRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _reads;

        public async Task<bool> IsPinnedAsync(string machineIdentifier, CancellationToken cancellationToken = default)
        {
            var pinned = await inner.IsPinnedAsync(machineIdentifier, cancellationToken);
            if (Interlocked.Increment(ref _reads) == 1)
            {
                PinRead.TrySetResult();
                await Release.Task;
            }
            return pinned;
        }

        public Task<X509Certificate2> GetServerCertificateAsync(CancellationToken cancellationToken = default) => inner.GetServerCertificateAsync(cancellationToken);
        public Task RefreshTrustAsync(CancellationToken cancellationToken = default) => inner.RefreshTrustAsync(cancellationToken);
        public bool IsTrustedClientCertificate(X509Certificate2 certificate, IEnumerable<X509Certificate2>? intermediates, out string? reason) =>
            inner.IsTrustedClientCertificate(certificate, intermediates, out reason);
        public Task<MqttDeviceCertificateCheck> CheckCertificateAsync(X509Certificate2 certificate, CancellationToken cancellationToken = default) =>
            inner.CheckCertificateAsync(certificate, cancellationToken);
        public bool IsPinnedCached(string machineIdentifier) => inner.IsPinnedCached(machineIdentifier);
        public Task PinAsync(string machineIdentifier, string thumbprint, CancellationToken cancellationToken = default) => inner.PinAsync(machineIdentifier, thumbprint, cancellationToken);
        public Task LoadPinsAsync(CancellationToken cancellationToken = default) => inner.LoadPinsAsync(cancellationToken);
        public Task<MqttDevicePinCounts> CountAsync(CancellationToken cancellationToken = default) => inner.CountAsync(cancellationToken);
    }

    [Fact]
    public async Task SharedKeyConnect_ThatReadTheDeviceUnpinned_IsRefused_WhenACertificateConnectPinnedItMeanwhile()
    {
        // Deterministic replay of the race closed in c1da1c02: the shared-key connect reads "not pinned", the certificate
        // connect of the same device pins it and closes its shared-key sessions (none registered yet), then the shared-key
        // connect continues. It must refuse itself instead of registering a session the pin no longer allows.
        await using var started = await StartAsync();
        var gated = new GatedPinReads(started.Authenticator);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HEIMDALL_AGENT_KEY"] = AgentKey,
            ["MQTT_TLS_HOSTNAMES"] = "localhost",
        }).Build();
        await using var broker = new MqttBrokerService(NullLogger<MqttBrokerService>.Instance,
            Options.Create(new MqttOptions { EmbeddedBrokerEnabled = true, EmbeddedBrokerPort = FreeTcpPort(), TlsPort = FreeTcpPort() }), configuration,
            new HostingEnvironment { EnvironmentName = "Production" }, gated);
        await broker.StartAsync();
        var fixture = new Fixture { Broker = broker, Pki = started.Pki, Db = started.Db, Authenticator = started.Authenticator, Services = started.Services };
        await AddPcAsync(fixture, "HW-RACE");
        using var certificate = await IssueAsync(fixture, "HW-RACE");

        var sharedKeyConnect = ConnectAsync(fixture, MqttUserNames.AgentUserName("HW-RACE"), AgentKey);
        await gated.PinRead.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var (device, deviceResult) = await ConnectAsync(fixture, null, null, certificate, tls: true);
        using var _ = device;
        Assert.Equal(MqttClientConnectResultCode.Success, deviceResult);
        Assert.True(started.Authenticator.IsPinnedCached("HW-RACE"));

        gated.Release.SetResult();
        var (keyed, keyedResult) = await sharedKeyConnect.WaitAsync(TimeSpan.FromSeconds(10));
        using var __ = keyed;
        Assert.Equal(MqttClientConnectResultCode.NotAuthorized, keyedResult);
        Assert.Equal(0, broker.DeviceAuthenticationStatus.SharedKeySessions);
        Assert.True(device.IsConnected);
    }

    private sealed class PostgresFactory(Npgsql.NpgsqlDataSource dataSource) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => ScratchPostgresDatabase.Context(dataSource);
    }

    [PostgresFact]
    public async Task OnPostgres_CertificateConnectPins_SharedKeyIsRefused_AndTheCountsTranslate()
    {
        await using var scratch = await ScratchPostgresDatabase.CreateAsync("mqtt_pins", applyMigrations: true);
        await using var dataSource = scratch.BackendDataSource();
        await using var fixture = await StartAsync(database: new PostgresFactory(dataSource));
        await AddPcAsync(fixture, "HW-PG");
        await using (var db = fixture.Db.CreateDbContext())
        {
            var other = new ClientPc { Id = Guid.NewGuid(), Name = "HW-PG-2", MachineIdentifier = "HW-PG-2", MacAddress = "00:00:00:00:99:02", LastOnline = DateTimeOffset.UtcNow };
            db.ClientPcs.Add(other);
            await db.SaveChangesAsync();
        }
        using var certificate = await IssueAsync(fixture, "HW-PG");

        var (agent, result) = await ConnectAsync(fixture, null, null, certificate, tls: true);
        using var _ = agent;
        Assert.Equal(MqttClientConnectResultCode.Success, result);
        var (keyed, keyedResult) = await ConnectAsync(fixture, MqttUserNames.AgentUserName("HW-PG"), AgentKey);
        using var __ = keyed;
        Assert.Equal(MqttClientConnectResultCode.NotAuthorized, keyedResult);
        Assert.True(await fixture.Authenticator.IsPinnedAsync("HW-PG"));
        // HW-PG-2 was online recently and never used a certificate: still on the shared key.
        Assert.Equal(new MqttDevicePinCounts(1, 1, 30), await fixture.Authenticator.CountAsync());
    }

    private static X509Certificate2 DeviceLeaf(X509Certificate2 issuer, string machineIdentifier, DateTimeOffset notBefore, DateTimeOffset notAfter)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=" + machineIdentifier, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.2") }, false));
        var san = new SubjectAlternativeNameBuilder();
        san.AddUri(new Uri("urn:heimdall:machine:" + machineIdentifier));
        request.CertificateExtensions.Add(san.Build());
        var from = notBefore < issuer.NotBefore.ToUniversalTime() ? new DateTimeOffset(issuer.NotBefore.ToUniversalTime()) : notBefore;
        using var cert = request.Create(issuer, from, notAfter, RandomNumberGenerator.GetBytes(8));
        return cert.CopyWithPrivateKey(key);
    }
}
