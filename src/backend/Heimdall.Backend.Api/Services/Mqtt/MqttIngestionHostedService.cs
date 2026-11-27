namespace Heimdall.Backend.Api.Services.Mqtt;

using System;
using System.Buffers;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Contracts.Mqtt;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Protos;
using Heimdall.Shared.Protos.Telemetry;
using Google.Protobuf;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MQTTnet;
using MQTTnet.Packets;
using MQTTnet.Protocol;

using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Background hosted service that orchestrates MQTT ingestion subscriptions and command dispatching.
/// Bridges incoming binary Protobuf streams into the strongly typed ITelemetryIngestionService.
/// </summary>
public sealed class MqttIngestionHostedService : BackgroundService, IMqttIngestionService
{
    private readonly ILogger<MqttIngestionHostedService> _logger;
    private readonly IMqttBrokerService _brokerService;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly MqttOptions _options;
    private readonly IConfiguration _configuration;

    private readonly Heimdall.Backend.Api.Security.RateLimiting.ReporterThrottle? _reporterThrottle;
    private readonly IHostEnvironment? _environment;

    private IMqttClient? _mqttClient;
    private IngestionEndpoint? _endpoint;
    private MqttIngestionDispatcher? _dispatcher;
    private readonly SemaphoreSlim _publishLock = new(1, 1);

    public bool IsConnected => _mqttClient?.IsConnected ?? false;

    public MqttIngestionHostedService(
        ILogger<MqttIngestionHostedService> logger,
        IMqttBrokerService brokerService,
        IServiceScopeFactory scopeFactory,
        IOptions<MqttOptions> options,
        IConfiguration configuration,
        Heimdall.Backend.Api.Security.RateLimiting.ReporterThrottle? reporterThrottle = null,
        IHostEnvironment? environment = null)
    {
        _reporterThrottle = reporterThrottle;
        _environment = environment;
        _logger = logger;
        _brokerService = brokerService;
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _configuration = configuration;

        // Apply configuration overrides
        var envHost = _configuration["MQTT_BROKER_HOST"];
        if (!string.IsNullOrEmpty(envHost)) _options.BrokerHost = envHost;

        var envPort = _configuration["MQTT_BROKER_PORT"];
        if (!string.IsNullOrEmpty(envPort) && int.TryParse(envPort, out var p)) _options.BrokerPort = p;

        var envKey = _configuration["HEIMDALL_AGENT_KEY"];
        if (!string.IsNullOrEmpty(envKey)) _options.AgentKey = envKey;

        var envUser = _configuration["MQTT_BACKEND_USERNAME"];
        if (!string.IsNullOrEmpty(envUser)) _options.Username = envUser;

        var envPassword = _configuration["MQTT_BACKEND_PASSWORD"];
        if (!string.IsNullOrEmpty(envPassword)) _options.Password = envPassword;
    }

    /// <summary>
    /// The ingestion client's credentials: the embedded broker's in-process secret while it runs; on an
    /// external broker <c>MQTT_BACKEND_USERNAME</c> / <c>MQTT_BACKEND_PASSWORD</c>, else (older deployments)
    /// <c>heimdall_backend</c> with the agent key. Null: connect without credentials.
    /// </summary>
    public static (string UserName, string Password)? IngestionCredentials(IMqttBrokerService broker, MqttOptions options)
    {
        if (broker.IsRunning && broker.InternalClientPassword is { } internalPassword)
        {
            return (MqttUserNames.BackendUserName, internalPassword);
        }
        if (!string.IsNullOrEmpty(options.Username))
        {
            return (options.Username, options.Password ?? string.Empty);
        }
        if (!string.IsNullOrEmpty(options.AgentKey))
        {
            return (MqttUserNames.BackendUserName, options.AgentKey);
        }
        return null;
    }


    /// <summary>Where the ingestion client connects, and why the configuration does not fit the broker (null: it does).</summary>
    public sealed record IngestionEndpoint(string Host, int Port, string? Mismatch);

