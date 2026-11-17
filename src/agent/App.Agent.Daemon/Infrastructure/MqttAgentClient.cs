namespace App.Agent.Daemon.Infrastructure;

using System;
using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using App.Agent.Daemon.Interfaces;
using App.Contracts.Mqtt;
using App.Shared.Protos;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;

/// <summary>
/// Resilient MQTT client for edge daemon communicating with Heimdall Backend over MQTT using binary Protobuf payloads.
/// Provides connection retries, mTLS encryption, token-bucket egress shaping, and command subscription multiplexing.
/// </summary>
public class MqttAgentClient : IMqttAgentClient
{
    private readonly ILogger<MqttAgentClient> _logger;
    private readonly IConfigurationService _configService;
    private readonly SemaphoreSlim _connectionLock = new(1, 1);
    private readonly SemaphoreSlim _publishLock = new(1, 1);

    private IMqttClient? _client;
    private Func<ServerCommand, Task>? _commandCallback;
    private string? _subscribedMachineId;
    private string? _willTopic;
    private Func<byte[]>? _willPayloadFactory;
    private readonly RepeatedFailureLog _connectFailures;

    public bool IsConnected => _client?.IsConnected ?? false;
    public string BrokerHost => ResolveBrokerEndpoint().Host;
    public int BrokerPort => ResolveBrokerEndpoint().Port;

    public const int DefaultPort = 1883;
    public const int DefaultTlsPort = 8883;

    private readonly Func<string, string?> _environment;
    private readonly App.Agent.Daemon.Infrastructure.Identity.IMachineIdentity? _identity;

    /// <param name="environment">Reads environment variables (tests pass their own; default: the process environment).</param>
    /// <param name="identity">The device identity the connection is bound to (user name <c>heimdall_agent:{machineIdentifier}</c>).</param>
    public MqttAgentClient(
        ILogger<MqttAgentClient> logger,
        IConfigurationService configService,
        RepeatedFailureLog? connectFailures = null,
        Func<string, string?>? environment = null,
        App.Agent.Daemon.Infrastructure.Identity.IMachineIdentity? identity = null)
    {
        _logger = logger;
        _configService = configService;
        _connectFailures = connectFailures ?? new RepeatedFailureLog();
        _environment = environment ?? Environment.GetEnvironmentVariable;
        _identity = identity;
    }

    /// <summary>
    /// The MQTT user name: <c>heimdall_agent:{machineIdentifier}</c>, which the embedded broker binds the
    /// connection to (it may then publish and subscribe only on this device's topics). Without an identity
    /// (tests) the legacy <c>heimdall_agent</c>.
    /// </summary>
    public string UserName => _identity is { MachineIdentifier.Length: > 0 } identity
        ? App.Contracts.Mqtt.MqttUserNames.AgentUserName(identity.MachineIdentifier)
        : App.Contracts.Mqtt.MqttUserNames.LegacyAgentUserName;

    /// <summary>
    /// TLS to the broker: <c>MQTT_USE_TLS</c> when set (true/false, 1/0, yes/no), otherwise
    /// <see cref="AgentConfig.MqttUseTls"/>. Client-certificate authentication adds TLS on its own.
    /// </summary>
    public bool UseTls
    {
        get
        {
            string? env = _environment("MQTT_USE_TLS")?.Trim();
            if (!string.IsNullOrEmpty(env))
            {
                if (env is "1" || env.Equals("true", StringComparison.OrdinalIgnoreCase) || env.Equals("yes", StringComparison.OrdinalIgnoreCase)) return true;
                if (env is "0" || env.Equals("false", StringComparison.OrdinalIgnoreCase) || env.Equals("no", StringComparison.OrdinalIgnoreCase)) return false;
            }
            return _configService.Config.MqttUseTls;
        }
    }

    private (string Host, int Port) ResolveBrokerEndpoint()
    {
        int defaultPort = UseTls ? DefaultTlsPort : DefaultPort;

        // 1. Explicit environment variables
        var envHost = _environment("MQTT_BROKER_HOST");
        var envPortStr = _environment("MQTT_BROKER_PORT");

        if (!string.IsNullOrEmpty(envHost))
        {
            int port = defaultPort;
            if (!string.IsNullOrEmpty(envPortStr) && int.TryParse(envPortStr, out var parsedPort))
            {
                port = parsedPort;
            }
            return (envHost, port);
        }

        // 2. Parse from config.BackendUrl
        var config = _configService.Config;
        if (!string.IsNullOrEmpty(config.BackendUrl))
        {
            if (Uri.TryCreate(config.BackendUrl, UriKind.Absolute, out var uri))
            {
                return (uri.Host, defaultPort);
            }
            // Unparsable BackendUrl: fall through to the default.
        }

        return ("127.0.0.1", defaultPort);
    }

