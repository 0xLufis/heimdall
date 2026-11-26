namespace Heimdall.Backend.Api.Services.Mqtt;

using System;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Mqtt;
using Heimdall.Contracts.Security;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MQTTnet.Server;

/// <summary>
/// Manages the embedded in-process MQTT broker.
/// </summary>
public class MqttBrokerService : IMqttBrokerService
{
    private readonly ILogger<MqttBrokerService> _logger;
    private readonly MqttOptions _options;
    private readonly IConfiguration _configuration;
    private readonly IHostEnvironment _environment;

    private MqttServer? _server;
    private PacketSizeLimitedTcpServerAdapter? _tcpAdapter;

    /// <summary>Packet limit of the backend's own client: the MQTT protocol maximum (256 MiB).</summary>
    public const int BackendMaxPacketSize = 268_435_455;

    /// <summary>Connections closed since start because a packet exceeded <see cref="MqttOptions.MaxPacketSizeBytes"/>.</summary>
    public long OversizedPackets => _tcpAdapter?.OversizedPackets ?? 0;
    private int _connectedClients;
    private long _refusedPublishes;
    private long _refusedSubscriptions;

    /// <summary>
    /// Password of the backend's own ingestion client (user <see cref="MqttUserNames.BackendUserName"/>):
    /// random per process, never configured or logged, so no agent-key holder can connect as the backend.
    /// </summary>
    private readonly string _internalClientPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    /// <inheritdoc />
    public string? InternalClientPassword => IsRunning ? _internalClientPassword : null;

    /// <summary>Publishes refused by the topic ACL since start.</summary>
    public long RefusedPublishes => Interlocked.Read(ref _refusedPublishes);

    /// <summary>Subscriptions refused by the topic ACL since start.</summary>
    public long RefusedSubscriptions => Interlocked.Read(ref _refusedSubscriptions);

    public bool IsRunning => _server?.IsStarted ?? false;
    public int Port => _options.EmbeddedBrokerPort;
    public int ConnectedClientsCount => _connectedClients;

    public MqttBrokerService(
        ILogger<MqttBrokerService> logger,
        IOptions<MqttOptions> options,
        IConfiguration configuration,
        IHostEnvironment environment)
    {
        _logger = logger;
        _options = options.Value;
        _configuration = configuration;
        _environment = environment;

        // Allow environment variable overrides
        if (!string.IsNullOrEmpty(_configuration["MQTT_EMBEDDED_BROKER"]))
        {
            if (bool.TryParse(_configuration["MQTT_EMBEDDED_BROKER"], out var eb))
            {
                _options.EmbeddedBrokerEnabled = eb;
            }
        }

        if (!string.IsNullOrEmpty(_configuration["MQTT_EMBEDDED_PORT"]))
        {
            if (int.TryParse(_configuration["MQTT_EMBEDDED_PORT"], out var ep))
            {
                _options.EmbeddedBrokerPort = ep;
            }
        }

        if (bool.TryParse(_configuration["MQTT_REQUIRE_AGENT_IDENTITY"], out var requireIdentity))
        {
            _options.RequireAgentIdentity = requireIdentity;
        }

        if (int.TryParse(_configuration["MQTT_MAX_PACKET_SIZE"], out var maxPacket) && maxPacket > 0)
        {
            _options.MaxPacketSizeBytes = maxPacket;
        }
    }

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        if (!_options.EmbeddedBrokerEnabled)
        {
            _logger.LogInformation("Embedded MQTT broker is disabled via configuration. Operating in external broker mode.");
            return;
        }

        if (_server != null && _server.IsStarted)
        {
            return;
        }

