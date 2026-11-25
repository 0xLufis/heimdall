namespace Heimdall.Agent.Daemon.Infrastructure.Opc;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Contracts.Security;
using Microsoft.Extensions.Logging;
using global::Opc.Ua;
using global::Opc.Ua.Configuration;

/// <summary>
/// The OPC UA application identity of the agent and the certificate stores of one driver, under
/// <c>&lt;state dir&gt;/opcua/pki</c>:
/// <list type="bullet">
/// <item><c>own/</c>: the agent's application instance certificate (RSA 2048, self-signed, created on
/// first use, SHA-256; renewed by the stack when it expires). The server must trust it for Sign /
/// SignAndEncrypt: copy <c>own/certs/*.der</c> into the server's trusted store.</item>
/// <item><c>trusted/&lt;driver&gt;/</c>: rewritten from the configuration at every connect: the
/// driver's <c>TrustedServerCertificatesPem</c> and, only with <c>TrustAgentCaCertificates</c>, the
/// agent's <c>TrustedCaCertificatesPem</c>. A server certificate that is neither listed nor issued by a
/// listed CA is refused.</item>
/// <item><c>rejected/</c>: server certificates that were refused, for an operator to review.</item>
/// </list>
/// Untrusted server certificates are never accepted automatically. The session's domain check
/// (the certificate must name the endpoint host) is waived only for a certificate listed itself in
/// <c>TrustedServerCertificatesPem</c>: for that exact certificate the host name adds nothing.
/// </summary>
public sealed class OpcUaClientApplication
{
    public const string ApplicationName = "Heimdall Edge Agent";

    private readonly string _pkiRoot;
    private readonly ITelemetryContext _telemetry;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _certificateLock = new(1, 1);

    public OpcUaClientApplication(string stateDirectory, ILoggerFactory loggerFactory)
    {
        _pkiRoot = Path.Combine(stateDirectory, "opcua", "pki");
        _telemetry = new OpcUaTelemetryContext(loggerFactory);
        _logger = loggerFactory.CreateLogger<OpcUaClientApplication>();
    }

    public ITelemetryContext Telemetry => _telemetry;

    public string OwnStorePath => Path.Combine(_pkiRoot, "own");

    public string RejectedStorePath => Path.Combine(_pkiRoot, "rejected");

    public string TrustedStorePath(string driverName) => Path.Combine(_pkiRoot, "trusted", StoreDirectoryName(driverName));

    public string IssuerStorePath(string driverName) => Path.Combine(_pkiRoot, "issuers", StoreDirectoryName(driverName));