    public async Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken = default)
    {
        if (IsConnected) return true;

        await _connectionLock.WaitAsync(cancellationToken);
        try
        {
            if (IsConnected) return true;

            var (host, port) = ResolveBrokerEndpoint();
            var config = _configService.Config;
            var agentKey = AgentKey.Current();

            if (_connectFailures.ConsecutiveFailures == 0)
            {
                _logger.LogInformation("Connecting Edge Agent to MQTT Broker at {Host}:{Port}...", host, port);
            }

            var factory = new MqttClientFactory();
            _client = factory.CreateMqttClient();

            _client.ApplicationMessageReceivedAsync += OnApplicationMessageReceivedAsync;
            _client.DisconnectedAsync += OnDisconnectedAsync;

            var clientOptionsBuilder = factory.CreateClientOptionsBuilder()
                .WithTcpServer(host, port)
                .WithClientId($"heimdall_agent_{Environment.MachineName}_{Guid.NewGuid():N}")
                .WithCleanSession()
                .WithTimeout(TimeSpan.FromSeconds(10));

            // Always a user name: it carries the device binding even when no agent key is configured (development).
            clientOptionsBuilder.WithCredentials(UserName, agentKey);

            ApplyLastWill(clientOptionsBuilder, agentKey);

            // Client certificate (HeimdallCert / UserCert) and TLS to the broker
            var certificates = new X509Certificate2Collection();
            if (config.AuthType == "HeimdallCert" || config.AuthType == "UserCert")
            {
                if (!string.IsNullOrEmpty(config.ClientCertificatePath))
                {
                    try
                    {
                        var cert = X509CertificateLoader.LoadCertificateFromFile(config.ClientCertificatePath);
                        certificates.Add(cert);
                    }
                    catch (Exception ex)
                    {
                        _logger.LogError(ex, "Failed to load client certificate from {Path}", config.ClientCertificatePath);
                    }
                }
                else if (config.AuthType == "UserCert" && RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
                {
                    using var store = new X509Store(StoreName.My, StoreLocation.LocalMachine);
                    store.Open(OpenFlags.ReadOnly);
                    var certs = store.Certificates.Find(X509FindType.FindByTimeValid, DateTime.Now, true);
                    if (certs.Count > 0)
                    {
                        certificates.Add(certs[0]);
                    }
                }
            }

            if (UseTls || certificates.Count > 0)
            {
                // Same check as the OPC UA PubSub transport: the agent's CA bundle when configured, else the OS.
                var trusted = App.Agent.Daemon.Infrastructure.OpcPubSub.MqttPubSubTransport.TrustedCertificates(null, config.TrustedCaCertificatesPem);
                clientOptionsBuilder.WithTlsOptions(o =>
                {
                    o.UseTls();
                    o.WithTargetHost(host);
                    o.WithCertificateValidationHandler(e =>
                        App.Agent.Daemon.Infrastructure.OpcPubSub.MqttPubSubTransport.ValidateBrokerCertificate(e.Certificate, e.Chain, e.SslPolicyErrors, trusted));
                    if (certificates.Count > 0) o.WithClientCertificates(certificates);
                });
            }

            var connectResult = await _client.ConnectAsync(clientOptionsBuilder.Build(), cancellationToken);
            if (connectResult.ResultCode == MqttClientConnectResultCode.Success)
            {
                int failedAttempts = _connectFailures.Succeed(out var outage);
                if (failedAttempts > 0)
                {
                    _logger.LogInformation("Edge Agent connected to MQTT Broker ({Host}:{Port}) after {Attempts} failed attempts over {Outage:0} s",
                        host, port, failedAttempts, outage.TotalSeconds);
                }
                else
                {
                    _logger.LogInformation("Edge Agent successfully connected to MQTT Broker ({Host}:{Port})", host, port);
                }

                // Re-subscribe to commands if machine identifier was previously registered
                if (!string.IsNullOrEmpty(_subscribedMachineId) && _commandCallback != null)
                {
                    await SubscribeToCommandsInternalAsync(_subscribedMachineId, cancellationToken);
                }

                return true;
            }

            LogConnectFailure(host, port, $"broker refused the connection: {connectResult.ResultCode}", null);
            return false;
        }
        catch (Exception ex)
        {
            if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
            {
                _logger.LogDebug("MQTT connection attempt cancelled.");
            }
            else
            {
                LogConnectFailure(BrokerHost, BrokerPort, Describe(ex), ex);
            }
            return false;
        }
        finally
        {
            _connectionLock.Release();
        }
    }

    /// <summary>
    /// The first failure of an outage and one reminder per <see cref="RepeatedFailureLog.ReminderInterval"/> are
    /// warnings (message only); every attempt in between, with the exception, goes to Debug.
    /// </summary>
    private void LogConnectFailure(string host, int port, string error, Exception? exception)
    {
        if (!_connectFailures.Fail(out int attempts, out var since))
        {
            _logger.LogDebug(exception, "MQTT connection attempt {Attempt} to {Host}:{Port} failed: {Error}", attempts, host, port, error);
            return;
        }

        if (attempts == 1)
        {
            _logger.LogWarning("Cannot reach MQTT broker {Host}:{Port} ({Error}); retrying. Reports are spooled meanwhile; " +
                               "further failures are logged at Debug level, with a reminder every {Minutes:0} min.",
                host, port, error, _connectFailures.ReminderInterval.TotalMinutes);
        }
        else
        {
            _logger.LogWarning("MQTT broker {Host}:{Port} still unreachable: {Attempts} failed attempts since {Since:u} ({Error})",
                host, port, attempts, since, error);
        }
    }

    private static string Describe(Exception ex)
    {
        var inner = ex;
        while (inner.InnerException != null) inner = inner.InnerException;
        return ReferenceEquals(inner, ex)
            ? $"{ex.GetType().Name}: {ex.Message}"
            : $"{ex.GetType().Name}: {ex.Message} -> {inner.GetType().Name}: {inner.Message}";
    }

    public void ConfigureLastWill(string topic, Func<byte[]> payloadFactory)
    {
        _willTopic = topic;
        _willPayloadFactory = payloadFactory;
    }

    /// <summary>
    /// Adds the configured last will (QoS 1, not retained, published immediately when the broker
    /// detects the loss) to a connect. The will carries the same x-agent-key user property as every
    /// publish, so the backend authenticates it like any other event.
    /// </summary>
    public void ApplyLastWill(MqttClientOptionsBuilder builder, string? agentKey)
    {
        if (string.IsNullOrEmpty(_willTopic) || _willPayloadFactory == null) return;

        byte[] payload;
        try
        {
            payload = _willPayloadFactory();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not build the MQTT last will; connecting without one.");
            return;
        }

        builder.WithWillTopic(_willTopic)
            .WithWillPayload(payload)
            .WithWillQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce)
            .WithWillRetain(false);
        if (!string.IsNullOrEmpty(agentKey))
        {
            builder.WithWillUserProperty("x-agent-key", (ReadOnlyMemory<byte>)System.Text.Encoding.UTF8.GetBytes(agentKey));
        }
    }

    public async Task DisconnectGracefullyAsync(CancellationToken cancellationToken = default)
    {
        var client = _client;
        if (client == null || !client.IsConnected) return;

        try
        {
            await client.DisconnectAsync(new MqttClientDisconnectOptionsBuilder()
                .WithReason(MqttClientDisconnectOptionsReason.NormalDisconnection)
                .WithReasonString("agent stopping")
                .Build(), cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Graceful MQTT disconnect failed");
        }
    }

    private Task OnDisconnectedAsync(MqttClientDisconnectedEventArgs args)
    {
        // A failed connect attempt raises this event too; LogConnectFailure reports those.
        if (args.ClientWasConnected)
        {
            // NormalDisconnection is the agent's own goodbye (DisconnectGracefullyAsync) on a stop.
            _logger.Log(args.Reason == MqttClientDisconnectReason.NormalDisconnection ? LogLevel.Information : LogLevel.Warning,
                "Edge Agent disconnected from MQTT Broker: {Reason}", args.Reason);
        }
        else
        {
            _logger.LogDebug("MQTT connect attempt ended: {Reason}", args.Reason);
        }
        return Task.CompletedTask;
    }

    public async Task SubscribeToCommandsAsync(string machineIdentifier, Func<ServerCommand, Task> onCommandReceived, CancellationToken cancellationToken = default)
    {
        _subscribedMachineId = machineIdentifier;
        _commandCallback = onCommandReceived;

        if (IsConnected)
        {
            await SubscribeToCommandsInternalAsync(machineIdentifier, cancellationToken);
        }
    }

    private async Task SubscribeToCommandsInternalAsync(string machineIdentifier, CancellationToken cancellationToken)
    {
        if (_client == null || !_client.IsConnected) return;

        var topic = MqttTopics.Commands(machineIdentifier);
        var factory = new MqttClientFactory();
        var subscribeOptions = factory.CreateSubscribeOptionsBuilder()
            .WithTopicFilter(f => f.WithTopic(topic).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
            .Build();

        await _client.SubscribeAsync(subscribeOptions, cancellationToken);
        _logger.LogInformation("Edge Agent subscribed to commands topic: {Topic}", topic);
    }

    private async Task OnApplicationMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        var topic = args.ApplicationMessage.Topic;
        var payload = args.ApplicationMessage.Payload.ToArray();

        _logger.LogInformation("Received MQTT message on {Topic} ({Length} bytes)", topic, payload.Length);

        if (_commandCallback == null) return;

        try
        {
            // Try parse as SystemInfoResponse first
            try
            {
                var response = SystemInfoResponse.Parser.ParseFrom(payload);
                if (response.Commands != null && response.Commands.Count > 0)
                {
                    foreach (var cmd in response.Commands)
                    {
                        await _commandCallback(cmd);
                    }
                    return;
                }
            }
            catch (InvalidProtocolBufferException)
            {
                // Try parse as direct ServerCommand
                var directCmd = ServerCommand.Parser.ParseFrom(payload);
                await _commandCallback(directCmd);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to parse and execute command from topic {Topic}", topic);
        }
    }

    public async Task<bool> PublishProtobufAsync<T>(string topic, T message, int qos = 1, CancellationToken cancellationToken = default) where T : IMessage
    {
        byte[] payload = message.ToByteArray();
        return await PublishRawAsync(topic, payload, qos, cancellationToken);
    }

    public async Task<bool> PublishRawAsync(string topic, byte[] payload, int qos = 1, CancellationToken cancellationToken = default)
        => await PublishRawWithStatusAsync(topic, payload, qos, cancellationToken) == MqttPublishStatus.Delivered;

    public async Task<MqttPublishStatus> PublishRawWithStatusAsync(string topic, byte[] payload, int qos = 1, CancellationToken cancellationToken = default)
    {
        if (!await EnsureConnectedAsync(cancellationToken))
        {
            // The connection failure itself is logged (rate-limited) by EnsureConnectedAsync.
            _logger.LogDebug("Cannot publish to {Topic}: Broker connection unavailable.", topic);
            return MqttPublishStatus.Failed;
        }

        await _publishLock.WaitAsync(cancellationToken);
        try
        {
            var agentKey = AgentKey.Current();
            var qosLevel = qos switch
            {
                0 => MqttQualityOfServiceLevel.AtMostOnce,
                2 => MqttQualityOfServiceLevel.ExactlyOnce,
                _ => MqttQualityOfServiceLevel.AtLeastOnce
            };

            var mqttMsg = new MqttApplicationMessageBuilder()
                .WithTopic(topic)
                .WithPayload(payload)
                .WithQualityOfServiceLevel(qosLevel)
                .WithUserProperty("x-agent-key", (ReadOnlyMemory<byte>)System.Text.Encoding.UTF8.GetBytes(agentKey))
                .Build();

            var result = await _client!.PublishAsync(mqttMsg, cancellationToken);
            if (result.IsSuccess) return MqttPublishStatus.Delivered;

            bool refused = result.ReasonCode is MqttClientPublishReasonCode.NotAuthorized
                or MqttClientPublishReasonCode.TopicNameInvalid or MqttClientPublishReasonCode.PayloadFormatInvalid;
            _logger.LogWarning("The broker did not accept the message to {Topic}: {ReasonCode} {ReasonString}",
                topic, result.ReasonCode, result.ReasonString ?? string.Empty);
            return refused ? MqttPublishStatus.Refused : MqttPublishStatus.Failed;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Error publishing MQTT message to {Topic}", topic);
            return MqttPublishStatus.Failed;
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_client != null)
        {
            try
            {
                if (_client.IsConnected)
                {
                    await _client.DisconnectAsync();
                }
                _client.Dispose();
            }
            catch (Exception ex)
            {
                // Disposal must not throw; a failed DISCONNECT only means the broker sees a dropped connection.
                _logger.LogDebug(ex, "MQTT client disconnect during disposal failed");
            }
        }
        _connectionLock.Dispose();
        _publishLock.Dispose();
        GC.SuppressFinalize(this);
    }
}
