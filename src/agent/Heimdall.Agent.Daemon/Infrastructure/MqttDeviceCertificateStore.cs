namespace Heimdall.Agent.Daemon.Infrastructure;

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Heimdall.Agent.Daemon.Infrastructure.Identity;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Heimdall.Agent.Daemon.Infrastructure.Security;
using Heimdall.Contracts.Mqtt;
using Heimdall.Contracts.Security;
using Microsoft.Extensions.Logging;

/// <summary>
/// The agent's MQTT device certificate (security review r10 C-1): a key pair generated on this host, which never leaves it,
/// and the certificate the Heimdall CA issued for it. On first use the agent writes, in <c>&lt;state&gt;/mqtt</c>:
/// <list type="bullet">
/// <item><c>device-key.pem</c>: the RSA private key, readable only by the service account and administrators
/// (<see cref="RestrictedFile"/>);</item>
/// <item><c>device.csr</c>: a certificate signing request naming this device (<c>urn:heimdall:machine:&lt;id&gt;</c>), for
/// <c>POST /api/v1/CertificateManagement/mqtt-device</c>, which issues the certificate and sends it back to the agent as
/// <c>MqttClientCertificatePem</c> in a signed configuration update.</item>
/// </list>
/// The certificate comes from <c>MqttClientCertificatePem</c> or from <c>device.crt</c> next to the key (copied by hand;
/// also used when the pushed one is unusable, e.g. expired, which is how an expired device is enrolled again). It
/// is used only when it matches the key, names this device and is time-valid; otherwise the agent says why and connects as
/// before (shared agent key) when its configuration allows that.
/// <para>
/// Renewal (<see cref="CreateRenewalRequest"/>): a fresh key is generated in <c>renewal-key.pem</c> and its request sent over
/// the certificate session; the old key stays in use. When the renewed certificate arrives it matches the renewal key and is
/// used for the next connection; only after that connection worked (<see cref="ConnectionSucceeded"/>) does the renewal key
/// replace <c>device-key.pem</c>. The certificate of the last connection that worked is kept in <c>connected.crt</c>: if
/// the renewed certificate cannot connect (<see cref="ConnectionFailed"/>), or the pushed certificate is unusable, the agent
/// goes on with that one and the old key until it expires.
/// </para>
/// </summary>
public sealed class MqttDeviceCertificateStore
{
    private readonly string _directory;
    private readonly Func<string> _machineIdentifier;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private string? _announcedRequest;
    private string? _lastProblem;
    private readonly System.Collections.Generic.HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="stateDirectory">The agent's state directory (<see cref="AgentPaths.StateDirectory"/>).</param>
    /// <param name="machineIdentifier">This device's machine identifier.</param>
    /// <param name="logger">Where the request location and certificate problems are reported.</param>
    public MqttDeviceCertificateStore(string stateDirectory, Func<string> machineIdentifier, ILogger logger)
    {
        _directory = Path.Combine(stateDirectory, "mqtt");
        _machineIdentifier = machineIdentifier;
        _logger = logger;
    }

    /// <summary>The private key file.</summary>
    public string KeyPath => Path.Combine(_directory, "device-key.pem");

    /// <summary>The certificate signing request (public data).</summary>
    public string RequestPath => Path.Combine(_directory, "device.csr");

    /// <summary>A certificate copied here by hand (alternative to <c>MqttClientCertificatePem</c>).</summary>
    public string CertificatePath => Path.Combine(_directory, "device.crt");

    /// <summary>The key of a renewal in progress (its certificate has not connected yet).</summary>
    public string RenewalKeyPath => Path.Combine(_directory, "renewal-key.pem");

    /// <summary>The signing request of a renewal in progress (public data).</summary>
    public string RenewalRequestPath => Path.Combine(_directory, "renewal.csr");

    /// <summary>The certificate of the last connection that worked (fallback while a renewed one does not).</summary>
    public string LastConnectedPath => Path.Combine(_directory, "connected.crt");

