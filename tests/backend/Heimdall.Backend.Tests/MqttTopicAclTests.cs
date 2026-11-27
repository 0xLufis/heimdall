using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Infrastructure;
using Heimdall.Agent.Daemon.Infrastructure.Identity;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Heimdall.Agent.Daemon.Lifecycle;
using Google.Protobuf;
using Heimdall.Backend.Api.Services.Mqtt;
using Heimdall.Contracts.Mqtt;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Protocol;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Topic ACL of the embedded broker (2026-11 security review, round 2): an agent is bound at connect to the
/// machine identifier in its user name and may publish only that device's report channels and subscribe
/// only to that device's command topic; the backend's ingestion client has its own in-process credential.
/// </summary>
public class MqttTopicAclTests
{
    private const string AgentKey = "acl-test-agent-key";

    private static int FreeTcpPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    /// <param name="development">A Development backend without an agent key (accepts the development key).</param>
    private static async Task<MqttBrokerService> StartBrokerAsync(bool requireIdentity = true, bool development = false)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["HEIMDALL_AGENT_KEY"] = development ? null : AgentKey,
            ["MQTT_REQUIRE_AGENT_IDENTITY"] = requireIdentity ? "true" : "false"
        }).Build();
        var broker = new MqttBrokerService(NullLogger<MqttBrokerService>.Instance,
            Options.Create(new MqttOptions { EmbeddedBrokerEnabled = true, EmbeddedBrokerPort = FreeTcpPort() }),
            configuration, new HostingEnvironment { EnvironmentName = development ? "Development" : "Production" });
        await broker.StartAsync();
        Assert.True(broker.IsRunning);
        return broker;
    }

    private static MqttClientOptionsBuilder Options_(MqttBrokerService broker, string? user, string? password, string clientId) =>
        new MqttClientFactory().CreateClientOptionsBuilder()
            .WithTcpServer("127.0.0.1", broker.Port)
            .WithClientId(clientId)
            .WithProtocolVersion(MQTTnet.Formatter.MqttProtocolVersion.V500)
            .WithCredentials(user, password)
            .WithTimeout(TimeSpan.FromSeconds(5));

    private static async Task<(IMqttClient Client, MqttClientConnectResultCode Result)> ConnectAsync(
        MqttBrokerService broker, string? user, string? password, Action<MqttClientOptionsBuilder>? configure = null)
    {
        var client = new MqttClientFactory().CreateMqttClient();
        var builder = Options_(broker, user, password, $"acl_{Guid.NewGuid():N}");
        configure?.Invoke(builder);
        try
        {
            var result = await client.ConnectAsync(builder.Build());
            return (client, result.ResultCode);
        }
        catch (MQTTnet.Adapter.MqttConnectingFailedException ex)
        {
            // MQTTnet 5 reports the CONNACK reason only in the message, e.g. "... failed (NotAuthorized).".
            var code = Enum.GetValues<MqttClientConnectResultCode>()
                .Where(c => ex.Message.Contains($"({c})", StringComparison.Ordinal))
                .DefaultIfEmpty(MqttClientConnectResultCode.UnspecifiedError).First();
            return (client, code);
        }
    }

    /// <summary>The backend's ingestion client, subscribed to every device topic, collecting what it receives.</summary>
    private static async Task<(IMqttClient Client, ConcurrentQueue<string> Topics)> BackendSubscriberAsync(MqttBrokerService broker)
    {
        var (client, result) = await ConnectAsync(broker, MqttUserNames.BackendUserName, broker.InternalClientPassword);
        Assert.Equal(MqttClientConnectResultCode.Success, result);
        var topics = new ConcurrentQueue<string>();
        client.ApplicationMessageReceivedAsync += e =>
        {
            topics.Enqueue(e.ApplicationMessage.Topic);
            return Task.CompletedTask;
        };
        var sub = await client.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(MqttTopics.AllDevicesWildcard, MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Assert.Equal(MqttClientSubscribeResultCode.GrantedQoS1, sub.Items.Single().ResultCode);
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

    [Theory]
    [InlineData("heimdall/devices/HW-A/system_info", true)]
    [InlineData("heimdall/devices/HW-A/plc_memory", true)]
    [InlineData("heimdall/devices/HW-A/telemetry", true)]
    [InlineData("heimdall/devices/HW-A/events", true)]
    [InlineData("heimdall/devices/HW-A/commands", false)]
    [InlineData("heimdall/devices/HW-B/system_info", false)]
    [InlineData("heimdall/devices/HW-A/system_info/x", false)]
    [InlineData("heimdall/devices/HW-A/recipes/request", false)]
    [InlineData("other/HW-A/system_info", false)]
    public void Agent_PublishesOnlyItsOwnReportChannels(string topic, bool allowed)
    {
        Assert.Equal(allowed, MqttTopicAuthorization.MayPublish(MqttClientIdentity.ForAgent("HW-A"), topic));
        Assert.True(MqttTopicAuthorization.MayPublish(MqttClientIdentity.Backend, topic));
        Assert.False(MqttTopicAuthorization.MayPublish(null, topic));
    }

    [Fact]
    public void CertificateRenewal_OnlyACertificateSessionOfTheDevice_OnItsOwnTopic_AndNoOneSubscribes()
    {
        var own = MqttTopics.CertificateRenewal("HW-A");
        Assert.Equal("heimdall/devices/HW-A/certificate_renewal", own);
        Assert.True(MqttTopicAuthorization.IsCertificateRenewalTopic(own));
        Assert.False(MqttTopicAuthorization.IsCertificateRenewalTopic(MqttTopics.SystemInfo("HW-A")));

        Assert.True(MqttTopicAuthorization.MayRequestCertificateRenewal(MqttClientIdentity.ForAgent("HW-A"), MqttDeviceCredential.Certificate, own));
        // The shared key proves no device: it never renews a certificate.
        Assert.False(MqttTopicAuthorization.MayRequestCertificateRenewal(MqttClientIdentity.ForAgent("HW-A"), MqttDeviceCredential.SharedKey, own));
        Assert.False(MqttTopicAuthorization.MayRequestCertificateRenewal(MqttClientIdentity.ForAgent("HW-A"), null, own));
        Assert.False(MqttTopicAuthorization.MayRequestCertificateRenewal(MqttClientIdentity.ForAgent("HW-A"), MqttDeviceCredential.Certificate, MqttTopics.CertificateRenewal("HW-B")));
        Assert.False(MqttTopicAuthorization.MayRequestCertificateRenewal(MqttClientIdentity.Legacy, MqttDeviceCredential.Certificate, own));
        Assert.False(MqttTopicAuthorization.MayRequestCertificateRenewal(MqttClientIdentity.Backend, MqttDeviceCredential.Certificate, own));
        Assert.False(MqttTopicAuthorization.MayRequestCertificateRenewal(MqttClientIdentity.ForAgent("HW-A"), MqttDeviceCredential.Certificate, own + "/x"));

        // Not an ordinary report channel, and no agent may subscribe to it (the broker never forwards it anyway).
        Assert.False(MqttTopicAuthorization.MayPublish(MqttClientIdentity.ForAgent("HW-A"), own));
        Assert.False(MqttTopicAuthorization.MayPublish(MqttClientIdentity.Legacy, own));
        Assert.False(MqttTopicAuthorization.MaySubscribe(MqttClientIdentity.ForAgent("HW-A"), own));
    }

    [Theory]
    [InlineData("heimdall/devices/HW-A/commands", true)]
    [InlineData("heimdall/devices/HW-B/commands", false)]
    [InlineData("heimdall/devices/+/commands", false)]
    [InlineData("heimdall/devices/#", false)]
    [InlineData("#", false)]
    [InlineData("$share/g/heimdall/devices/HW-A/commands", false)]
    [InlineData("heimdall/devices/HW-A/system_info", false)]
    public void Agent_SubscribesOnlyToItsOwnCommandTopic(string filter, bool allowed)
    {
        Assert.Equal(allowed, MqttTopicAuthorization.MaySubscribe(MqttClientIdentity.ForAgent("HW-A"), filter));
        // An unbound (legacy) agent never gets a wildcard either.
        if (filter.Contains('+') || filter.Contains('#')) Assert.False(MqttTopicAuthorization.MaySubscribe(MqttClientIdentity.Legacy, filter));
    }

    [Theory]
    [InlineData("heimdall_agent:HW-1", true, "HW-1")]
    [InlineData("heimdall_agent: HW-1 ", true, "HW-1")]
    [InlineData("heimdall_agent:", false, "")]
    [InlineData("heimdall_agent:HW/1", false, "")]
    [InlineData("heimdall_agent:+", false, "")]
    [InlineData("heimdall_agent", false, "")]
    [InlineData(null, false, "")]
    public void AgentUserName_IsParsed(string? userName, bool ok, string expected)
    {
        Assert.Equal(ok, MqttUserNames.TryParseAgentUserName(userName, out var id));
        Assert.Equal(expected, id);
    }

    [Fact]
    public async Task BoundAgent_CannotReadOrWriteAnotherDevicesTopics()
    {
        await using var broker = await StartBrokerAsync();
        var (backend, received) = await BackendSubscriberAsync(broker);
        using var _ = backend;

        var (agent, result) = await ConnectAsync(broker, MqttUserNames.AgentUserName("HW-A"), AgentKey);
        using var __ = agent;
        Assert.Equal(MqttClientConnectResultCode.Success, result);

        // Every device's commands (which may carry secrets) are out of reach, as is another device's.
        var wildcard = await agent.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
            .WithTopicFilter(MqttTopics.AllDevicesWildcard)
            .WithTopicFilter(MqttTopics.CommandsWildcard)
            .WithTopicFilter(MqttTopics.Commands("HW-B"))
            .WithTopicFilter(MqttTopics.Commands("HW-A"))
            .Build());
        Assert.Equal(new[]
        {
            MqttClientSubscribeResultCode.NotAuthorized, MqttClientSubscribeResultCode.NotAuthorized,
            MqttClientSubscribeResultCode.NotAuthorized, MqttClientSubscribeResultCode.GrantedQoS0
        }, wildcard.Items.Select(i => i.ResultCode));

        await agent.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(MqttTopics.SystemInfo("HW-A")).WithPayload([1])
            .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        Assert.True(await EventuallyAsync(() => received.Contains(MqttTopics.SystemInfo("HW-A"))));

        // A publish on another device's topic is dropped and the client disconnected.
        try
        {
            await agent.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(MqttTopics.SystemInfo("HW-B")).WithPayload([2])
                .WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        }
        catch (Exception)
        {
            // The broker may close the connection before the acknowledgement.
        }
        Assert.True(await EventuallyAsync(() => !agent.IsConnected));
        await Task.Delay(200);
        Assert.DoesNotContain(MqttTopics.SystemInfo("HW-B"), received);
        Assert.Equal(1, broker.RefusedPublishes);
    }

    [Fact]
    public async Task Agents_CannotLeaveRetainedMessages_OrRetainedWills()
    {
        // Security review r10 C-2: retained agent publishes (and wills) were stored by the broker without a limit and
        // replayed to the ingestion client on every (re)subscription.
        await using var broker = await StartBrokerAsync();
        var (agent, r1) = await ConnectAsync(broker, MqttUserNames.AgentUserName("HW-A"), AgentKey,
            b => b.WithWillTopic(MqttTopics.Events("HW-A")).WithWillPayload([9]).WithWillRetain(true).WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce));
        Assert.Equal(MqttClientConnectResultCode.Success, r1);
        try
        {
            await agent.PublishAsync(new MqttApplicationMessageBuilder().WithTopic(MqttTopics.Telemetry("HW-A")).WithPayload([1])
                .WithRetainFlag().WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce).Build());
        }
        catch (Exception)
        {
            // Refused and disconnected: nothing was retained.
        }
        agent.Dispose(); // no DISCONNECT: the broker would publish the (retained) will

        await Task.Delay(500);
        var (backend, received) = await BackendSubscriberAsync(broker);
        using var _ = backend;
        await Task.Delay(1000);
        Assert.Empty(received);
    }

    [Fact]
    public async Task LastWill_OnAnotherDevicesTopic_IsNotDelivered()
    {
        await using var broker = await StartBrokerAsync();
        var (backend, received) = await BackendSubscriberAsync(broker);
        using var _ = backend;

        var (honest, r1) = await ConnectAsync(broker, MqttUserNames.AgentUserName("HW-A"), AgentKey,
            b => b.WithWillTopic(MqttTopics.Events("HW-A")).WithWillPayload([1]).WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce));
        var (forger, r2) = await ConnectAsync(broker, MqttUserNames.AgentUserName("HW-A"), AgentKey,
            b => b.WithWillTopic(MqttTopics.Events("HW-B")).WithWillPayload([2]).WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce));
        Assert.Equal(MqttClientConnectResultCode.Success, r1);
        Assert.Equal(MqttClientConnectResultCode.Success, r2);

        // Abort both connections without DISCONNECT: the broker publishes their wills.
        honest.Dispose();
        forger.Dispose();
        Assert.True(await EventuallyAsync(() => received.Contains(MqttTopics.Events("HW-A")), 10000));
        await Task.Delay(300);
        Assert.DoesNotContain(MqttTopics.Events("HW-B"), received);
    }

    [Fact]
    public async Task UnboundAgent_IsRejected_UnlessTheCompatibilitySwitchIsOff()
    {
        await using (var broker = await StartBrokerAsync())
        {
            var (legacy, result) = await ConnectAsync(broker, MqttUserNames.LegacyAgentUserName, AgentKey);
            using var _ = legacy;
            Assert.Equal(MqttClientConnectResultCode.NotAuthorized, result);
        }

        await using (var broker = await StartBrokerAsync(requireIdentity: false))
        {
            var (legacy, result) = await ConnectAsync(broker, MqttUserNames.LegacyAgentUserName, AgentKey);
            using var _ = legacy;
            Assert.Equal(MqttClientConnectResultCode.Success, result);
            var sub = await legacy.SubscribeAsync(new MqttClientSubscribeOptionsBuilder()
                .WithTopicFilter(MqttTopics.AllDevicesWildcard).WithTopicFilter(MqttTopics.Commands("HW-A")).Build());
            Assert.Equal(new[] { MqttClientSubscribeResultCode.NotAuthorized, MqttClientSubscribeResultCode.GrantedQoS0 },
                sub.Items.Select(i => i.ResultCode));
        }
    }

    [Fact]
    public async Task BackendUserName_RequiresTheInProcessSecret_NotTheAgentKey()
    {
        await using var broker = await StartBrokerAsync();
        var (impostor, result) = await ConnectAsync(broker, MqttUserNames.BackendUserName, AgentKey);
        using var _ = impostor;
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, result);

        var (wrongKey, r2) = await ConnectAsync(broker, MqttUserNames.AgentUserName("HW-A"), "not-the-key");
        using var __ = wrongKey;
        Assert.Equal(MqttClientConnectResultCode.BadUserNameOrPassword, r2);

        Assert.Equal((MqttUserNames.BackendUserName, broker.InternalClientPassword!),
            MqttIngestionHostedService.IngestionCredentials(broker, new MqttOptions { AgentKey = AgentKey }));
    }

    [Fact]
    public void IngestionCredentials_OnAnExternalBroker_UseTheConfiguredBackendAccount()
    {
        var notRunning = new MqttBrokerService(NullLogger<MqttBrokerService>.Instance, Options.Create(new MqttOptions()),
            new ConfigurationBuilder().Build(), new HostingEnvironment { EnvironmentName = "Production" });
        Assert.Null(notRunning.InternalClientPassword);
        Assert.Equal(("ingest", "secret"),
            MqttIngestionHostedService.IngestionCredentials(notRunning, new MqttOptions { Username = "ingest", Password = "secret", AgentKey = AgentKey }));
        Assert.Equal((MqttUserNames.BackendUserName, AgentKey),
            MqttIngestionHostedService.IngestionCredentials(notRunning, new MqttOptions { AgentKey = AgentKey }));
        Assert.Null(MqttIngestionHostedService.IngestionCredentials(notRunning, new MqttOptions()));
    }

    private sealed class FixedIdentity(string id) : IMachineIdentity
    {
        public string MachineIdentifier => id;
        public string Source => "test";
        public string ResolveMacAddress(IEnumerable<NetworkAdapterInfo>? adapters = null) => string.Empty;
    }

    [Fact]
    public async Task EdgeAgent_ConnectsBoundToItsMachineIdentifier()
    {
        // Development backend: the agent's development key is accepted, the device binding is still enforced.
        await using var broker = await StartBrokerAsync(development: true);
        var env = new Dictionary<string, string?> { ["MQTT_BROKER_HOST"] = "127.0.0.1", ["MQTT_BROKER_PORT"] = broker.Port.ToString() };
        await using var agent = new MqttAgentClient(NullLogger<MqttAgentClient>.Instance,
            new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig()), environment: k => env.GetValueOrDefault(k),
            identity: new FixedIdentity("HW-AGENT-1"));
        Assert.Equal("heimdall_agent:HW-AGENT-1", agent.UserName);
        Assert.True(await agent.EnsureConnectedAsync());
        Assert.True(await agent.PublishRawAsync(MqttTopics.SystemInfo("HW-AGENT-1"), [1]));

        await using var unbound = new MqttAgentClient(NullLogger<MqttAgentClient>.Instance,
            new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig()), environment: k => env.GetValueOrDefault(k));
        Assert.False(await unbound.EnsureConnectedAsync());
    }

    [Fact]
    public async Task LifecycleOutbox_OfAnotherIdentity_DoesNotKnockTheAgentsConnectionDown()
    {
        // A disk image prepared in the lab carries the lab machine's undelivered lifecycle event into
        // every clone. The broker closes the connection of an agent publishing on another device's topic.
        string root = Path.Combine(Path.GetTempPath(), "heimdall_acl_outbox_" + Guid.NewGuid().ToString("N"));
        try
        {
            var paths = AgentPaths.ForRoot(root);
            var session = new AgentSession("session-clone", "1.0.0");
            var outbox = new DurableRecordQueue(paths.EventOutboxDirectory, "event_", "outbox");
            foreach (var machineId in new[] { "HW-LAB-0001", "HW-AGENT-1" })
            {
                var queued = LifecycleReportBuilder.Online(machineId, "ipc", session, BootInfoProvider.Read(), 1);
                Assert.NotNull(outbox.TryEnqueue(Convert.ToBase64String(queued.ToByteArray()), null, out _));
            }

            await using var broker = await StartBrokerAsync(development: true);
            var env = new Dictionary<string, string?> { ["MQTT_BROKER_HOST"] = "127.0.0.1", ["MQTT_BROKER_PORT"] = broker.Port.ToString() };
            var config = new ConfigurationService(NullLogger<ConfigurationService>.Instance, new AgentConfig());
            var identity = new FixedIdentity("HW-AGENT-1");
            await using var agent = new MqttAgentClient(NullLogger<MqttAgentClient>.Instance, config,
                environment: k => env.GetValueOrDefault(k), identity: identity);
            Assert.True(await agent.EnsureConnectedAsync());

            var lifecycle = new AgentLifecycleService(NullLogger<AgentLifecycleService>.Instance, paths, session, agent, identity,
                new ShutdownSignalMonitor(registerPosixSignals: false), new CrashRecorder(paths.CrashRecordFile, session),
                new RecoveryJournal(), new OsShutdownEvidenceProvider(), config);
            Assert.Equal(1, await lifecycle.FlushOutboxAsync(CancellationToken.None));
            Assert.Equal(0, lifecycle.PendingEvents);
            await Task.Delay(300);
            Assert.True(agent.IsConnected);
        }
        finally
        {
            TestDirectory.TryDelete(root);
        }
    }
}
