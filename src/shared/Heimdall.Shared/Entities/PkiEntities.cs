using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Heimdall.Shared.Entities;

/// <summary>
/// X.509 certificates issued by the Heimdall CA (kiosk workstations, users, the server's plugin countersigning identity).
/// </summary>
[Table("client_certificates")]
public class ClientCertificateRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid? ClientPcId { get; set; }

    /// <summary>
    /// Owning organization: the client PC's, else the issuing caller's. Null for platform certificates (the server's
    /// countersigning identity, certificates issued by a platform administrator), which tenants do not see.
    /// </summary>
    [MaxLength(255)]
    public string? OrganizationId { get; set; }

    [Required, MaxLength(255)]
    public string CommonName { get; set; } = string.Empty;

    [Required, MaxLength(128)]
    public string Thumbprint { get; set; } = string.Empty;

    public DateTimeOffset ValidFrom { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset ValidTo { get; set; } = DateTimeOffset.UtcNow.AddYears(1);

    [MaxLength(50)]
    public string Status { get; set; } = "Active"; // Active, Revoked, Expired

    /// <summary>When the certificate was revoked (CRL / OCSP revocation time); null while not revoked.</summary>
    public DateTimeOffset? RevokedAt { get; set; }

    /// <summary>Who revoked the certificate (the administrator's e-mail or name); null while not revoked or for older rows.</summary>
    [MaxLength(255)]
    public string? RevokedBy { get; set; }

    /// <summary>RFC 5280 CRLReason name (<see cref="System.Security.Cryptography.X509Certificates.X509RevocationReason"/>), e.g. KeyCompromise.</summary>
    [MaxLength(32)]
    public string? RevocationReason { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    [MaxLength(500)]
    public string? AdOuPath { get; set; }

    [MaxLength(128)]
    public string? ProfileName { get; set; }

    public bool IsRootCa { get; set; } = false;

    public string? RawPem { get; set; }

    [MaxLength(255)]
    public string? Issuer { get; set; }

    [MaxLength(64)]
    public string? KeyAlgorithm { get; set; }

    [MaxLength(128)]
    public string? SerialNumber { get; set; }

    /// <summary>
    /// Private key (PKCS#8 PEM) for certificates whose key Heimdall itself holds, i.e. the server's
    /// plugin-countersigning computer certificate. Encrypted at rest (HEIMDALL_ENCRYPTION_KEY); never serialised.
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PrivateKeyPem { get; set; }
}

/// <summary>
/// One CA certificate Heimdall trusts for chain validation of user and computer certificates
/// (kiosk terminals, plugin signatures): Heimdall's own root / intermediate and imported AD or
/// enterprise CA chains. Statuses "Active" and "Superseded" are trusted, "Disabled" and
/// "PendingSignature" are not. Only the Active Heimdall CA (source heimdall-*) issues certificates.
/// </summary>
[Table("trusted_ca_certificates")]
public class TrustedCaCertificate
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(500)]
    public string Subject { get; set; } = string.Empty;

    [MaxLength(500)]
    public string? Issuer { get; set; }

    /// <summary>SHA-1 thumbprint (hex, upper case), empty while a subordinate CSR awaits signature.</summary>
    [MaxLength(128)]
    public string Thumbprint { get; set; } = string.Empty;

    [MaxLength(128)]
    public string? SerialNumber { get; set; }

    /// <summary>heimdall-self-signed, heimdall-subordinate, ad or imported.</summary>
    [Required, MaxLength(32)]
    public string Source { get; set; } = "imported";

    /// <summary>Active, Superseded, Disabled or PendingSignature.</summary>
    [Required, MaxLength(32)]
    public string Status { get; set; } = "Active";

    public bool IsSelfSigned { get; set; }

    public DateTimeOffset? ValidFrom { get; set; }
    public DateTimeOffset? ValidTo { get; set; }

    /// <summary>Certificate PEM; null while a subordinate CSR awaits the CA-signed certificate.</summary>
    public string? RawPem { get; set; }

    /// <summary>PKCS#10 request PEM of a Heimdall subordinate CA awaiting signature.</summary>
    public string? CsrPem { get; set; }

    /// <summary>Private key (PKCS#8 PEM) of Heimdall's own CA. Encrypted at rest; never serialised.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PrivateKeyPem { get; set; }

    [MaxLength(255)]
    public string? CreatedBy { get; set; }

    [MaxLength(1000)]
    public string? Notes { get; set; }

    /// <summary>
    /// The organisation an external CA (source <c>ad</c> or <c>imported</c>) belongs to: a certificate that chains through
    /// it authenticates and maps only inside that organisation (its client PCs, its members). Null = a platform CA: always
    /// for Heimdall's own CAs (issuance is bound per certificate in the registry), and for an external CA trusted for
    /// every organisation, whose certificates map only by exact, unambiguous names. Rows stored before the column existed
    /// are platform CAs until a system administrator binds them.
    /// </summary>
    [MaxLength(255)]
    public string? OrganizationId { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Rule governing automated certificate issuance and profile assignment based on Active Directory OU paths.
/// </summary>
[Table("ou_certificate_rules")]
public class OuCertificateRule
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Owning organization; null = a global rule maintained by platform administrators and applied to every tenant.</summary>
    [MaxLength(255)]
    public string? OrganizationId { get; set; }

    [Required, MaxLength(500)]
    public string OuPath { get; set; } = string.Empty;

    [Required, MaxLength(255)]
    public string ProfileName { get; set; } = string.Empty;

    public int ValidityYears { get; set; } = 2;

    public bool AutoEnroll { get; set; } = true;

    [MaxLength(50)]
    public string KeyAlgorithm { get; set; } = "RSA-2048";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// A device that has connected to the embedded MQTT broker with a valid device certificate (security review r10 C-1).
/// From then on the broker refuses the shared agent key for this device, so a key holder can no longer act as it. A
/// platform row (no organisation): the device's client PC carries the organisation. Remove the row to let the device
/// fall back to the shared key (for example after its key material was lost and before a new certificate is issued).
/// </summary>
[Table("mqtt_device_pins")]
public class MqttDevicePin
{
    /// <summary>The device's machine identifier as it appears in its MQTT topics (exact, case-sensitive).</summary>
    [Key, MaxLength(200)]
    public string MachineIdentifier { get; set; } = string.Empty;

    /// <summary>First connection with a device certificate.</summary>
    public DateTimeOffset PinnedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Latest connection with a device certificate.</summary>
    public DateTimeOffset LastCertificateAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>SHA-1 thumbprint (hex, upper case) of the certificate of the latest connection.</summary>
    [MaxLength(128)]
    public string? CertificateThumbprint { get; set; }
}