    /// <summary>
    /// Builds and validates the application configuration for one driver, creating the application
    /// certificate when it does not exist yet and rewriting the driver's trust list.
    /// </summary>
    public async Task<ApplicationConfiguration> CreateConfigurationAsync(PlcDriverConfig driver, string? trustedCaPem, CancellationToken cancellationToken)
    {
        var options = driver.OpcUa ?? new OpcUaDriverOptions();
        // The agent-wide bundle (e.g. the plant's enterprise CA, trusted for the backend broker) vouches for
        // PLC servers only when the operator says so for this driver.
        WriteTrustList(driver.Name, options.TrustAgentCaCertificates ? trustedCaPem : null, options.TrustedServerCertificatesPem);
        var pinned = Thumbprints(options.TrustedServerCertificatesPem);

        string host = Environment.MachineName;
        var configuration = new ApplicationConfiguration(_telemetry)
        {
            ApplicationName = ApplicationName,
            ApplicationUri = $"urn:{host}:Heimdall:EdgeAgent",
            ProductUri = "urn:heimdall:edge-agent",
            ApplicationType = ApplicationType.Client,
            SecurityConfiguration = new SecurityConfiguration
            {
                ApplicationCertificate = new CertificateIdentifier
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = OwnStorePath,
                    SubjectName = $"CN={ApplicationName}, O=Heimdall, DC={host}"
                },
                TrustedPeerCertificates = new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = TrustedStorePath(driver.Name)
                },
                TrustedIssuerCertificates = new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = IssuerStorePath(driver.Name)
                },
                RejectedCertificateStore = new CertificateTrustList
                {
                    StoreType = CertificateStoreType.Directory,
                    StorePath = RejectedStorePath
                },
                AutoAcceptUntrustedCertificates = false,
                RejectSHA1SignedCertificates = true,
                RejectUnknownRevocationStatus = false,
                MinimumCertificateKeySize = 2048,
                AddAppCertToTrustedStore = false
            },
            TransportConfigurations = new TransportConfigurationCollection(),
            TransportQuotas = new TransportQuotas
            {
                OperationTimeout = options.OperationTimeoutMs,
                MaxStringLength = 1_048_576,
                MaxByteStringLength = 4_194_304,
                MaxArrayLength = 65_535,
                MaxMessageSize = 4_194_304,
                MaxBufferSize = 65_535,
                ChannelLifetime = 300_000,
                SecurityTokenLifetime = 3_600_000
            },
            ClientConfiguration = new ClientConfiguration { DefaultSessionTimeout = options.SessionTimeoutMs }
        };

        await configuration.ValidateAsync(ApplicationType.Client, cancellationToken).ConfigureAwait(false);

        // One certificate for all drivers; serialise creation so two drivers starting together do not race.
        await _certificateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var application = new ApplicationInstance(configuration, _telemetry)
            {
                ApplicationName = ApplicationName,
                ApplicationType = ApplicationType.Client
            };
            bool ok = await application.CheckApplicationInstanceCertificatesAsync(true, null, cancellationToken).ConfigureAwait(false);
            if (!ok) throw new InvalidOperationException("the OPC UA application certificate could not be created or loaded");
        }
        finally
        {
            _certificateLock.Release();
        }

        configuration.CertificateValidator.CertificateValidation += (_, e) =>
        {
            if (e.Error?.StatusCode.Code == StatusCodes.BadCertificateHostNameInvalid)
            {
                if (e.Certificate != null && pinned.Contains(e.Certificate.Thumbprint))
                {
                    // Trusted as this exact certificate, not through a CA: the host name adds nothing.
                    e.Accept = true;
                    return;
                }
                _logger.LogWarning("OPC UA driver {Driver}: server certificate {Subject} ({Thumbprint}) does not name the endpoint host of {Endpoint}. " +
                    "Use a host name or IP address from the certificate in the Endpoint, or list this certificate itself in TrustedServerCertificatesPem.",
                    driver.Name, e.Certificate?.Subject, e.Certificate?.Thumbprint, driver.Endpoint);
                e.Accept = false;
                return;
            }
            // Never accept anything else: log why, the stack puts the certificate into the rejected store.
            _logger.LogWarning("OPC UA driver {Driver}: server certificate {Subject} ({Thumbprint}) refused: {Status}. " +
                "Add it (or its CA) to TrustedServerCertificatesPem to trust it; a copy is in {Rejected}.",
                driver.Name, e.Certificate?.Subject, e.Certificate?.Thumbprint, e.Error?.StatusCode, RejectedStorePath);
            e.Accept = false;
        };
        return configuration;
    }

    /// <summary>The thumbprints of the certificates in a PEM bundle (none when it is empty or unreadable).</summary>
    private HashSet<string> Thumbprints(string? pem)
    {
        var thumbprints = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (string.IsNullOrWhiteSpace(pem)) return thumbprints;
        try
        {
            foreach (var certificate in CertificateChainValidator.ParsePemBundle(pem))
            {
                thumbprints.Add(certificate.Thumbprint);
                certificate.Dispose();
            }
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            _logger.LogDebug(ex, "A trusted certificate bundle could not be parsed");
        }
        return thumbprints;
    }

    /// <summary>Rewrites the driver's trusted store from the configured PEM bundles (configuration is the source of truth).</summary>
    public void WriteTrustList(string driverName, string? trustedCaPem, string? trustedServerPem)
    {
        var certificates = new List<X509Certificate2>();
        foreach (var pem in new[] { trustedCaPem, trustedServerPem })
        {
            if (string.IsNullOrWhiteSpace(pem)) continue;
            try
            {
                certificates.AddRange(CertificateChainValidator.ParsePemBundle(pem));
            }
            catch (System.Security.Cryptography.CryptographicException ex)
            {
                _logger.LogWarning(ex, "OPC UA driver {Driver}: a trusted certificate bundle could not be parsed", driverName);
            }
        }

        foreach (var path in new[] { TrustedStorePath(driverName), IssuerStorePath(driverName) })
        {
            var certs = Path.Combine(path, "certs");
            Directory.CreateDirectory(certs);
            Directory.CreateDirectory(Path.Combine(path, "crl"));
            foreach (var old in Directory.EnumerateFiles(certs, "*.der")) File.Delete(old);
            foreach (var certificate in certificates.DistinctBy(c => c.Thumbprint))
            {
                File.WriteAllBytes(Path.Combine(certs, $"{certificate.Thumbprint}.der"), certificate.RawData);
            }
        }
        foreach (var certificate in certificates) certificate.Dispose();
    }

    /// <summary>
    /// The directory of a driver's trust stores: the driver name itself when it is a plain file name
    /// (ASCII letters, digits, '_', '-' and '.', not starting or ending with '.', not a Windows device
    /// name), otherwise '~' and the hexadecimal UTF-8 of the name. Distinct names get distinct
    /// directories ('~' cannot occur in a driver name; "press" and "press." used to share one, whose
    /// trust list each connect rewrote), and no name leaves the store ('.', '..').
    /// </summary>
    public static string StoreDirectoryName(string driverName)
    {
        var name = driverName ?? string.Empty;
        bool plain = name.Length > 0 && name[0] != '.' && name[^1] != '.' &&
            name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') && !IsWindowsDeviceName(name);
        return plain ? name : "~" + Convert.ToHexString(Encoding.UTF8.GetBytes(name));
    }

    private static bool IsWindowsDeviceName(string name)
    {
        var stem = name.Split('.')[0].ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3]));
    }

    private sealed class OpcUaTelemetryContext : TelemetryContextBase
    {
        public OpcUaTelemetryContext(ILoggerFactory loggerFactory) : base(loggerFactory)
        {
        }
    }
}