    /// <summary>
    /// The broker the ingestion client subscribes to. With the embedded broker it is always that broker, on loopback and
    /// <c>MQTT_EMBEDDED_PORT</c> (the only place the in-process secret goes): dialling <c>MQTT_BROKER_HOST</c> /
    /// <c>MQTT_BROKER_PORT</c> (default 127.0.0.1:1883) after only the embedded port was moved left the broker without its
    /// only subscriber, and every agent report was acknowledged and lost. <c>MQTT_BROKER_HOST</c> / <c>MQTT_BROKER_PORT</c>
    /// (or <c>Mqtt:BrokerHost</c> / <c>Mqtt:BrokerPort</c>) name an external broker; set together with the embedded broker
    /// they must name it (a loopback host, its port), otherwise <see cref="IngestionEndpoint.Mismatch"/> says why.
    /// </summary>
    public static IngestionEndpoint ResolveIngestionEndpoint(MqttOptions options, IConfiguration configuration, int embeddedPort)
    {
        if (!options.EmbeddedBrokerEnabled) return new IngestionEndpoint(options.BrokerHost, options.BrokerPort, null);

        var host = FirstSet(configuration["MQTT_BROKER_HOST"], configuration[$"{MqttOptions.SectionName}:BrokerHost"]);
        var portText = FirstSet(configuration["MQTT_BROKER_PORT"], configuration[$"{MqttOptions.SectionName}:BrokerPort"]);
        string? mismatch = null;
        if (host != null && !IsLoopback(host))
        {
            mismatch = $"MQTT_BROKER_HOST is '{host}', but the embedded broker (MQTT_EMBEDDED_BROKER, on by default) runs in this backend: set MQTT_EMBEDDED_BROKER=false to use the broker at '{host}', or remove MQTT_BROKER_HOST.";
        }
        else if (portText != null && (!int.TryParse(portText, out var port) || port != embeddedPort))
        {
            mismatch = $"MQTT_BROKER_PORT is '{portText}', but the embedded broker listens on MQTT_EMBEDDED_PORT {embeddedPort}: give both the same port, or remove MQTT_BROKER_PORT.";
        }
        return new IngestionEndpoint(System.Net.IPAddress.Loopback.ToString(), embeddedPort, mismatch);

        static string? FirstSet(params string?[] values) => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v))?.Trim();
        static bool IsLoopback(string host) =>
            string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            (System.Net.IPAddress.TryParse(host.Trim('[', ']'), out var address) && System.Net.IPAddress.IsLoopback(address));
    }

    /// <summary>
    /// Settles the broker the ingestion client subscribes to before anything starts. A configuration naming another broker
    /// than the embedded one would leave one of them without its subscriber (agents acknowledged, data lost), so the backend
    /// refuses to start with it outside Development / Test.
    /// </summary>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        var endpoint = ResolveIngestionEndpoint(_options, _configuration, _brokerService.Port);
        if (endpoint.Mismatch is { } mismatch)
        {
            if (_environment == null || !Heimdall.Backend.Api.Security.HostEnvironmentSecurityExtensions.IsDevelopmentOrTest(_environment))
            {
                throw new InvalidOperationException($"MQTT configuration: {mismatch}");
            }
            _logger.LogError("MQTT configuration: {Mismatch} (Development: the ingestion client connects to the embedded broker.)", mismatch);
        }
        _endpoint = endpoint;
        return base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // 1. Start embedded MQTT broker if enabled
        await _brokerService.StartAsync(stoppingToken);

        // 2. Workers that process received messages: per device in order, devices in parallel.
        var parallelism = _options.IngestionParallelism > 0
            ? _options.IngestionParallelism
            : MqttIngestionDispatcher.DefaultParallelism;
        _dispatcher = new MqttIngestionDispatcher(ProcessItemAsync, _logger, parallelism, _options.IngestionLaneCapacity,
            maxPendingBytes: _options.IngestionMaxPendingBytes);
        _logger.LogInformation("MQTT ingestion: {Parallelism} devices in parallel, {Capacity} pending messages per device, PLC block coalescing {Coalesce}",
            parallelism, _options.IngestionLaneCapacity, _options.CoalescePlcMemory ? "on" : "off");
        var lastStatsLog = DateTimeOffset.UtcNow;

        // 3. Connect client and maintain subscription loop
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (_mqttClient == null || !_mqttClient.IsConnected)
                {
                    await ConnectAndSubscribeAsync(stoppingToken);
                }

                await Task.Delay(5000, stoppingToken);
                lastStatsLog = LogBacklogIfBehind(lastStatsLog);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MQTT Ingestion loop encountered an issue. Reconnecting in 5s...");
                try
                {
                    await Task.Delay(5000, stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
            }
        }
    }

    /// <summary>Warns at most once a minute while messages wait longer than 5 s before processing.</summary>
    private DateTimeOffset LogBacklogIfBehind(DateTimeOffset lastLog)
    {
        if (_dispatcher == null) return lastLog;
        var now = DateTimeOffset.UtcNow;
        if (now - lastLog < TimeSpan.FromMinutes(1)) return lastLog;
        var stats = _dispatcher.GetStats();
        if (stats.LastQueueDelay < TimeSpan.FromSeconds(5)) return lastLog;
        _logger.LogWarning(
            "MQTT ingestion is behind: {Pending} pending over {Lanes} devices, last queue delay {Delay:F1} s (max {Max:F1} s); {Coalesced} PLC blocks coalesced, {Dropped} dropped, {Overflowed} messages over the queue bounds",
            stats.Pending, stats.Lanes, stats.LastQueueDelay.TotalSeconds, stats.MaxQueueDelay.TotalSeconds, stats.Coalesced, stats.Dropped, stats.Overflowed);
        return now;
    }

    private async Task ConnectAndSubscribeAsync(CancellationToken cancellationToken)
    {
        if (_mqttClient != null)
        {
            try
            {
                _mqttClient.ApplicationMessageReceivedAsync -= OnMessageReceivedAsync;
                await _mqttClient.DisconnectAsync(cancellationToken: cancellationToken);
                _mqttClient.Dispose();
            }
            catch (Exception ex)
            {
                // The old client is replaced either way; a failed DISCONNECT only drops the stale session.
                _logger.LogDebug(ex, "Cleaning up the previous MQTT ingestion client failed");
            }
        }

        var factory = new MqttClientFactory();
        _mqttClient = factory.CreateMqttClient();

        var endpoint = _endpoint ?? ResolveIngestionEndpoint(_options, _configuration, _brokerService.Port);
        var clientOptionsBuilder = factory.CreateClientOptionsBuilder()
            .WithTcpServer(endpoint.Host, endpoint.Port)
            .WithClientId(_options.ClientId ?? $"heimdall_backend_ingestor_{Guid.NewGuid():N}")
            .WithCleanSession()
            .WithTimeout(TimeSpan.FromSeconds(_options.ConnectTimeoutSeconds));

        if (IngestionCredentials(_brokerService, _options) is { } credentials)
        {
            clientOptionsBuilder.WithCredentials(credentials.UserName, credentials.Password);
        }

        var clientOptions = clientOptionsBuilder.Build();

        _mqttClient.ApplicationMessageReceivedAsync += OnMessageReceivedAsync;

        _logger.LogInformation("Connecting Heimdall MQTT Ingestion Client to {Host}:{Port}...",
            endpoint.Host, endpoint.Port);

        var connectResult = await _mqttClient.ConnectAsync(clientOptions, cancellationToken);
        if (connectResult.ResultCode != MqttClientConnectResultCode.Success)
        {
            _logger.LogWarning("Failed to connect to MQTT broker: {ResultCode}", connectResult.ResultCode);
            return;
        }

        _logger.LogInformation("MQTT Ingestion Client connected. Subscribing to telemetry and PLC memory topics...");

        // Subscribe to all device telemetry topics with QoS 1
        var subscribeOptions = factory.CreateSubscribeOptionsBuilder()
            .WithTopicFilter(f => f.WithTopic(MqttTopics.SystemInfoWildcard).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
            .WithTopicFilter(f => f.WithTopic(MqttTopics.PlcMemoryWildcard).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
            .WithTopicFilter(f => f.WithTopic(MqttTopics.TelemetryWildcard).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
            .WithTopicFilter(f => f.WithTopic(MqttTopics.EventsWildcard).WithQualityOfServiceLevel(MqttQualityOfServiceLevel.AtLeastOnce))
            .Build();

        await _mqttClient.SubscribeAsync(subscribeOptions, cancellationToken);
        _logger.LogInformation("Successfully subscribed to MQTT industrial wildcards ({Root}/+)", MqttTopics.RootPrefix);
    }

    /// <summary>
    /// Whether a message of the device <paramref name="machineId"/> (the identifier of its topic, which the broker's
    /// ACL binds to the publishing connection) is within the device's rate limit
    /// (<c>RateLimiting:Reporters:Mqtt</c>). A rejected message is dropped; the monitor counts it, logs the device
    /// once and then in summaries, and lists it under <c>GET api/v1/admin/rate-limits</c>.
    /// </summary>
    public bool AdmitMessage(string machineId) =>
        _reporterThrottle == null
        || _reporterThrottle.TryAcquire(Heimdall.Backend.Api.Security.RateLimiting.ReporterCategories.Mqtt, machineId, out _);

    private Task OnMessageReceivedAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        var receivedAt = DateTimeOffset.UtcNow;
        var topic = args.ApplicationMessage.Topic;
        string? machineId = MqttTopics.ExtractMachineIdentifier(topic);
        string? channel = MqttTopics.ExtractChannel(topic);

        if (string.IsNullOrEmpty(machineId) || string.IsNullOrEmpty(channel))
        {
            _logger.LogWarning("Ignoring MQTT message with unparseable topic: {Topic}", topic);
            return Task.CompletedTask;
        }

        // A flooding device is dropped here, before its message is copied, queued or reaches the database.
        if (!AdmitMessage(machineId)) return Task.CompletedTask;

        // Copy out of the client's buffer: processing happens after this handler returns.
        byte[] payload = args.ApplicationMessage.Payload.ToArray();

        // Through the embedded broker every message comes from a connection the broker authenticated (device certificate or
        // shared key) and bound to the topic's device: the broker's per-process secret vouches for it, so an agent with a device
        // certificate needs no shared key. On an external broker the message carries the agent key (x-agent-key).
        string? callerAuthKey = null;
        if (_brokerService.IsRunning && _brokerService.InternalClientPassword is { } attestation)
        {
            callerAuthKey = attestation;
        }
        else if (args.ApplicationMessage.UserProperties != null)
        {
            callerAuthKey = args.ApplicationMessage.UserProperties
                .FirstOrDefault(p => string.Equals(p.Name, "x-agent-key", StringComparison.OrdinalIgnoreCase))?.ReadValueAsString();
        }

        var item = new MqttIngestionItem(machineId, topic, channel, payload, callerAuthKey, receivedAt,
            channel == MqttTopics.PlcMemoryChannel && _options.CoalescePlcMemory ? PlcCoalesceKey(machineId, payload) : null);

        var dispatcher = _dispatcher;
        if (dispatcher == null)
        {
            // Not started (tests that drive the handler directly): process inline.
            return ProcessItemAsync(item, CancellationToken.None);
        }

        dispatcher.Enqueue(item);
        return Task.CompletedTask;
    }

    /// <summary>
    /// A <c>plc_memory</c> payload holds one <see cref="AdsPlcMemoryBlock"/> or an <see cref="AdsPlcMemoryBatch"/>, and protobuf
    /// parses each as the other without an error (mismatched fields become unknown fields): a batch read as a block used to be
    /// ingested as one bogus block (its machine identifier as AMS Net ID) and its blocks were lost. The kind is told by
    /// content: a batch has blocks, a timestamp or a host name (fields 2-4, length-delimited), which a block, whose fields
    /// 2-4 are numbers, can never fill.
    /// </summary>
    public static bool TryReadPlcMemoryBatch(byte[] payload, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AdsPlcMemoryBatch? batch)
    {
        batch = null;
        try
        {
            var parsed = AdsPlcMemoryBatch.Parser.ParseFrom(payload);
            if (parsed.Blocks.Count == 0 && parsed.Timestamp == null && parsed.Hostname.Length == 0) return false;
            batch = parsed;
            return true;
        }
        catch (InvalidProtocolBufferException)
        {
            return false;
        }
    }

    /// <summary>Coalescing key of a single PLC block (null for batches or unparseable payloads, which are never coalesced).</summary>
    public static string? PlcCoalesceKey(string machineId, byte[] payload)
    {
        if (TryReadPlcMemoryBatch(payload, out _)) return null;
        try
        {
            var block = AdsPlcMemoryBlock.Parser.ParseFrom(payload);
            if (string.IsNullOrEmpty(block.SymbolName) && block.IndexGroup == 0 && block.IndexOffset == 0) return null;
            return PlcMemoryChangeGate.Key(machineId, block);
        }
        catch (InvalidProtocolBufferException)
        {
            return null;
        }
    }

    /// <summary>Ingestion counters (null before the dispatcher started).</summary>
    public MqttIngestionStats? GetIngestionStats() => _dispatcher?.GetStats();

    /// <summary>
    /// The identity a payload claims must be the device of its topic (which the broker's ACL binds to the
    /// publishing connection). An empty payload identifier takes the topic's; any other mismatch is refused.
    /// Returns the identifier to process the payload under.
    /// </summary>
    public static string BindPayloadIdentity(string topicMachineId, string? payloadMachineId, string channel)
    {
        if (string.IsNullOrWhiteSpace(payloadMachineId)) return topicMachineId;
        if (string.Equals(MqttTopics.SanitizeIdentifier(payloadMachineId), topicMachineId, StringComparison.Ordinal)) return payloadMachineId.Trim();
        var claimed = payloadMachineId.Length > 200 ? Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(payloadMachineId, 200) + "..." : payloadMachineId;
        throw new PayloadIdentityMismatchException(
            $"{channel} payload names machine identifier '{claimed}' but was published on the topic of '{topicMachineId}'");
    }

    /// <summary>A payload claims another device than the topic it was published on.</summary>
    public sealed class PayloadIdentityMismatchException(string message) : Exception(message);

    /// <summary>Processes one queued message. Runs on a dispatcher worker; messages of one device never overlap.</summary>
    public async Task ProcessItemAsync(MqttIngestionItem item, CancellationToken cancellationToken)
    {
        var machineId = item.Lane;
        var channel = item.Channel;
        var topic = item.Topic;
        var payload = item.Payload;
        var callerAuthKey = item.CallerAuthKey;

        // Create a fresh scope per message so scoped services (EF, ITelemetryIngestionService) are isolated
        await using var scope = _scopeFactory.CreateAsyncScope();
        var ingestionService = scope.ServiceProvider.GetRequiredService<ITelemetryIngestionService>();

        try
        {
            switch (channel)
            {
                case MqttTopics.SystemInfoChannel:
                    {
                        var request = SystemInfoRequest.Parser.ParseFrom(payload);
                        request.MachineIdentifier = BindPayloadIdentity(machineId, request.MachineIdentifier, channel);
                        // Commands queued for this device go back on its commands topic; they count as delivered only
                        // when that publish succeeded (otherwise they stay queued for the next report).
                        var commandsTopic = MqttTopics.Commands(machineId);
                        var response = await ingestionService.ProcessSystemInfoAsync(request, callerAuthKey, item.ReceivedAt,
                            pending => PublishRawAsync(commandsTopic, pending.ToByteArray(), qos: 1, cancellationToken), cancellationToken);
                        if (response.Commands.Count > 0)
                        {
                            _logger.LogInformation("Dispatched {Count} commands to {MachineId} via topic {Topic}",
                                response.Commands.Count, machineId, commandsTopic);
                        }
                        break;
                    }

                case MqttTopics.PlcMemoryChannel:
                    {
                        if (TryReadPlcMemoryBatch(payload, out var memoryBatch))
                        {
                            memoryBatch.MachineIdentifier = BindPayloadIdentity(machineId, memoryBatch.MachineIdentifier, channel);
                            await ingestionService.ProcessPlcMemoryBatchAsync(memoryBatch, callerAuthKey, item.ReceivedAt, cancellationToken);
                        }
                        else
                        {
                            var memoryBlock = AdsPlcMemoryBlock.Parser.ParseFrom(payload);
                            await ingestionService.ProcessPlcMemoryAsync(machineId, memoryBlock, callerAuthKey, item.ReceivedAt, cancellationToken);
                        }
                        break;
                    }

                case MqttTopics.TelemetryChannel:
                    {
                        var batch = TelemetryBatchRequest.Parser.ParseFrom(payload);
                        batch.MachineIdentifier = BindPayloadIdentity(machineId, batch.MachineIdentifier, channel);
                        await ingestionService.ProcessTelemetryBatchAsync(batch, callerAuthKey, cancellationToken);
                        break;
                    }

                case MqttTopics.EventsChannel:
                    {
                        var ev = AgentEventMessage.Parser.ParseFrom(payload);
                        ev.MachineIdentifier = BindPayloadIdentity(machineId, ev.MachineIdentifier, channel);
                        await ingestionService.ProcessAgentEventAsync(ev, callerAuthKey, cancellationToken);
                        break;
                    }

                default:
                    _logger.LogWarning("Unrecognized MQTT subchannel: {Channel} on topic {Topic}", channel, topic);
                    break;
            }
        }
        catch (PayloadIdentityMismatchException ex)
        {
            _logger.LogWarning("Refusing MQTT message on {Topic}: {Reason}. Quarantining.", topic, ex.Message);
            await QuarantineAsync(scope.ServiceProvider, machineId, $"MQTT_{channel}", ex.Message, payload, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Failed to decode/process MQTT Protobuf message from topic {Topic}. Quarantining.", topic);
            await QuarantineAsync(scope.ServiceProvider, machineId, $"MQTT_{channel}", ex.Message, payload, cancellationToken);
        }
    }

    /// <summary>AGENTS.MD Rule 43: dead-letter quarantine of a message that could not be processed.</summary>
    private async Task QuarantineAsync(IServiceProvider services, string machineId, string ingestionChannel, string reason, byte[] payload, CancellationToken cancellationToken)
    {
        try
        {
            var dbFactory = services.GetRequiredService<IDbContextFactory<AppDbContext>>();
            await using var db = await dbFactory.CreateDbContextAsync(cancellationToken);
            var pc = await db.ClientPcs.WithMachineIdentifier(machineId).FirstOrDefaultAsync(cancellationToken);
            // Even a malformed first message adopts a pre-registered PC (security review r10 A3-5): the quarantine row is not
            // the claimant's.
            Heimdall.Infrastructure.Repositories.PendingOrganizationClaim.Adopt(pc);

            db.MalformedTelemetryRecords.Add(new MalformedTelemetryRecord
            {
                SourceIdentifier = machineId,
                IngestionChannel = ingestionChannel,
                ErrorReason = Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(reason, 2000) + MalformedTelemetryRecord.TruncationNote(payload.Length),
                RawPayload = MalformedTelemetryRecord.CapPayload(payload),
                OrganizationId = pc?.OrganizationId ?? string.Empty,
                QuarantinedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (Exception qEx)
        {
            _logger.LogError(qEx, "Failed to store malformed payload into quarantine record.");
        }
    }

    public async Task<bool> PublishCommandAsync(string machineIdentifier, ServerCommand command, CancellationToken cancellationToken = default)
    {
        var response = new SystemInfoResponse
        {
            Success = true,
            Message = "Server command dispatch"
        };
        response.Commands.Add(command);

        var topic = MqttTopics.Commands(machineIdentifier);
        return await PublishRawAsync(topic, response.ToByteArray(), qos: 1, cancellationToken);
    }

    public async Task<bool> PublishRawAsync(string topic, byte[] payload, int qos = 1, CancellationToken cancellationToken = default)
    {
        if (_mqttClient == null || !_mqttClient.IsConnected)
        {
            _logger.LogWarning("Cannot publish to {Topic}: MQTT client is not connected.", topic);
            return false;
        }

        await _publishLock.WaitAsync(cancellationToken);
        try
        {
            var qosLevel = qos switch
            {
                0 => MqttQualityOfServiceLevel.AtMostOnce,
                2 => MqttQualityOfServiceLevel.ExactlyOnce,
                _ => MqttQualityOfServiceLevel.AtLeastOnce
            };

            var message = new MqttApplicationMessageBuilder()
                .WithTopic(topic)
                .WithPayload(payload)
                .WithQualityOfServiceLevel(qosLevel)
                .Build();

            var result = await _mqttClient.PublishAsync(message, cancellationToken);
            return result.IsSuccess;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to publish MQTT message to topic {Topic}", topic);
            return false;
        }
        finally
        {
            _publishLock.Release();
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_mqttClient != null)
        {
            try
            {
                _mqttClient.ApplicationMessageReceivedAsync -= OnMessageReceivedAsync;
                if (_mqttClient.IsConnected)
                {
                    await _mqttClient.DisconnectAsync(cancellationToken: cancellationToken);
                }
            }
            catch (Exception ex)
            {
                // Host shutdown continues with the dispatcher and broker even when the DISCONNECT fails.
                _logger.LogDebug(ex, "Disconnecting the MQTT ingestion client on stop failed");
            }
        }

        if (_dispatcher != null)
        {
            try
            {
                // Let in-flight messages finish; anything still queued after this is lost (QoS 1 was already acknowledged).
                await _dispatcher.StopAsync(TimeSpan.FromSeconds(5));
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MQTT ingestion workers did not stop cleanly.");
            }
        }

        try
        {
            await _brokerService.StopAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            // Host shutdown must not fail on the embedded broker; its sockets close with the process.
            _logger.LogWarning(ex, "Stopping the embedded MQTT broker failed");
        }

        try
        {
            await base.StopAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            // The host's stop deadline passed while waiting for ExecuteAsync.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Exception encountered during MQTT Ingestion service shutdown.");
        }
    }

    public override void Dispose()
    {
        _publishLock.Dispose();
        _mqttClient?.Dispose();
        base.Dispose();
    }
}
