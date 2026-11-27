namespace Heimdall.Backend.Api.Services.Mqtt;

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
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
    private readonly IMqttDeviceAuthenticator? _deviceAuthenticator;
    private readonly MqttDeviceAuthenticationSettings _deviceAuthentication;
    private readonly IMqttDeviceCertificateRenewal? _certificateRenewal;

    /// <summary>Session item: how the agent session authenticated (<see cref="MqttDeviceCredential"/>).</summary>
    public const string CredentialSessionItemKey = "heimdall.mqtt.credential";

    /// <summary>Session item: the client certificate (DER) a certificate session authenticated with.</summary>
    public const string CertificateSessionItemKey = "heimdall.mqtt.certificate";

    private MqttServer? _server;
    private PacketSizeLimitedTcpServerAdapter? _tcpAdapter;
    private PacketSizeLimitedTcpServerAdapter? _tlsAdapter;

    /// <summary>How long a client has for the TLS handshake on the TLS listener.</summary>
    public static readonly TimeSpan TlsHandshakeTimeout = TimeSpan.FromSeconds(10);

    // Credential of every admitted agent session (by client id), for the migration status.
    private readonly ConcurrentDictionary<string, (MqttDeviceCredential Credential, string Device)> _sessionCredentials = new(StringComparer.Ordinal);
    // Devices that connected with the shared key since start (bounded: the status reports the count, not the list).
    private readonly ConcurrentDictionary<string, byte> _sharedKeyDevices = new(StringComparer.Ordinal);
    private const int MaxTrackedSharedKeyDevices = 100_000;
    private long _refusedConnections;

    /// <summary>Packet limit of the backend's own client: the MQTT protocol maximum (256 MiB).</summary>
    public const int BackendMaxPacketSize = 268_435_455;

    /// <summary>Connections closed since start because a packet exceeded <see cref="MqttOptions.MaxPacketSizeBytes"/>.</summary>
    public long OversizedPackets => (_tcpAdapter?.OversizedPackets ?? 0) + (_tlsAdapter?.OversizedPackets ?? 0);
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

    /// <param name="deviceAuthenticator">
    /// PKI and pin store of the device authentication; without it (tests of other broker features) the TLS listener stays
    /// off and no device counts as pinned.
    /// </param>
    /// <param name="certificateRenewal">Renews device certificates on the devices' own request; without it renewal requests are refused.</param>
    public MqttBrokerService(
        ILogger<MqttBrokerService> logger,
        IOptions<MqttOptions> options,
        IConfiguration configuration,
        IHostEnvironment environment,
        IMqttDeviceAuthenticator? deviceAuthenticator = null,
        IMqttDeviceCertificateRenewal? certificateRenewal = null)
    {
        _certificateRenewal = certificateRenewal;
        _logger = logger;
        _options = options.Value;
        _configuration = configuration;
        _environment = environment;
        _deviceAuthenticator = deviceAuthenticator;
        _deviceAuthentication = MqttDeviceAuthenticationSettings.Resolve(_options, configuration);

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

            // MQTTnet's server has no maximum packet size: the adapter enforces it on the read side. In CertificateOnly the plain
            // listener admits only the backend's own in-process ingestion client, which dials loopback: it listens on loopback
            // only, so the port is not reachable from the network at all (an external broker runs without this listener).
            _tcpAdapter = new PacketSizeLimitedTcpServerAdapter(_options.MaxPacketSizeBytes, _logger,
                bindAddress: _deviceAuthentication.Mode == MqttDeviceAuthenticationMode.CertificateOnly ? System.Net.IPAddress.Loopback : null);
            var adapters = new List<IMqttServerAdapter> { _tcpAdapter };
            if (_deviceAuthenticator is { } authenticator && _deviceAuthentication.TlsPort > 0)
            {
                // The server certificate is fetched per handshake (cached, renewed); a missing Heimdall CA fails handshakes, not the start.
                _tlsAdapter = new PacketSizeLimitedTcpServerAdapter(_options.MaxPacketSizeBytes, _logger, new MqttTlsListenerOptions(
                    _deviceAuthentication.TlsPort,
                    authenticator.GetServerCertificateAsync,
                    authenticator.RefreshTrustAsync,
                    ValidateClientCertificate,
                    TlsHandshakeTimeout));
                adapters.Add(_tlsAdapter);
                await authenticator.LoadPinsAsync(cancellationToken);
            }
            _server = serverFactory.CreateMqttServer(serverOptions, adapters);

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
            LogDeviceAuthenticationAtStart();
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
        _sessionCredentials.TryRemove(args.ClientId, out _);
        _logger.LogInformation("MQTT Client disconnected: {ClientId} (Type: {Type})", args.ClientId, args.DisconnectType);
        return Task.CompletedTask;
    }

    private async Task OnValidatingConnectionAsync(ValidatingConnectionEventArgs args)
    {
        var listener = _tlsAdapter?.Owns(args.ChannelAdapter) == true ? MqttListenerKind.Tls : MqttListenerKind.Plain;

        // The backend's ingestion client: only on the plain listener with the per-process secret, never with the agent key.
        if (string.Equals(args.UserName, MqttUserNames.BackendUserName, StringComparison.Ordinal) && listener == MqttListenerKind.Plain)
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
                Interlocked.Increment(ref _refusedConnections);
            }
            return;
        }

        MqttDeviceAuthenticationDecision decision;
        string? thumbprint = null;
        byte[]? certificateDer = null;
        try
        {
            MqttDeviceCertificateCheck? certificate = null;
            var keyDecision = AgentKeyDecision.RejectedBadCredentials;
            var pinned = false;
            if (listener == MqttListenerKind.Tls)
            {
                using var clientCertificate = args.ClientCertificate is { } presented ? X509CertificateLoader.LoadCertificate(presented.RawData) : null;
                thumbprint = clientCertificate?.Thumbprint;
                certificateDer = clientCertificate?.RawData;
                certificate = clientCertificate == null || _deviceAuthenticator == null
                    ? null
                    : await _deviceAuthenticator.CheckCertificateAsync(clientCertificate);
            }
            else
            {
                keyDecision = AgentKeyPolicy.Decide(_configuration[AgentCredentials.KeyEnvironmentVariable], args.Password, _environment.IsDevelopmentOrTest());
                if (_deviceAuthentication.Mode == MqttDeviceAuthenticationMode.CertificateOrSharedKey && _deviceAuthenticator != null
                    && MqttUserNames.TryParseAgentUserName(args.UserName, out var named) && keyDecision is AgentKeyDecision.Accepted or AgentKeyDecision.AcceptedDevelopmentBypass)
                {
                    pinned = await _deviceAuthenticator.IsPinnedAsync(named);
                }
            }

            decision = MqttDeviceAuthenticationPolicy.Decide(new MqttDeviceAuthenticationRequest(
                _deviceAuthentication.Mode, listener, args.UserName, keyDecision, certificate, pinned, _options.RequireAgentIdentity));
            if (decision.Admitted && decision.Credential == MqttDeviceCredential.Certificate && thumbprint != null)
            {
                await _deviceAuthenticator!.PinAsync(decision.Identity!.MachineTopicId!, thumbprint);
                await DisconnectSharedKeySessionsAsync(decision.Identity!.MachineTopicId!);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The certificate registry or the pins could not be read: refuse (fail closed); the agent retries.
            _logger.LogError(ex, "Rejecting MQTT connection from ClientId={ClientId}: device authentication is unavailable", args.ClientId);
            args.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.ServerUnavailable;
            Interlocked.Increment(ref _refusedConnections);
            return;
        }

        if (!decision.Admitted)
        {
            _logger.LogWarning("Rejecting MQTT connection from ClientId={ClientId} on the {Listener} listener: {Reason}",
                args.ClientId, listener, decision.Reason);
            args.ReasonCode = decision.ReasonCode;
            Interlocked.Increment(ref _refusedConnections);
            return;
        }

        if (decision.Credential is { } credential) _sessionCredentials[args.ClientId] = (credential, decision.Identity!.MachineTopicId!);
        // A certificate connection of the same device may have pinned it since the pin was read: it marks the pin in memory
        // before it closes the device's shared-key sessions, so a session registered too late for that sees the pin here.
        if (decision.Credential == MqttDeviceCredential.SharedKey && IsPinned(decision.Identity!.MachineTopicId!))
        {
            _sessionCredentials.TryRemove(args.ClientId, out _);
            _logger.LogWarning("Rejecting MQTT connection from ClientId={ClientId}: device {Device} was pinned to its certificate meanwhile", args.ClientId, decision.Identity.MachineTopicId);
            args.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.NotAuthorized;
            Interlocked.Increment(ref _refusedConnections);
            return;
        }

        args.SessionItems[MqttClientIdentity.SessionItemKey] = decision.Identity!;
        if (decision.Credential is { } sessionCredential) args.SessionItems[CredentialSessionItemKey] = sessionCredential;
        if (decision.Credential == MqttDeviceCredential.Certificate && certificateDer != null) args.SessionItems[CertificateSessionItemKey] = certificateDer;
        args.ReasonCode = MQTTnet.Protocol.MqttConnectReasonCode.Success;
        if (decision.Credential == MqttDeviceCredential.SharedKey)
        {
            if (_sharedKeyDevices.Count < MaxTrackedSharedKeyDevices) _sharedKeyDevices.TryAdd(decision.Identity!.MachineTopicId!, 0);
            _logger.LogWarning("MQTT ClientId={ClientId}: {Warning}", args.ClientId, decision.Reason);
        }
        else if (decision.Identity!.Kind == MqttClientKind.LegacyAgent)
        {
            _logger.LogWarning("MQTT ClientId={ClientId}: {Warning}", args.ClientId, decision.Reason);
        }
    }

    /// <summary>
    /// Ends the shared-key sessions of a device that has just connected with its certificate: whoever held one is not
    /// necessarily the device, and the pin refuses them from now on.
    /// </summary>
    private async Task DisconnectSharedKeySessionsAsync(string machineTopicId)
    {
        var stale = _sessionCredentials.Where(s => s.Value.Credential == MqttDeviceCredential.SharedKey && string.Equals(s.Value.Device, machineTopicId, StringComparison.Ordinal))
            .Select(s => s.Key).ToHashSet(StringComparer.Ordinal);
        if (stale.Count == 0 || _server == null) return;
        foreach (var client in await _server.GetClientsAsync())
        {
            if (!stale.Contains(client.Id)) continue;
            _logger.LogWarning("MQTT: closing shared-key session {ClientId} of device {Device}, which now connects with its device certificate", client.Id, machineTopicId);
            await client.DisconnectAsync(new MqttServerClientDisconnectOptions { ReasonCode = MQTTnet.Protocol.MqttDisconnectReasonCode.NotAuthorized });
        }
    }

    /// <summary>The TLS handshake's check of a client certificate (cached trust store); the full check follows at CONNECT.</summary>
    private bool ValidateClientCertificate(X509Certificate2 certificate, IReadOnlyList<X509Certificate2> intermediates)
    {
        if (_deviceAuthenticator == null) return false;
        if (_deviceAuthenticator.IsTrustedClientCertificate(certificate, intermediates, out var reason)) return true;
        _logger.LogWarning("MQTT TLS client certificate {Subject} ({Thumbprint}) refused: {Reason}", certificate.Subject, certificate.Thumbprint, reason);
        return false;
    }

    /// <summary>The device-authentication state for the admin status endpoint.</summary>
    public MqttDeviceAuthenticationStatus DeviceAuthenticationStatus => new(
        _deviceAuthentication.Mode,
        _tlsAdapter != null && IsRunning,
        _tlsAdapter?.Port ?? _deviceAuthentication.TlsPort,
        _sessionCredentials.Values.Count(c => c.Credential == MqttDeviceCredential.Certificate),
        _sessionCredentials.Values.Count(c => c.Credential == MqttDeviceCredential.SharedKey),
        _sharedKeyDevices.Count,
        Interlocked.Read(ref _refusedConnections),
        _tlsAdapter?.FailedHandshakes ?? 0);

    /// <summary>The address the plain listener is bound to (after start): loopback in <c>CertificateOnly</c>.</summary>
    public System.Net.IPAddress? PlainListenerAddress => _tcpAdapter?.BoundAddress;

    /// <summary>The port the TLS listener is bound to (after start), or 0 when it is off.</summary>
    public int TlsPort => _tlsAdapter?.Port ?? 0;

    private void LogDeviceAuthenticationAtStart()
    {
        if (_tlsAdapter != null)
        {
            _logger.LogInformation("MQTT TLS listener on port {Port}: device certificates of the Heimdall CA (host names {HostNames}{Source})",
                _deviceAuthentication.TlsPort, string.Join(", ", _deviceAuthentication.TlsHostNames),
                _deviceAuthentication.TlsCertificatePath != null ? $", server certificate from {_deviceAuthentication.TlsCertificatePath}" : string.Empty);
            if (_deviceAuthentication.TlsCertificatePath == null && !_deviceAuthentication.TlsHostNamesConfigured && !_environment.IsDevelopmentOrTest())
            {
                _logger.LogWarning("MQTT_TLS_HOSTNAMES is not set: the broker certificate names only {HostNames}; agents that dial another host name refuse it. Set MQTT_TLS_HOSTNAMES to the names agents use.",
                    string.Join(", ", _deviceAuthentication.TlsHostNames));
            }
        }
        else if (_deviceAuthentication.Mode == MqttDeviceAuthenticationMode.CertificateOnly)
        {
            _logger.LogError("MQTT_DEVICE_AUTHENTICATION=CertificateOnly without a TLS listener (MQTT_TLS_PORT=0): no agent can connect.");
        }

        if (_deviceAuthentication.Mode == MqttDeviceAuthenticationMode.CertificateOnly)
        {
            _logger.LogInformation("MQTT device authentication: CertificateOnly; port {Port} listens on {Address} only and admits only the backend's own client.",
                _options.EmbeddedBrokerPort, _tcpAdapter?.BoundAddress);
        }

        if (_deviceAuthenticator is not { } authenticator) return;
        _ = Task.Run(async () =>
        {
            try
            {
                var counts = await authenticator.CountAsync();
                if (_deviceAuthentication.Mode == MqttDeviceAuthenticationMode.CertificateOrSharedKey)
                {
                    _logger.LogWarning("MQTT device authentication: CertificateOrSharedKey (migration). {Pinned} device(s) connect with a device certificate; " +
                                       "{Unpinned} client PC(s) seen in the last {Days} days have never done so and rely on the shared agent key. " +
                                       "Switch to MQTT_DEVICE_AUTHENTICATION=CertificateOnly once that count is 0.",
                        counts.PinnedDevices, counts.UnpinnedRecentDevices, counts.RecentDays);
                }
                else
                {
                    _logger.LogInformation("MQTT device authentication: CertificateOnly. {Pinned} device(s) have connected with a device certificate; " +
                                           "{Unpinned} client PC(s) seen in the last {Days} days never have and cannot connect until they get one.",
                        counts.PinnedDevices, counts.UnpinnedRecentDevices, counts.RecentDays);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "MQTT device authentication: could not count the devices still on the shared agent key");
            }
        }, CancellationToken.None);
    }

    private static MqttClientIdentity? IdentityOf(System.Collections.IDictionary? sessionItems) =>
        sessionItems?[MqttClientIdentity.SessionItemKey] as MqttClientIdentity;

    /// <summary>
    /// Topic ACL for publishes, including last wills (the broker dispatches a will through the same
    /// interceptor with the session of the client that left it). A refused publish is dropped and the
    /// client disconnected.
    /// </summary>
    private async Task OnInterceptingPublishAsync(InterceptingPublishEventArgs args)
    {
        // Messages the server injects itself carry no client.
        if (string.IsNullOrEmpty(args.ClientId)) return;

        var identity = IdentityOf(args.SessionItems);
        // Agents never leave retained messages (security review r10 C-2): the broker would keep every one in memory
        // without a limit and replay it to the ingestion client on each (re)subscription. No agent publish or will needs
        // retain; the backend's own client is exempt.
        var retainedByAgent = args.ApplicationMessage?.Retain == true && identity?.Kind != MqttClientKind.Backend;
        if (!retainedByAgent && MqttTopicAuthorization.IsCertificateRenewalTopic(args.ApplicationMessage?.Topic)
            && MqttTopicAuthorization.MayRequestCertificateRenewal(identity, args.SessionItems?[CredentialSessionItemKey] as MqttDeviceCredential?, args.ApplicationMessage?.Topic)
            && args.SessionItems?[CertificateSessionItemKey] is byte[] sessionCertificate)
        {
            await HandleCertificateRenewalAsync(args, identity!, sessionCertificate);
            return;
        }
        if (!retainedByAgent && MqttTopicAuthorization.MayPublish(identity, args.ApplicationMessage?.Topic, IsPinned)) return;

        args.ProcessPublish = false;
        args.CloseConnection = true;
        args.Response.ReasonCode = MQTTnet.Protocol.MqttPubAckReasonCode.NotAuthorized;
        Interlocked.Increment(ref _refusedPublishes);
        _logger.LogWarning("MQTT publish refused: client {ClientId} (device {Device}) may not publish {Retained}on {Topic}; disconnecting it",
            args.ClientId, identity?.MachineTopicId ?? identity?.Kind.ToString() ?? "unknown", retainedByAgent ? "a retained message " : string.Empty, args.ApplicationMessage?.Topic);
    }

    /// <summary>
    /// A certificate session's renewal request: handled here and never forwarded (no subscriber reads a request). The
    /// PUBACK carries the outcome for MQTT 5 clients; the certificate itself travels as a signed configuration update with
    /// the device's next command delivery.
    /// </summary>
    private async Task HandleCertificateRenewalAsync(InterceptingPublishEventArgs args, MqttClientIdentity identity, byte[] sessionCertificate)
    {
        args.ProcessPublish = false;
        if (_certificateRenewal == null)
        {
            args.Response.ReasonCode = MQTTnet.Protocol.MqttPubAckReasonCode.ImplementationSpecificError;
            _logger.LogWarning("MQTT device {Device} asked to renew its certificate, but renewal is not available in this backend", identity.MachineTopicId);
            return;
        }

        MqttDeviceCertificateRenewalResult result;
        try
        {
            result = await _certificateRenewal.RenewAsync(identity.MachineTopicId!, sessionCertificate, args.ApplicationMessage!.Payload.ToArray(), args.CancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "MQTT device {Device}: certificate renewal failed", identity.MachineTopicId);
            result = MqttDeviceCertificateRenewalResult.Refused(MqttDeviceCertificateRenewalStatus.Unavailable, ex.Message);
        }

        args.Response.ReasonCode = result.Status switch
        {
            MqttDeviceCertificateRenewalStatus.Issued => MQTTnet.Protocol.MqttPubAckReasonCode.Success,
            MqttDeviceCertificateRenewalStatus.RateLimited => MQTTnet.Protocol.MqttPubAckReasonCode.QuotaExceeded,
            MqttDeviceCertificateRenewalStatus.NotAuthorized => MQTTnet.Protocol.MqttPubAckReasonCode.NotAuthorized,
            MqttDeviceCertificateRenewalStatus.InvalidRequest => MQTTnet.Protocol.MqttPubAckReasonCode.PayloadFormatInvalid,
            _ => MQTTnet.Protocol.MqttPubAckReasonCode.ImplementationSpecificError
        };
        if (result.Reason != null) args.Response.ReasonString = result.Reason;
        // A session whose certificate was revoked or expired since it connected does not go on either.
        if (result.Status == MqttDeviceCertificateRenewalStatus.NotAuthorized) args.CloseConnection = true;
    }

    /// <summary>Topic ACL for subscriptions: an agent subscribes only to its own command topic.</summary>
    private Task OnInterceptingSubscriptionAsync(InterceptingSubscriptionEventArgs args)
    {
        var identity = IdentityOf(args.SessionItems);
        if (MqttTopicAuthorization.MaySubscribe(identity, args.TopicFilter?.Topic, IsPinned)) return Task.CompletedTask;

        args.ProcessSubscription = false;
        args.Response.ReasonCode = MQTTnet.Protocol.MqttSubscribeReasonCode.NotAuthorized;
        Interlocked.Increment(ref _refusedSubscriptions);
        _logger.LogWarning("MQTT subscription refused: client {ClientId} (device {Device}) may not subscribe to {Topic}",
            args.ClientId, identity?.MachineTopicId ?? identity?.Kind.ToString() ?? "unknown", args.TopicFilter?.Topic);
        return Task.CompletedTask;
    }

    /// <summary>A legacy session (no device binding) may not use the topics of a device pinned to its certificate.</summary>
    private bool IsPinned(string machineTopicId) => _deviceAuthenticator?.IsPinnedCached(machineTopicId) == true;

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