    /// <summary>
    /// Creates the key and the signing request when there is no key yet (idempotent), and logs once per process where the
    /// request is and the SHA-256 fingerprint of its public key, which the operator compares with the issued certificate.
    /// Returns the request PEM, or null when it cannot be written (logged).
    /// </summary>
    public string? EnsureRequest()
    {
        lock (_gate)
        {
            try
            {
                using var key = LoadOrCreateKey();
                var machineIdentifier = _machineIdentifier();
                var pem = BuildRequest(key, machineIdentifier).CreateSigningRequestPem();
                if (!File.Exists(RequestPath) || File.ReadAllText(RequestPath) != pem)
                {
                    AtomicFile.Write(RequestPath, Encoding.ASCII.GetBytes(pem), keepPreviousAsBackup: false);
                }

                var fingerprint = Fingerprint(key);
                if (_announcedRequest != fingerprint)
                {
                    _announcedRequest = fingerprint;
                    _logger.LogWarning("No MQTT device certificate yet: the signing request for this device ({MachineIdentifier}) is in {RequestPath} " +
                                       "(public key SHA-256 {Fingerprint}). Issue it with POST /api/v1/CertificateManagement/mqtt-device; the agent switches to it " +
                                       "when the certificate arrives. Until then it connects with the shared agent key if its configuration allows that.",
                        machineIdentifier, RequestPath, fingerprint);
                }
                return pem;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                _logger.LogWarning("Cannot prepare the MQTT device certificate request in {Directory}: {Error}", _directory, ex.Message);
                return null;
            }
        }
    }