        try
        {
            var serverFactory = new MqttServerFactory();
            var serverOptions = serverFactory.CreateServerOptionsBuilder()
                .WithDefaultEndpoint()
                .WithDefaultEndpointPort(_options.EmbeddedBrokerPort)
                .Build();

            // MQTTnet's server has no maximum packet size: the adapter enforces it on the read side.
            _tcpAdapter = new PacketSizeLimitedTcpServerAdapter(_options.MaxPacketSizeBytes, _logger);
            _server = serverFactory.CreateMqttServer(serverOptions, new IMqttServerAdapter[] { _tcpAdapter });

            _server.ClientConnectedAsync += OnClientConnectedAsync;
            _server.ClientDisconnectedAsync += OnClientDisconnectedAsync;
            _server.ValidatingConnectionAsync += OnValidatingConnectionAsync;
            _server.InterceptingPublishAsync += OnInterceptingPublishAsync;
            _server.InterceptingSubscriptionAsync += OnInterceptingSubscriptionAsync;

            if (!_options.RequireAgentIdentity)
            {
                _logger.LogWarning("MQTT_REQUIRE_AGENT_IDENTITY is off: agents connecting as '{Legacy}' are admitted without a device binding " +
                                   "and may publish and subscribe on any single device's topics. Upgrade the agents and turn it back on.",
                    MqttUserNames.LegacyAgentUserName);
            }

            if (string.IsNullOrEmpty(_configuration[AgentCredentials.KeyEnvironmentVariable]) && !_environment.IsDevelopmentOrTest())
            {
                _logger.LogError("HEIMDALL_AGENT_KEY is not set: the embedded MQTT broker refuses every client in the {Environment} environment.", _environment.EnvironmentName);
            }

            await _server.StartAsync();
            _logger.LogInformation("Heimdall Embedded MQTT Broker started on port {Port} (TCP, packets up to {MaxPacket} bytes)",
                _options.EmbeddedBrokerPort, _options.MaxPacketSizeBytes);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to start embedded MQTT broker on port {Port}. Continuing in external broker mode.",
                _options.EmbeddedBrokerPort);
        }
    }

    private Task OnClientConnectedAsync(ClientConnectedEventArgs args)
    {
        Interlocked.Increment(ref _connectedClients);
        _logger.LogInformation("MQTT Client connected: {ClientId} from {Endpoint}", args.ClientId, args.RemoteEndPoint);
        return Task.CompletedTask;
    }

    private Task OnClientDisconnectedAsync(ClientDisconnectedEventArgs args)
    {
        Interlocked.Decrement(ref _connectedClients);
        _logger.LogInformation("MQTT Client disconnected: {ClientId} (Type: {Type})", args.ClientId, args.DisconnectType);
        return Task.CompletedTask;
    }

    private Task OnValidatingConnectionAsync(ValidatingConnectionEventArgs args)
    {
        // The backend's ingestion client: only with the per-process secret, never with the agent key.
        if (string.Equals(args.UserName, MqttUserNames.BackendUserName, StringComparison.Ordinal))
        {
            if (!string.IsNullOrEmpty(args.Password) && FixedTimeEquals(args.Password, _internalClientPassword))
            {
                args.SessionItems[MqttClientIdentity.SessionItemKey] = MqttClientIdentity.Backend;
                args.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.Success;
                // The backend publishes commands that can exceed the agents' limit (plugin packages).
                _tcpAdapter?.SetMaxPacketSize(args.ChannelAdapter, BackendMaxPacketSize);
            }
            else
            {
                _logger.LogWarning("Rejecting MQTT connection from ClientId={ClientId}: '{User}' is reserved for the backend's own client.",
                    args.ClientId, MqttUserNames.BackendUserName);
                args.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.BadUserNameOrPassword;
            }
            return Task.CompletedTask;
        }

        var decision = AgentKeyPolicy.Decide(
            _configuration[AgentCredentials.KeyEnvironmentVariable], args.Password, _environment.IsDevelopmentOrTest());

        switch (decision)
        {
            case AgentKeyDecision.Accepted:
            case AgentKeyDecision.AcceptedDevelopmentBypass:
                break;
            case AgentKeyDecision.RejectedNoKeyConfigured:
                _logger.LogWarning("Rejecting MQTT connection from ClientId={ClientId}: HEIMDALL_AGENT_KEY is not configured.", args.ClientId);
                args.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.NotAuthorized;
                return Task.CompletedTask;
            default:
                _logger.LogWarning("Rejecting unauthorized MQTT connection from ClientId={ClientId}", args.ClientId);
                args.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.BadUserNameOrPassword;
                return Task.CompletedTask;
        }

        // Bind the connection to the device it names; the topic ACL holds it to that device's topics.
        if (MqttUserNames.TryParseAgentUserName(args.UserName, out var machineIdentifier))
        {
            args.SessionItems[MqttClientIdentity.SessionItemKey] = MqttClientIdentity.ForAgent(machineIdentifier);
            args.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.Success;
            return Task.CompletedTask;
        }

        if (!_options.RequireAgentIdentity)
        {
            args.SessionItems[MqttClientIdentity.SessionItemKey] = MqttClientIdentity.Legacy;
            args.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.Success;
            return Task.CompletedTask;
        }

        _logger.LogWarning("Rejecting MQTT connection from ClientId={ClientId}: the user name must be '{Prefix}<machineIdentifier>' " +
                           "(agent older than the topic ACL: upgrade it, or set MQTT_REQUIRE_AGENT_IDENTITY=false for the upgrade window)",
            args.ClientId, MqttUserNames.AgentUserNamePrefix);
        args.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.NotAuthorized;
        return Task.CompletedTask;
    }

    private static MqttClientIdentity? IdentityOf(System.Collections.IDictionary? sessionItems) =>
        sessionItems?[MqttClientIdentity.SessionItemKey] as MqttClientIdentity;

    /// <summary>
    /// Topic ACL for publishes, including last wills (the broker dispatches a will through the same
    /// interceptor with the session of the client that left it). A refused publish is dropped and the
    /// client disconnected.
    /// </summary>
    private Task OnInterceptingPublishAsync(InterceptingPublishEventArgs args)
    {
        // Messages the server injects itself carry no client.
        if (string.IsNullOrEmpty(args.ClientId)) return Task.CompletedTask;

        var identity = IdentityOf(args.SessionItems);
        // Agents never leave retained messages (security review r10 C-2): the broker would keep every one in memory
        // without a limit and replay it to the ingestion client on each (re)subscription. No agent publish or will needs
        // retain; the backend's own client is exempt.
        var retainedByAgent = args.ApplicationMessage?.Retain == true && identity?.Kind != MqttClientKind.Backend;
        if (!retainedByAgent && MqttTopicAuthorization.MayPublish(identity, args.ApplicationMessage?.Topic)) return Task.CompletedTask;

        args.ProcessPublish = false;
        args.CloseConnection = true;
        args.Response.ReasonCode = MQTTnet.Protocol.MqttPubAckReasonCode.NotAuthorized;
        Interlocked.Increment(ref _refusedPublishes);
        _logger.LogWarning("MQTT publish refused: client {ClientId} (device {Device}) may not publish {Retained}on {Topic}; disconnecting it",
            args.ClientId, identity?.MachineTopicId ?? identity?.Kind.ToString() ?? "unknown", retainedByAgent ? "a retained message " : string.Empty, args.ApplicationMessage?.Topic);
        return Task.CompletedTask;
    }

    /// <summary>Topic ACL for subscriptions: an agent subscribes only to its own command topic.</summary>
    private Task OnInterceptingSubscriptionAsync(InterceptingSubscriptionEventArgs args)
    {
        var identity = IdentityOf(args.SessionItems);
        if (MqttTopicAuthorization.MaySubscribe(identity, args.TopicFilter?.Topic)) return Task.CompletedTask;

        args.ProcessSubscription = false;
        args.Response.ReasonCode = MQTTnet.Protocol.MqttSubscribeReasonCode.NotAuthorized;
        Interlocked.Increment(ref _refusedSubscriptions);
        _logger.LogWarning("MQTT subscription refused: client {ClientId} (device {Device}) may not subscribe to {Topic}",
            args.ClientId, identity?.MachineTopicId ?? identity?.Kind.ToString() ?? "unknown", args.TopicFilter?.Topic);
        return Task.CompletedTask;
    }

    private static bool FixedTimeEquals(string a, string b)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    public async Task StopAsync(CancellationToken cancellationToken = default)
    {
        if (_server != null && _server.IsStarted)
        {
            _logger.LogInformation("Stopping Heimdall Embedded MQTT Broker...");
            await _server.StopAsync();
            _server.Dispose();
            _server = null;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        GC.SuppressFinalize(this);
    }
}
