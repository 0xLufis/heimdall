namespace Heimdall.Contracts.Mqtt;

using System;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Heimdall.Contracts.Plugins;
using Heimdall.Contracts.Security;

/// <summary>
/// The device identity an MQTT client certificate carries (security review r10 C-1). A device certificate is an end-entity
/// certificate with the TLS client-authentication usage and exactly one subjectAltName URI
/// <c>urn:heimdall:machine:{machineIdentifier}</c>, the URI the Heimdall CA writes into every computer certificate that
/// names a machine identifier. Host names (dNSName), the common name and e-mail names never make an MQTT identity: a tenant
/// can obtain a certificate for one of its host names, and that must not become another device's identity. Whether the
/// certificate is trusted, registered and not revoked is checked elsewhere; this only reads the claim.
/// </summary>
public static class MqttDeviceCertificate
{
    /// <summary>Extended key usage "TLS client authentication" (id-kp-clientAuth).</summary>
    public const string ClientAuthenticationOid = "1.3.6.1.5.5.7.3.2";

    /// <summary>
    /// The machine identifier <paramref name="certificate"/> binds, or null and the reason it binds none: a CA
    /// certificate, no client-authentication usage, no machine URI, more than one, the Heimdall server's own identifier, or
    /// an identifier an agent user name could not carry (<see cref="MqttUserNames.TryParseAgentUserName"/>).
    /// </summary>
    public static string? TryReadMachineIdentifier(X509Certificate2 certificate, out string? reason)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        if (CertificateChainValidator.IsCertificateAuthority(certificate))
        {
            reason = "a CA certificate is no device certificate";
            return null;
        }

        if (!AllowsClientAuthentication(certificate))
        {
            reason = "the certificate does not allow TLS client authentication (extended key usage clientAuth)";
            return null;
        }

        var machineUris = CertificateIdentity.FromCertificate(certificate).Uris
            .Where(u => u.StartsWith(CertificateIdentity.MachineUriPrefix, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (machineUris.Count == 0)
        {
            reason = $"the certificate names no device (subjectAltName URI {CertificateIdentity.MachineUriPrefix}<machine identifier>)";
            return null;
        }

        if (machineUris.Count > 1)
        {
            reason = "the certificate names more than one device";
            return null;
        }

        string machineIdentifier;
        try
        {
            machineIdentifier = Uri.UnescapeDataString(machineUris[0][CertificateIdentity.MachineUriPrefix.Length..]);
        }
        catch (UriFormatException)
        {
            reason = "the device URI is malformed";
            return null;
        }

        if (string.Equals(machineIdentifier.Trim(), PluginSignatures.ServerMachineIdentifier, StringComparison.OrdinalIgnoreCase))
        {
            reason = "the Heimdall server's own certificate is no device certificate";
            return null;
        }

        if (!MqttUserNames.TryParseAgentUserName(MqttUserNames.AgentUserNamePrefix + machineIdentifier, out var parsed)
            || !string.Equals(parsed, machineIdentifier, StringComparison.Ordinal))
        {
            reason = "the machine identifier is empty, too long, has surrounding white space or carries an MQTT wildcard";
            return null;
        }

        reason = null;
        return parsed;
    }

    /// <summary>True when the certificate has an extended key usage extension that lists clientAuth.</summary>
    public static bool AllowsClientAuthentication(X509Certificate2 certificate) =>
        certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .Any(e => e.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == ClientAuthenticationOid));
}