    /// <summary>
    /// The device certificate with its private key, or null and the reason when there is none that can be used:
    /// no key or certificate yet, a certificate for another key or another device, outside its validity. A renewed
    /// certificate is paired with the renewal key; when the configured certificate cannot be used (or failed to connect),
    /// the certificate of the last connection that worked is used with the current key while it is valid.
    /// </summary>
    /// <param name="certificatePem">The pushed <c>MqttClientCertificatePem</c> (leaf first, chain after it), or null.</param>
    /// <param name="now">The current time.</param>
    /// <param name="reason">Why there is no usable certificate; null when there simply is none yet.</param>
    public X509Certificate2? TryLoad(string? certificatePem, DateTime now, out string? reason)
    {
        reason = null;
        lock (_gate)
        {
            try
            {
                var pem = !string.IsNullOrWhiteSpace(certificatePem) ? certificatePem
                    : File.Exists(CertificatePath) ? File.ReadAllText(CertificatePath) : null;
                var primary = pem == null ? null : TryLoadCandidate(pem, now, allowRenewalKey: true, out reason);
                if (primary != null)
                {
                    _lastProblem = null;
                    return primary;
                }

                // A certificate copied by hand (re-enrolment of a device whose pushed certificate expired) beats the pushed one.
                if (!string.IsNullOrWhiteSpace(certificatePem) && File.Exists(CertificatePath))
                {
                    var copied = TryLoadCandidate(File.ReadAllText(CertificatePath), now, allowRenewalKey: true, out _);
                    if (copied != null)
                    {
                        _lastProblem = null;
                        reason = null;
                        return copied;
                    }
                }

                if (File.Exists(LastConnectedPath))
                {
                    var fallback = TryLoadCandidate(File.ReadAllText(LastConnectedPath), now, allowRenewalKey: false, out var fallbackProblem);
                    if (fallback != null)
                    {
                        if (reason != null) Report($"{reason}; the agent goes on with the certificate of its last connection ({fallback.Thumbprint})");
                        reason = null;
                        return fallback;
                    }
                    if (pem == null) reason = fallbackProblem;
                }

                return reason == null ? null : Report(reason);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
            {
                reason = $"the device certificate could not be loaded ({ex.GetType().Name}: {ex.Message})";
                return Report(reason);
            }
        }
    }

    private X509Certificate2? TryLoadCandidate(string pem, DateTime now, bool allowRenewalKey, out string? reason)
    {
        reason = null;
        if (!File.Exists(KeyPath) && !(allowRenewalKey && File.Exists(RenewalKeyPath)))
        {
            reason = $"a device certificate is configured but its key {KeyPath} is missing (the certificate belongs to a key that never left another installation)";
            return null;
        }

        var leaf = CertificateChainValidator.ParsePemBundle(pem).FirstOrDefault();
        if (leaf == null)
        {
            reason = "the device certificate is not a PEM certificate";
            return null;
        }

        using (leaf)
        {
            if (_failed.Contains(leaf.Thumbprint))
            {
                reason = $"the renewed device certificate {leaf.Thumbprint} could not connect";
                return null;
            }

            using var certificateKey = leaf.GetRSAPublicKey();
            var publicKey = certificateKey?.ExportSubjectPublicKeyInfo();
            RSA? key = null;
            foreach (var path in allowRenewalKey ? new[] { RenewalKeyPath, KeyPath } : new[] { KeyPath })
            {
                if (publicKey == null || !File.Exists(path)) continue;
                var candidate = RSA.Create();
                candidate.ImportFromPem(File.ReadAllText(path));
                if (candidate.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(publicKey))
                {
                    key = candidate;
                    break;
                }
                candidate.Dispose();
            }

            using (key)
            {
                if (key == null)
                {
                    reason = $"the device certificate {leaf.Thumbprint} was issued for another key than {KeyPath}";
                    return null;
                }

                var named = MqttDeviceCertificate.TryReadMachineIdentifier(leaf, out var identityProblem);
                if (named == null || !string.Equals(named, _machineIdentifier(), StringComparison.Ordinal))
                {
                    reason = named == null ? $"the device certificate {leaf.Thumbprint} is no device certificate: {identityProblem}"
                        : $"the device certificate {leaf.Thumbprint} names device '{named}', not this one ('{_machineIdentifier()}')";
                    return null;
                }

                if (now < leaf.NotBefore || now > leaf.NotAfter)
                {
                    reason = $"the device certificate {leaf.Thumbprint} is valid from {leaf.NotBefore:u} to {leaf.NotAfter:u}";
                    return null;
                }

                using var withKey = leaf.CopyWithPrivateKey(key);
                // Schannel (Windows) cannot use an ephemeral key for client authentication; a PKCS#12 round trip gives it one.
                return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
            }
        }
    }

    /// <summary>
    /// The signing request of a renewal: a fresh key in <see cref="RenewalKeyPath"/> (created once per renewal, kept until
    /// its certificate has connected) and a request naming this device. The current key stays in use meanwhile. Null when
    /// it cannot be written (logged).
    /// </summary>
    public string? CreateRenewalRequest()
    {
        lock (_gate)
        {
            try
            {
                RSA? key = null;
                if (File.Exists(RenewalKeyPath))
                {
                    key = RSA.Create();
                    key.ImportFromPem(File.ReadAllText(RenewalKeyPath));
                    // A promotion interrupted between writing the key and deleting the renewal key: start a fresh one.
                    if (File.Exists(KeyPath) && SamePublicKey(key, File.ReadAllText(KeyPath)))
                    {
                        key.Dispose();
                        key = null;
                    }
                }
                if (key == null)
                {
                    key = RSA.Create(2048);
                    Directory.CreateDirectory(_directory);
                    RestrictedFile.Write(RenewalKeyPath, Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()));
                    _logger.LogInformation("MQTT device certificate renewal: new key generated in {Path} (public key SHA-256 {Fingerprint})", RenewalKeyPath, Fingerprint(key));
                }

                using (key)
                {
                    var pem = BuildRequest(key, _machineIdentifier()).CreateSigningRequestPem();
                    AtomicFile.Write(RenewalRequestPath, Encoding.ASCII.GetBytes(pem), keepPreviousAsBackup: false);
                    return pem;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                _logger.LogWarning("Cannot prepare the MQTT device certificate renewal in {Directory}: {Error}", _directory, ex.Message);
                return null;
            }
        }
    }

    /// <summary>
    /// A connection with <paramref name="certificate"/> worked: it becomes the fallback (<see cref="LastConnectedPath"/>),
    /// and when it is the renewed certificate its key replaces the old one, which is deleted.
    /// </summary>
    public void ConnectionSucceeded(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        lock (_gate)
        {
            try
            {
                var leafPem = certificate.ExportCertificatePem() + "\n";
                if (!File.Exists(LastConnectedPath) || File.ReadAllText(LastConnectedPath) != leafPem)
                {
                    AtomicFile.Write(LastConnectedPath, Encoding.ASCII.GetBytes(leafPem), keepPreviousAsBackup: false);
                }

                if (File.Exists(RenewalKeyPath))
                {
                    var renewalKeyPem = File.ReadAllText(RenewalKeyPath);
                    using var certificateKey = certificate.GetRSAPublicKey();
                    using var renewalKey = RSA.Create();
                    renewalKey.ImportFromPem(renewalKeyPem);
                    if (certificateKey != null && certificateKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(renewalKey.ExportSubjectPublicKeyInfo()))
                    {
                        RestrictedFile.Write(KeyPath, Encoding.ASCII.GetBytes(renewalKeyPem));
                        File.Delete(RenewalKeyPath);
                        AtomicFile.TryDelete(RenewalRequestPath);
                        _logger.LogInformation("MQTT device certificate renewed: connected with {Thumbprint} (valid until {NotAfter:u}); its key replaced the previous one in {KeyPath}",
                            certificate.Thumbprint, certificate.NotAfter.ToUniversalTime(), KeyPath);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                _logger.LogWarning("Cannot record the MQTT device certificate that connected in {Directory}: {Error}", _directory, ex.Message);
            }
        }
    }

    /// <summary>
    /// A connection with <paramref name="certificate"/> failed. A renewed certificate (paired with the renewal key) is not
    /// tried again by this process: the next connection uses the last one that worked, and the next renewal request
    /// brings another certificate. A failure of any other certificate changes nothing (the network may be down).
    /// </summary>
    public void ConnectionFailed(X509Certificate2 certificate)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        lock (_gate)
        {
            try
            {
                if (!File.Exists(RenewalKeyPath) || !SamePublicKey(certificate, File.ReadAllText(RenewalKeyPath))) return;
                if (!File.Exists(LastConnectedPath)) return; // nothing to fall back to: keep trying the renewed one
                if (_failed.Add(certificate.Thumbprint))
                {
                    _logger.LogWarning("The renewed MQTT device certificate {Thumbprint} could not connect; going on with the previous certificate", certificate.Thumbprint);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException)
            {
                _logger.LogDebug(ex, "Could not compare the failed MQTT device certificate with the renewal key");
            }
        }
    }

    private static bool SamePublicKey(X509Certificate2 certificate, string keyPem)
    {
        using var certificateKey = certificate.GetRSAPublicKey();
        if (certificateKey == null) return false;
        using var key = RSA.Create();
        key.ImportFromPem(keyPem);
        return certificateKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(key.ExportSubjectPublicKeyInfo());
    }

    private static bool SamePublicKey(RSA key, string otherPem)
    {
        using var other = RSA.Create();
        other.ImportFromPem(otherPem);
        return key.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(other.ExportSubjectPublicKeyInfo());
    }

    private static CertificateRequest BuildRequest(RSA key, string machineIdentifier)
    {
        var request = new CertificateRequest(new X500DistinguishedName("CN=" + Escape(machineIdentifier)), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddUri(new Uri(CertificateIdentity.MachineUri(machineIdentifier)));
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(MqttDeviceCertificate.ClientAuthenticationOid) }, false));
        return request;
    }

    private X509Certificate2? Report(string reason)
    {
        if (_lastProblem != reason)
        {
            _lastProblem = reason;
            _logger.LogWarning("MQTT device certificate not used: {Reason}", reason);
        }
        return null;
    }

    private RSA LoadOrCreateKey()
    {
        var key = RSA.Create(2048);
        try
        {
            if (File.Exists(KeyPath))
            {
                key.ImportFromPem(File.ReadAllText(KeyPath));
                RestrictedFile.Restrict(KeyPath);
            }
            else
            {
                Directory.CreateDirectory(_directory);
                RestrictedFile.Write(KeyPath, Encoding.ASCII.GetBytes(key.ExportPkcs8PrivateKeyPem()));
            }
            return key;
        }
        catch
        {
            key.Dispose();
            throw;
        }
    }

    /// <summary>SHA-256 of the public key (SubjectPublicKeyInfo), upper-case hex: what the operator compares.</summary>
    public static string Fingerprint(AsymmetricAlgorithm key) =>
        Convert.ToHexString(SHA256.HashData(key switch
        {
            RSA rsa => rsa.ExportSubjectPublicKeyInfo(),
            _ => throw new ArgumentException("RSA keys only.", nameof(key))
        }));

    private static string Escape(string value) => value.Replace(",", "\\,").Replace("+", "\\+").Replace("=", "\\=");
}
