namespace Heimdall.Backend.Api.Dtos;

// Request / response types of CertificateManagementController (moved out of the controller file; JSON shapes unchanged).

/// <summary>Optional body of a revocation: the RFC 5280 reason name.</summary>
public class RevokeCertificateRequest
{
    public string? Reason { get; set; }
}

/// <summary>
/// Request payload for generating an X.509 client certificate.
/// </summary>
public class GenerateCertRequest
{
    /// <summary>Certificate Subject Common Name (CN).</summary>
    public string CommonName { get; set; } = string.Empty;

    /// <summary>Optional identifier of the client PC associated with this certificate.</summary>
    public Guid? ClientPcId { get; set; }

    /// <summary>Certificate validity lifetime in years.</summary>
    public int ValidityYears { get; set; } = 1;
}

/// <summary>
/// Request payload for importing an enterprise X.509 Root CA certificate.
/// </summary>
public class ImportRootCertRequest
{
    /// <summary>Raw PEM or Base64 encoded CRT text of the certificate.</summary>
    public string RawPem { get; set; } = string.Empty;

    /// <summary>Profile name for certificate tracking.</summary>
    public string? ProfileName { get; set; }

    /// <summary>Optional human-readable description.</summary>
    public string? Description { get; set; }

    /// <summary>Trust store source: "ad" or "imported" (default).</summary>
    public string? Source { get; set; }
}

/// <summary>Request to create a Heimdall CA (self-signed root or subordinate CSR).</summary>
public class CreateCaRequest
{
    /// <summary>Optional X.500 subject, e.g. "CN=Heimdall Issuing CA, O=Factory".</summary>
    public string? Subject { get; set; }
}

/// <summary>CA-signed certificate for the pending subordinate Heimdall CA, plus its chain.</summary>
public class CompleteSubordinateRequest
{
    public string CertificatePem { get; set; } = string.Empty;
    /// <summary>Issuing CA chain up to (and including) the root, PEM.</summary>
    public string? ChainPem { get; set; }
}

/// <summary>CA certificate(s) to trust.</summary>
public class ImportTrustedCaRequest
{
    public string Pem { get; set; } = string.Empty;
    /// <summary>"ad" or "imported".</summary>
    public string? Source { get; set; }
    public string? Notes { get; set; }
    /// <summary>The organisation the CA belongs to; null / empty: a platform CA trusted for every organisation.</summary>
    public string? OrganizationId { get; set; }
}

/// <summary>Body of <c>PUT trust-store/{id}/organization</c>.</summary>
public class TrustedCaOrganizationRequest
{
    /// <summary>The organisation the external CA belongs to; null / empty: a platform CA.</summary>
    public string? OrganizationId { get; set; }
}

/// <summary>Certificate to validate (leaf first; optional intermediates).</summary>
public class ValidateCertificateRequest
{
    public string CertificatePem { get; set; } = string.Empty;
    public string? ChainPem { get; set; }
}

/// <summary>
/// Data transfer object for saving or updating an Active Directory OU certificate auto-enrollment rule.
/// </summary>
public class SaveOuRuleDto
{
    /// <summary>Optional rule identifier for updates; null for creation.</summary>
    public Guid? Id { get; set; }

    /// <summary>Distinguished name or pattern of the Active Directory Organizational Unit.</summary>
    public string OuPath { get; set; } = string.Empty;

    /// <summary>Certificate profile name applied to nodes in this OU.</summary>
    public string ProfileName { get; set; } = string.Empty;

    /// <summary>Certificate validity lifetime in years.</summary>
    public int ValidityYears { get; set; } = 2;

    /// <summary>Indicates whether certificates should be automatically issued during OU synchronization.</summary>
    public bool AutoEnroll { get; set; } = true;

    /// <summary>Cryptographic key algorithm to use (e.g., RSA-2048, ECDSA-P256).</summary>
    public string? KeyAlgorithm { get; set; } = "RSA-2048";
}

/// <summary>Body of <c>POST certificatemanagement/trust-bundle/push</c> (optional).</summary>
public class TrustBundlePushRequest
{
    /// <summary>Target organization (platform administrators; tenants always reach their own).</summary>
    public string? OrganizationId { get; set; }
    /// <summary>Every organization's agents (platform administrators only).</summary>
    public bool AllOrganizations { get; set; }
}

/// <summary>Body of <c>POST certificatemanagement/mqtt-device</c>: an agent's signing request for its MQTT device certificate.</summary>
public class MqttDeviceCertificateRequest
{
    /// <summary>The client PC the agent runs on (it must have a machine identifier).</summary>
    public Guid ClientPcId { get; set; }

    /// <summary>The PKCS#10 request from the agent host (<c>&lt;state&gt;/mqtt/device.csr</c>); only its public key is used.</summary>
    public string CsrPem { get; set; } = string.Empty;

    /// <summary>Validity in days (default 365, at most the CA's).</summary>
    public int? ValidityDays { get; set; }
}

/// <summary>Answer of <c>POST certificatemanagement/mqtt-device</c>.</summary>
/// <param name="Certificate">The issued certificate (registry entry).</param>
/// <param name="CertificatePem">The certificate followed by its issuer, as sent to the agent.</param>
/// <param name="PublicKeySha256">SHA-256 of the certificate's public key, to compare with the fingerprint the agent logged.</param>
/// <param name="CommandQueued">Whether the signed configuration update that delivers it to the agent was queued.</param>
public sealed record MqttDeviceCertificateResponse(Heimdall.Shared.Entities.ClientCertificateRecord Certificate, string CertificatePem, string PublicKeySha256, bool CommandQueued);
