namespace Heimdall.Backend.Api.Services.Mqtt;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Services.Pki;
using Heimdall.Contracts.Sanitization;
using Heimdall.Infrastructure.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Outcome of a renewal request (<see cref="IMqttDeviceCertificateRenewal.RenewAsync"/>).</summary>
public enum MqttDeviceCertificateRenewalStatus
{
    /// <summary>Issued and queued for the device.</summary>
    Issued,

    /// <summary>Refused: the device renewed too recently, or sends requests too fast.</summary>
    RateLimited,

    /// <summary>Refused: the session's certificate is no longer valid (revoked, expired, not registered) or the device is not pinned.</summary>
    NotAuthorized,

    /// <summary>Refused: the payload is not a usable PKCS#10 request.</summary>
    InvalidRequest,

    /// <summary>The PKI, the database or command signing is unavailable; the device asks again later.</summary>
    Unavailable
}

/// <summary>Outcome of a renewal request.</summary>
/// <param name="Status">What happened.</param>
/// <param name="Reason">Why it was refused (for the log); null when issued.</param>
/// <param name="Thumbprint">The new certificate's thumbprint when issued.</param>
public sealed record MqttDeviceCertificateRenewalResult(MqttDeviceCertificateRenewalStatus Status, string? Reason, string? Thumbprint = null)
{
    public static MqttDeviceCertificateRenewalResult Refused(MqttDeviceCertificateRenewalStatus status, string reason) => new(status, reason);
}

/// <summary>
/// Renews an agent's MQTT device certificate on request of the device itself, over the MQTT session the embedded broker
/// authenticated with that certificate (topic <c>heimdall/devices/{id}/certificate_renewal</c>, payload a PKCS#10 request).
/// </summary>
public interface IMqttDeviceCertificateRenewal
{
    /// <param name="machineTopicId">The session's device (topic form of its machine identifier).</param>
    /// <param name="sessionCertificate">The client certificate the session authenticated with (DER).</param>
    /// <param name="payload">The request (PEM, UTF-8).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task<MqttDeviceCertificateRenewalResult> RenewAsync(string machineTopicId, byte[] sessionCertificate, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default);
}

/// <summary>
/// <see cref="IMqttDeviceCertificateRenewal"/>: the session's certificate is checked again exactly as at CONNECT
/// (<see cref="IMqttDeviceAuthenticator.CheckCertificateAsync"/>: chain, time validity, registry, revocation, client PC and
/// organisation), the device must still be pinned, and then <see cref="MqttDeviceCertificateIssuance"/> issues a certificate
/// for the same client PC, machine identifier and organisation, for the request's public key, with the lifetime of the
/// certificate it replaces, and queues it as <c>MqttClientCertificatePem</c> in a signed configuration update. Limits: one
/// request per device per <see cref="MinimumRequestInterval"/> (in memory), one issued renewal per device per
/// <see cref="MinimumRenewalInterval"/> (audit rows, so it survives restarts). The replaced certificate is not revoked: it
/// stays valid until it expires, so a device whose new certificate is lost on the way, or whose first connection with it
/// fails, keeps working; an administrator revokes it under PKI when that matters.
/// </summary>
public sealed class MqttDeviceCertificateRenewalService : IMqttDeviceCertificateRenewal
{
    /// <summary>A device may send one renewal request per minute; more are refused without touching the database.</summary>
    public static readonly TimeSpan MinimumRequestInterval = TimeSpan.FromMinutes(1);

    /// <summary>A device gets at most one renewed certificate per 12 hours.</summary>
    public static readonly TimeSpan MinimumRenewalInterval = TimeSpan.FromHours(12);

    /// <summary>The largest request accepted (a PEM PKCS#10 request of an RSA-4096 key is about 2 KB).</summary>
    public const int MaxRequestBytes = 16 * 1024;

    /// <summary>Audit name of the renewals (<c>issuedBy</c>).</summary>
    public const string Issuer = "mqtt-device-renewal";

    private const int MaxTrackedDevices = 100_000;

