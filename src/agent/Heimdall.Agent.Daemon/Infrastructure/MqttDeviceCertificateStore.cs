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
/// The certificate comes from <c>MqttClientCertificatePem</c> or from <c>device.crt</c> next to the key (copied by hand). It
/// is used only when it matches the key, names this device and is time-valid; otherwise the agent says why and connects as
/// before (shared agent key) when its configuration allows that.
/// </summary>
public sealed class MqttDeviceCertificateStore
{
    private readonly string _directory;
    private readonly Func<string> _machineIdentifier;
    private readonly ILogger _logger;
    private readonly object _gate = new();
    private string? _announcedRequest;
    private string? _lastProblem;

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
                var request = new CertificateRequest(new X500DistinguishedName("CN=" + Escape(machineIdentifier)), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
                var san = new SubjectAlternativeNameBuilder();
                san.AddUri(new Uri(CertificateIdentity.MachineUri(machineIdentifier)));
                request.CertificateExtensions.Add(san.Build());
                request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid(MqttDeviceCertificate.ClientAuthenticationOid) }, false));
                var pem = request.CreateSigningRequestPem();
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
    /// no key or certificate yet, a certificate for another key or another device, outside its validity.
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
                if (pem == null) return null;
                if (!File.Exists(KeyPath))
                {
                    reason = $"a device certificate is configured but its key {KeyPath} is missing (the certificate belongs to a key that never left another installation)";
                    return Report(reason);
                }

                var leaf = CertificateChainValidator.ParsePemBundle(pem).FirstOrDefault();
                if (leaf == null)
                {
                    reason = "the device certificate is not a PEM certificate";
                    return Report(reason);
                }

                using (leaf)
                {
                    using var key = RSA.Create();
                    key.ImportFromPem(File.ReadAllText(KeyPath));
                    using var certificateKey = leaf.GetRSAPublicKey();
                    if (certificateKey == null || !certificateKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(key.ExportSubjectPublicKeyInfo()))
                    {
                        reason = $"the device certificate {leaf.Thumbprint} was issued for another key than {KeyPath}";
                        return Report(reason);
                    }

                    var named = MqttDeviceCertificate.TryReadMachineIdentifier(leaf, out var identityProblem);
                    if (named == null || !string.Equals(named, _machineIdentifier(), StringComparison.Ordinal))
                    {
                        reason = named == null ? $"the device certificate {leaf.Thumbprint} is no device certificate: {identityProblem}"
                            : $"the device certificate {leaf.Thumbprint} names device '{named}', not this one ('{_machineIdentifier()}')";
                        return Report(reason);
                    }

                    if (now < leaf.NotBefore || now > leaf.NotAfter)
                    {
                        reason = $"the device certificate {leaf.Thumbprint} is valid from {leaf.NotBefore:u} to {leaf.NotAfter:u}";
                        return Report(reason);
                    }

                    using var withKey = leaf.CopyWithPrivateKey(key);
                    _lastProblem = null;
                    // Schannel (Windows) cannot use an ephemeral key for client authentication; a PKCS#12 round trip gives it one.
                    return X509CertificateLoader.LoadPkcs12(withKey.Export(X509ContentType.Pkcs12), null);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
            {
                reason = $"the device certificate could not be loaded ({ex.GetType().Name}: {ex.Message})";
                return Report(reason);
            }
        }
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
