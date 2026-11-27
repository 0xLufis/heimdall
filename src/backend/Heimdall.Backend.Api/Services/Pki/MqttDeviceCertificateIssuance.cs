namespace Heimdall.Backend.Api.Services.Pki;

using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Threading.Tasks;
using Heimdall.Contracts.Sanitization;
using Heimdall.Infrastructure.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>An issued MQTT device certificate and how it travels to the agent.</summary>
/// <param name="Issued">The registry entry and PEMs.</param>
/// <param name="Bundle">The certificate followed by its issuer, as the agent receives it.</param>
/// <param name="PublicKeySha256">SHA-256 of the certificate's public key (upper-case hex): what the agent logs.</param>
/// <param name="Thumbprint">The new certificate's thumbprint.</param>
/// <param name="Queued">Whether the signed configuration update that delivers it was queued.</param>
public sealed record MqttDeviceCertificateIssue(IssuedCertificate Issued, string Bundle, string PublicKeySha256, string Thumbprint, bool Queued);

/// <summary>
/// Issues an agent's MQTT device certificate from a signing request its host generated and queues it for the agent as
/// <c>MqttClientCertificatePem</c> in a signed <c>SET_MASTER_POLICY</c> (security review r10 C-1). One path for the first
/// certificate (an administrator, <c>POST certificatemanagement/mqtt-device</c>) and for the agent's own renewal over its
/// certificate-authenticated MQTT session (<c>MqttDeviceCertificateRenewalService</c>): the certificate names the client
/// PC's machine identifier (and host name when it is a DNS name), whatever the request asks for; only the request's public
/// key is used. Writes an audit row.
/// </summary>
public static class MqttDeviceCertificateIssuance
{
    /// <summary>Configuration key of the agent's MQTT device certificate (<c>AgentConfig.MqttClientCertificatePem</c>).</summary>
    public const string ConfigKey = "MqttClientCertificatePem";

    /// <summary>Audit action of a certificate an administrator issued.</summary>
    public const string IssuedAuditAction = "MqttDeviceCertificateIssued";

    /// <summary>Audit action of a certificate the agent renewed itself.</summary>
    public const string RenewedAuditAction = "MqttDeviceCertificateRenewed";

    /// <summary>
    /// Issues and queues. <see cref="ArgumentException"/> for a request the PKI refuses (unreadable CSR, a tenant issuing for
    /// a client PC that is not its own).
    /// </summary>
    /// <param name="pki">The PKI.</param>
    /// <param name="dbFactory">Where the command and the audit row go.</param>
    /// <param name="signer">Signs the configuration update; without a signing key nothing is queued.</param>
    /// <param name="pc">The client PC (it must have a machine identifier).</param>
    /// <param name="csrPem">The PKCS#10 request.</param>
    /// <param name="validityDays">Validity (default 365, at most the CA's).</param>
    /// <param name="issuedBy">Audit name of the issuer.</param>
    /// <param name="organizationScope">The issuing caller's organisation (tenant rules apply), null for the platform.</param>
    /// <param name="auditAction"><see cref="IssuedAuditAction"/> or <see cref="RenewedAuditAction"/>.</param>
    /// <param name="auditDetails">Extra audit fields (the renewed certificate's thumbprint).</param>
    public static async Task<MqttDeviceCertificateIssue> IssueAndQueueAsync(
        PkiService pki, IDbContextFactory<AppDbContext> dbFactory, ICommandSigner? signer, ClientPc pc, string csrPem, int? validityDays,
        string issuedBy, string? organizationScope, string auditAction = IssuedAuditAction, IReadOnlyDictionary<string, string?>? auditDetails = null)
    {
        ArgumentNullException.ThrowIfNull(pki);
        ArgumentNullException.ThrowIfNull(pc);
        if (string.IsNullOrWhiteSpace(pc.MachineIdentifier)) throw new ArgumentException("The client PC has no machine identifier yet: its agent has not reported.");

        var issued = await pki.IssueAsync(new IssueCertificateRequest
        {
            Kind = "computer",
            ClientPcId = pc.Id,
            MachineIdentifier = pc.MachineIdentifier,
            Hostname = HostNames.NormalizeOrNull(pc.Hostname),
            CommonName = pc.MachineIdentifier,
            CsrPem = csrPem,
            ValidityDays = validityDays,
        }, issuedBy, organizationScope).ConfigureAwait(false);

        using var leaf = X509Certificate2.CreateFromPem(issued.CertificatePem);
        var fingerprint = Convert.ToHexString(SHA256.HashData(leaf.PublicKey.ExportSubjectPublicKeyInfo()));
        var bundle = issued.CertificatePem.TrimEnd() + "\n" + issued.IssuerPem.TrimEnd() + "\n";
        var now = DateTimeOffset.UtcNow;

        await using var write = await dbFactory.CreateDbContextAsync().ConfigureAwait(false);
        var queued = false;
        if (signer is { CanSign: true })
        {
            write.QueuedAgentCommands.Add(signer.Sign(new QueuedAgentCommand
            {
                ClientPcId = pc.Id,
                OrganizationId = pc.OrganizationId,
                Type = TrustBundleDistributor.CommandType,
                Payload = JsonSerializer.Serialize(new Dictionary<string, string> { [ConfigKey] = bundle }),
                CreatedBy = StringSanitizer.Truncate(issuedBy, 255),
                CreatedAt = now
            }, pc.MachineIdentifier));
            queued = true;
        }

        var details = new Dictionary<string, string?>
        {
            ["machineIdentifier"] = pc.MachineIdentifier,
            ["thumbprint"] = leaf.Thumbprint,
            ["publicKeySha256"] = fingerprint,
            ["validTo"] = issued.Record.ValidTo.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
            ["queued"] = queued ? "true" : "false",
        };
        if (auditDetails != null)
        {
            foreach (var (key, value) in auditDetails) details[key] = value;
        }

        write.AuditLogs.Add(new AuditLog
        {
            UserId = StringSanitizer.Truncate(issuedBy, 128),
            UserName = StringSanitizer.Truncate(issuedBy, 255),
            Action = auditAction,
            EntityType = nameof(ClientPc),
            EntityId = pc.Id.ToString(),
            NewValuesJson = JsonSerializer.Serialize(details),
            OrganizationId = pc.OrganizationId,
            Timestamp = now
        });
        await write.SaveChangesAsync().ConfigureAwait(false);
        return new MqttDeviceCertificateIssue(issued, bundle, fingerprint, leaf.Thumbprint, queued);
    }
}
