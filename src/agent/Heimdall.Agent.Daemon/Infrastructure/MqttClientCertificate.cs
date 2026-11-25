namespace Heimdall.Agent.Daemon.Infrastructure;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Heimdall.Agent.Daemon.Infrastructure.OpcPubSub;

/// <summary>
/// The client certificate the agent presents to the MQTT broker for <c>AuthType</c> <c>HeimdallCert</c> and
/// <c>UserCert</c>. A certificate is usable only with its private key; without one the TLS handshake
/// silently sends no certificate. When the certificate the configuration asks for cannot be used, the agent
/// does not connect (it never drops an authentication it was configured for) and logs why.
/// </summary>
public static class MqttClientCertificate
{
    /// <summary>Extended key usage "TLS client authentication" (id-kp-clientAuth).</summary>
    public const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";

    /// <summary>True when the authentication type presents a client certificate.</summary>
    public static bool IsRequired(AgentConfig config) =>
        string.Equals(config.AuthType, "HeimdallCert", StringComparison.OrdinalIgnoreCase)
        || string.Equals(config.AuthType, "UserCert", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Loads the client certificate with its private key: from <c>ClientCertificatePath</c> (PKCS#12 with
    /// <c>ClientCertificatePassword</c>, or a PEM certificate with its key in the same file or in
    /// <c>ClientCertificateKeyPath</c>), else for <c>UserCert</c> from the machine certificate store
    /// (<paramref name="machineStore"/>, Windows <c>LocalMachine\My</c>): the one with
    /// <c>ClientCertificateThumbprint</c>, or the newest client-authentication certificate issued by a CA of
    /// <c>TrustedCaCertificatesPem</c>. Returns null and the reason when there is no usable certificate.
    /// </summary>
    public static X509Certificate2? Load(AgentConfig config, Func<IEnumerable<X509Certificate2>>? machineStore, DateTime now, out string? error)
    {
        if (!string.IsNullOrWhiteSpace(config.ClientCertificatePath))
        {
            return LoadFile(config, out error);
        }

        if (string.Equals(config.AuthType, "UserCert", StringComparison.OrdinalIgnoreCase) && machineStore != null)
        {
            return Select(machineStore(), config, now, out error);
        }

        error = string.Equals(config.AuthType, "UserCert", StringComparison.OrdinalIgnoreCase)
            ? "AuthType UserCert needs ClientCertificatePath here (the machine certificate store is searched on Windows only)"
            : $"AuthType {config.AuthType} needs ClientCertificatePath (PKCS#12 with ClientCertificatePassword, or PEM with its private key)";
        return null;
    }

    private static X509Certificate2? LoadFile(AgentConfig config, out string? error)
    {
        string path = config.ClientCertificatePath!.Trim();
        X509Certificate2? certificate = null;
        try
        {
            byte[] content = File.ReadAllBytes(path);
            certificate = LooksLikePem(content)
                ? LoadPem(path, config.ClientCertificateKeyPath, config.ClientCertificatePassword)
                : X509CertificateLoader.LoadPkcs12(content, config.ClientCertificatePassword);

            if (!certificate.HasPrivateKey)
            {
                error = $"{path} holds no private key for its certificate (use PKCS#12 with the key, or PEM with ClientCertificateKeyPath)";
                return null;
            }

            error = null;
            var usable = certificate;
            certificate = null; // the caller owns it now
            return usable;
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            error = $"{path} could not be loaded ({ex.GetType().Name}: {ex.Message})";
            return null;
        }
        finally
        {
            certificate?.Dispose();
        }
    }

    private static X509Certificate2 LoadPem(string certificatePath, string? keyPath, string? password)
    {
        string? key = string.IsNullOrWhiteSpace(keyPath) ? null : keyPath.Trim();
        var certificate = string.IsNullOrEmpty(password)
            ? X509Certificate2.CreateFromPemFile(certificatePath, key)
            : X509Certificate2.CreateFromEncryptedPemFile(certificatePath, password, key);
        if (!OperatingSystem.IsWindows()) return certificate;

        // Schannel cannot use the ephemeral key of a PEM import for client authentication.
        using (certificate)
        {
            return X509CertificateLoader.LoadPkcs12(certificate.Export(X509ContentType.Pkcs12), null);
        }
    }

    private static bool LooksLikePem(byte[] content)
    {
        string head = Encoding.ASCII.GetString(content, 0, Math.Min(content.Length, 512));
        return head.Contains("-----BEGIN", StringComparison.Ordinal);
    }

    /// <summary>
    /// Picks the agent's certificate from a certificate store: time-valid and with a private key; the one with
    /// <c>ClientCertificateThumbprint</c> when configured, otherwise the newest that allows client
    /// authentication and chains to a CA of <c>TrustedCaCertificatesPem</c> (other certificates of the
    /// machine - IIS, WinRM, configuration management - are never presented).
    /// </summary>
    public static X509Certificate2? Select(IEnumerable<X509Certificate2> store, AgentConfig config, DateTime now, out string? error)
    {
        var usable = store.Where(c => c.HasPrivateKey && c.NotBefore <= now && now <= c.NotAfter).ToList();

        if (!string.IsNullOrWhiteSpace(config.ClientCertificateThumbprint))
        {
            string wanted = NormalizeThumbprint(config.ClientCertificateThumbprint);
            var match = usable.FirstOrDefault(c => string.Equals(c.Thumbprint, wanted, StringComparison.OrdinalIgnoreCase));
            error = match == null ? $"no time-valid certificate with a private key and thumbprint {wanted} in the machine store" : null;
            return match;
        }

        var trusted = MqttPubSubTransport.TrustedCertificates(null, config.TrustedCaCertificatesPem);
        if (trusted.Count == 0)
        {
            error = "AuthType UserCert without ClientCertificateThumbprint presents the certificate a CA of TrustedCaCertificatesPem issued, and none is configured";
            return null;
        }

        var issued = usable.Where(c => AllowsClientAuthentication(c) && ChainsTo(c, trusted)).OrderByDescending(c => c.NotAfter).FirstOrDefault();
        error = issued == null
            ? "no time-valid certificate with a private key, the client-authentication usage and an issuer from TrustedCaCertificatesPem in the machine store"
            : null;
        return issued;
    }

    /// <summary>Upper-case hex digits only (copies from the certificate dialog carry spaces and invisible marks).</summary>
    public static string NormalizeThumbprint(string thumbprint) =>
        new string(thumbprint.Where(Uri.IsHexDigit).Select(char.ToUpperInvariant).ToArray());

    private static bool AllowsClientAuthentication(X509Certificate2 certificate) =>
        certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .Any(e => e.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == ClientAuthenticationOid));

    private static bool ChainsTo(X509Certificate2 certificate, X509Certificate2Collection trusted)
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.CustomTrustStore.AddRange(trusted);
        return chain.Build(certificate);
    }
}
