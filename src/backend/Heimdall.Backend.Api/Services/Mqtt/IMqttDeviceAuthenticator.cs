namespace Heimdall.Backend.Api.Services.Mqtt;

using System.Collections.Generic;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// The PKI and database side of the embedded broker's device authentication (security review r10 C-1): the TLS listener's
/// server certificate, the client-certificate checks, and the devices pinned to their certificate.
/// </summary>
public interface IMqttDeviceAuthenticator
{
    /// <summary>
    /// The TLS listener's server certificate with its private key: the configured PKCS#12 file, or one issued by the active
    /// Heimdall CA for the configured host names (reused, renewed before it expires). Throws when there is none (no
    /// Heimdall CA yet, unreadable file).
    /// </summary>
    Task<X509Certificate2> GetServerCertificateAsync(CancellationToken cancellationToken = default);

    /// <summary>Reloads the trusted CAs for <see cref="IsTrustedClientCertificate"/> when the cached copy is older than a minute.</summary>
    Task RefreshTrustAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// The TLS handshake's check (synchronous, cached trust store): the certificate is time-valid, chains to a trusted CA
    /// and was issued directly by a Heimdall CA, and binds a device (<c>MqttDeviceCertificate</c>). Registry, revocation
    /// and organisation follow in <see cref="CheckCertificateAsync"/> before the CONNECT is accepted.
    /// </summary>
    bool IsTrustedClientCertificate(X509Certificate2 certificate, IEnumerable<X509Certificate2>? intermediates, out string? reason);

    /// <summary>
    /// The full check of a client certificate at CONNECT: device identity in the certificate, chain to the Heimdall CA,
    /// registered and not revoked in the certificate registry, and bound to its device: a certificate an organisation
    /// issued is accepted only for a device that is that organisation's client PC (the one it was issued for, when it names
    /// one); a platform certificate for any device.
    /// </summary>
    Task<MqttDeviceCertificateCheck> CheckCertificateAsync(X509Certificate2 certificate, CancellationToken cancellationToken = default);

    /// <summary>Whether <paramref name="machineIdentifier"/> has connected with a device certificate before (database).</summary>
    Task<bool> IsPinnedAsync(string machineIdentifier, CancellationToken cancellationToken = default);

    /// <summary>The in-memory copy of the pins (loaded at start, updated by <see cref="PinAsync"/>), for synchronous checks.</summary>
    bool IsPinnedCached(string machineIdentifier);

    /// <summary>Records that <paramref name="machineIdentifier"/> connected with the certificate <paramref name="thumbprint"/>.</summary>
    Task PinAsync(string machineIdentifier, string thumbprint, CancellationToken cancellationToken = default);

    /// <summary>Loads the pins into memory (at broker start).</summary>
    Task LoadPinsAsync(CancellationToken cancellationToken = default);

    /// <summary>Devices pinned to a certificate, and client PCs seen recently that are not (still on the shared key).</summary>
    Task<MqttDevicePinCounts> CountAsync(CancellationToken cancellationToken = default);
}

/// <summary>Migration progress of the fleet.</summary>
/// <param name="PinnedDevices">Devices that have connected with a device certificate.</param>
/// <param name="UnpinnedRecentDevices">Client PCs online within <see cref="RecentDays"/> days that never connected with one.</param>
/// <param name="RecentDays">The window of <see cref="UnpinnedRecentDevices"/>.</param>
public sealed record MqttDevicePinCounts(int PinnedDevices, int UnpinnedRecentDevices, int RecentDays);
