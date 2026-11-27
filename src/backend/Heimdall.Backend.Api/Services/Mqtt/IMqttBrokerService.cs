namespace Heimdall.Backend.Api.Services.Mqtt;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Service governing an embedded high-performance MQTT server/broker within the Heimdall Backend.
/// Enables edge nodes and simulators to connect directly without mandatory external broker dependencies.
/// </summary>
public interface IMqttBrokerService : IAsyncDisposable
{
    /// <summary>
    /// Whether the embedded MQTT broker is currently running and accepting connections.
    /// </summary>
    bool IsRunning { get; }

    /// <summary>
    /// The port the embedded broker is listening on.
    /// </summary>
    int Port { get; }

    /// <summary>
    /// Number of connected MQTT clients.
    /// </summary>
    int ConnectedClientsCount { get; }

    /// <summary>
    /// Password the backend's own ingestion client presents as <c>heimdall_backend</c> to the embedded broker
    /// (a per-process secret); null while the embedded broker is not running.
    /// </summary>
    string? InternalClientPassword { get; }

    /// <summary>Device authentication: mode, TLS listener, sessions by credential, refusals (security review r10 C-1).</summary>
    MqttDeviceAuthenticationStatus DeviceAuthenticationStatus { get; }

    /// <summary>
    /// Starts the embedded MQTT broker if enabled in configuration.
    /// </summary>
    Task StartAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Gracefully stops the embedded MQTT broker.
    /// </summary>
    Task StopAsync(CancellationToken cancellationToken = default);
}

/// <summary>The embedded broker's device-authentication state (admin status endpoint).</summary>
/// <param name="Mode">The configured mode.</param>
/// <param name="TlsListening">Whether the TLS listener for device certificates runs.</param>
/// <param name="TlsPort">Its port.</param>
/// <param name="CertificateSessions">Agent sessions connected with a device certificate now.</param>
/// <param name="SharedKeySessions">Agent sessions connected with the shared agent key now.</param>
/// <param name="SharedKeyDevicesSinceStart">Distinct devices that connected with the shared key since the backend started.</param>
/// <param name="RefusedConnections">Connections refused since start (wrong key, refused certificate, pinned device, mode).</param>
/// <param name="FailedTlsHandshakes">TLS handshakes refused since start (no or an untrusted client certificate, timeout).</param>
public sealed record MqttDeviceAuthenticationStatus(
    Heimdall.Contracts.Mqtt.MqttDeviceAuthenticationMode Mode,
    bool TlsListening,
    int TlsPort,
    int CertificateSessions,
    int SharedKeySessions,
    int SharedKeyDevicesSinceStart,
    long RefusedConnections,
    long FailedTlsHandshakes);