    private readonly IServiceScopeFactory _scopes;
    private readonly IMqttDeviceAuthenticator _authenticator;
    private readonly ILogger<MqttDeviceCertificateRenewalService> _logger;
    private readonly TimeProvider _clock;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastRequest = new(StringComparer.Ordinal);

    public MqttDeviceCertificateRenewalService(IServiceScopeFactory scopes, IMqttDeviceAuthenticator authenticator, ILogger<MqttDeviceCertificateRenewalService> logger,
        TimeProvider? clock = null)
    {
        _scopes = scopes;
        _authenticator = authenticator;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <inheritdoc />
    public async Task<MqttDeviceCertificateRenewalResult> RenewAsync(string machineTopicId, byte[] sessionCertificate, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        var result = await RenewCoreAsync(machineTopicId, sessionCertificate, payload, cancellationToken).ConfigureAwait(false);
        if (result.Status == MqttDeviceCertificateRenewalStatus.Issued)
            _logger.LogInformation("MQTT device {Device} renewed its certificate: {Thumbprint} issued and queued", machineTopicId, result.Thumbprint);
        else
            _logger.LogWarning("MQTT device {Device}: certificate renewal refused ({Status}): {Reason}", machineTopicId, result.Status, result.Reason);
        return result;
    }

    private async Task<MqttDeviceCertificateRenewalResult> RenewCoreAsync(string machineTopicId, byte[] sessionCertificate, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
    {
        var now = _clock.GetUtcNow();
        if (_lastRequest.TryGetValue(machineTopicId, out var last) && now - last < MinimumRequestInterval)
            return MqttDeviceCertificateRenewalResult.Refused(MqttDeviceCertificateRenewalStatus.RateLimited, $"one request per {MinimumRequestInterval.TotalSeconds:0} s");
        if (_lastRequest.Count >= MaxTrackedDevices) _lastRequest.Clear();
        _lastRequest[machineTopicId] = now;

        if (payload.Length == 0 || payload.Length > MaxRequestBytes)
            return MqttDeviceCertificateRenewalResult.Refused(MqttDeviceCertificateRenewalStatus.InvalidRequest, $"the request must be a PEM PKCS#10 request of at most {MaxRequestBytes} bytes");
        string csrPem;
        try
        {
            csrPem = new UTF8Encoding(false, true).GetString(payload.Span);
        }
        catch (DecoderFallbackException)
        {
            return MqttDeviceCertificateRenewalResult.Refused(MqttDeviceCertificateRenewalStatus.InvalidRequest, "the request is not UTF-8 text");
        }
        if (!csrPem.Contains("-----BEGIN CERTIFICATE REQUEST-----", StringComparison.Ordinal))
            return MqttDeviceCertificateRenewalResult.Refused(MqttDeviceCertificateRenewalStatus.InvalidRequest, "the request is not a PEM certificate request");

        using var current = X509CertificateLoader.LoadCertificate(sessionCertificate);
        MqttDeviceCertificateCheck check;
        bool pinned;
        try
        {
            // The session may have been opened before the certificate was revoked or expired: check it again, as at CONNECT.
            check = await _authenticator.CheckCertificateAsync(current, cancellationToken).ConfigureAwait(false);
            if (!check.Valid)
                return MqttDeviceCertificateRenewalResult.Refused(MqttDeviceCertificateRenewalStatus.NotAuthorized, $"the session's certificate is no longer valid: {check.Reason}");
            if (!string.Equals(Heimdall.Contracts.Mqtt.MqttTopics.SanitizeIdentifier(check.MachineIdentifier!), machineTopicId, StringComparison.Ordinal))
                return MqttDeviceCertificateRenewalResult.Refused(MqttDeviceCertificateRenewalStatus.NotAuthorized, "the session's certificate names another device");
            pinned = await _authenticator.IsPinnedAsync(machineTopicId, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "MQTT device {Device}: certificate renewal could not check the session's certificate", machineTopicId);
            return MqttDeviceCertificateRenewalResult.Refused(MqttDeviceCertificateRenewalStatus.Unavailable, "the certificate registry is unavailable");
        }
        if (!pinned)
            return MqttDeviceCertificateRenewalResult.Refused(MqttDeviceCertificateRenewalStatus.NotAuthorized, "the device is not pinned to a certificate (its pin was removed)");

        using var scope = _scopes.CreateScope();
        var dbFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var pki = scope.ServiceProvider.GetRequiredService<PkiService>();
        var signer = scope.ServiceProvider.GetService<ICommandSigner>();
        if (signer is not { CanSign: true })
            return MqttDeviceCertificateRenewalResult.Refused(MqttDeviceCertificateRenewalStatus.Unavailable, "command signing is unavailable, the certificate could not be delivered");

        ClientPc? pc;
        string? organizationId;
        await using (var db = await dbFactory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false))
        {
            var thumbprint = current.Thumbprint;
            var record = await db.ClientCertificates.AsNoTracking().IgnoreQueryFilters()
                .Where(c => c.Thumbprint == thumbprint)
                .Select(c => new { c.ClientPcId, c.OrganizationId })
                .FirstAsync(cancellationToken).ConfigureAwait(false);
            organizationId = record.OrganizationId;
            pc = record.ClientPcId is { } issuedFor
                ? await db.ClientPcs.AsNoTracking().IgnoreQueryFilters().FirstOrDefaultAsync(p => p.Id == issuedFor, cancellationToken).ConfigureAwait(false)
                : await db.ClientPcs.AsNoTracking().IgnoreQueryFilters().WithMachineIdentifier(check.MachineIdentifier).FirstOrDefaultAsync(cancellationToken).ConfigureAwait(false);
            if (pc == null || !string.Equals(pc.MachineIdentifier, check.MachineIdentifier, StringComparison.Ordinal))
                return MqttDeviceCertificateRenewalResult.Refused(MqttDeviceCertificateRenewalStatus.NotAuthorized, "no client PC has the certificate's machine identifier");

            var since = now - MinimumRenewalInterval;
            var pcId = pc.Id.ToString();
            var recent = await db.AuditLogs.AsNoTracking().IgnoreQueryFilters()
                .AnyAsync(a => a.Action == MqttDeviceCertificateIssuance.RenewedAuditAction && a.EntityId == pcId && a.Timestamp > since, cancellationToken)
                .ConfigureAwait(false);
            if (recent)
                return MqttDeviceCertificateRenewalResult.Refused(MqttDeviceCertificateRenewalStatus.RateLimited,
                    $"the device renewed its certificate less than {MinimumRenewalInterval.TotalHours:0} h ago; that certificate is on its way with the next command delivery");
        }

        var lifetimeDays = (int)Math.Clamp(Math.Round((current.NotAfter - current.NotBefore).TotalDays), 1, 3650);
        try
        {
            var issue = await MqttDeviceCertificateIssuance.IssueAndQueueAsync(pki, dbFactory, signer, pc, csrPem, lifetimeDays, Issuer, organizationId,
                MqttDeviceCertificateIssuance.RenewedAuditAction, new Dictionary<string, string?> { ["renewedThumbprint"] = current.Thumbprint }).ConfigureAwait(false);
            return new MqttDeviceCertificateRenewalResult(MqttDeviceCertificateRenewalStatus.Issued, null, issue.Thumbprint);
        }
        catch (ArgumentException ex)
        {
            return MqttDeviceCertificateRenewalResult.Refused(MqttDeviceCertificateRenewalStatus.InvalidRequest, StringSanitizer.StripCrlf(ex.Message));
        }
        catch (Exception ex) when (ex is CryptographicException or InvalidOperationException or DbUpdateException)
        {
            _logger.LogError(ex, "MQTT device {Device}: certificate renewal failed", machineTopicId);
            return MqttDeviceCertificateRenewalResult.Refused(MqttDeviceCertificateRenewalStatus.Unavailable, "the PKI could not issue the certificate");
        }
    }
}
