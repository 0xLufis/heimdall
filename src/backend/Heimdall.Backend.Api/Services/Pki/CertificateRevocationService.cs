namespace Heimdall.Backend.Api.Services.Pki;

using System;
using System.Collections.Generic;
using System.Formats.Asn1;
using System.Linq;
using System.Numerics;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

/// <summary>
/// Revocation status of Heimdall-issued certificates for relying parties outside the backend: a CRL per
/// Heimdall issuing CA (RFC 5280) and a minimal OCSP responder (RFC 6960, lightweight profile of RFC 5019:
/// responses are signed by the issuing CA itself, nonces are not echoed, responses are cached).
/// The source of truth is <c>client_certificates</c> (<see cref="ClientCertificateRecord.Status"/> = Revoked).
/// </summary>
public sealed class CertificateRevocationService
{
    /// <summary>nextUpdate of a CRL: relying parties fetch a new one at the latest after this.</summary>
    public static readonly TimeSpan CrlValidity = TimeSpan.FromDays(7);
    /// <summary>nextUpdate of an OCSP response.</summary>
    public static readonly TimeSpan OcspValidity = TimeSpan.FromHours(1);
    /// <summary>How long a built CRL / OCSP answer is reused in this process (revocations here clear it at once).</summary>
    public static readonly TimeSpan ResponseCacheTtl = TimeSpan.FromMinutes(5);
    /// <summary>Most single requests answered in one OCSP request.</summary>
    public const int MaxOcspRequestsPerCall = 10;
    /// <summary>Largest OCSP request body accepted.</summary>
    public const int MaxOcspRequestBytes = 16 * 1024;

    public const string CrlContentType = "application/pkix-crl";
    public const string OcspRequestContentType = "application/ocsp-request";
    public const string OcspResponseContentType = "application/ocsp-response";
    public const string RevokedStatus = "Revoked";

    private const string OidOcspBasic = "1.3.6.1.5.5.7.48.1.1";
    private const string OidSha256WithRsa = "1.2.840.113549.1.1.11";

    /// <summary>Changes on every revocation in this process; part of every cache key.</summary>
    private static long _revocationVersion;

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly IMemoryCache? _cache;
    private readonly ILogger<CertificateRevocationService> _logger;
    private readonly TimeProvider _clock;

    public CertificateRevocationService(IDbContextFactory<AppDbContext> dbFactory, ILogger<CertificateRevocationService> logger,
        IMemoryCache? cache = null, TimeProvider? clock = null)
    {
        _dbFactory = dbFactory;
        _logger = logger;
        _cache = cache;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>OCSP responseStatus values (RFC 6960 section 4.2.1).</summary>
    public enum OcspResponseStatus
    {
        Successful = 0,
        MalformedRequest = 1,
        InternalError = 2,
        TryLater = 3,
        SigRequired = 5,
        Unauthorized = 6
    }

    /// <summary>Marks a certificate revoked (time and RFC 5280 reason) and drops cached CRL / OCSP answers.</summary>
    public static void MarkRevoked(ClientCertificateRecord record, X509RevocationReason reason, DateTimeOffset at, string? revokedBy = null)
    {
        record.Status = RevokedStatus;
        // The first revocation's time and actor stay (a later call only changes the reason).
        if (record.RevokedAt == null) record.RevokedBy = revokedBy;
        record.RevokedAt ??= at;
        record.RevocationReason = reason.ToString();
        Interlocked.Increment(ref _revocationVersion);
    }

    /// <summary>Parses a reason name or number; unknown or empty is <see cref="X509RevocationReason.Unspecified"/>.</summary>
    public static X509RevocationReason ParseReason(string? reason) =>
        Enum.TryParse<X509RevocationReason>(reason, true, out var parsed) && Enum.IsDefined(parsed) && parsed != X509RevocationReason.RemoveFromCrl
            ? parsed
            : X509RevocationReason.Unspecified;

    /// <summary>Heimdall CA rows that can sign (have their key), newest first.</summary>
    private static Task<List<TrustedCaCertificate>> SigningCasAsync(AppDbContext db, CancellationToken cancellationToken) =>
        db.TrustedCaCertificates.AsNoTracking()
            .Where(c => (c.Status == "Active" || c.Status == "Superseded") && c.PrivateKeyPem != null && c.RawPem != null &&
                        (c.Source == TrustSources.HeimdallSelfSigned || c.Source == TrustSources.HeimdallSubordinate))
            .OrderByDescending(c => c.Status == "Active").ThenByDescending(c => c.CreatedAt)
            .ToListAsync(cancellationToken);

    // ------------------------------------------------------------------ CRL

    /// <summary>
    /// DER CRL of a Heimdall CA: the active one, or the one with <paramref name="caThumbprint"/> (a superseded CA
    /// still answers for the certificates it issued). Null when there is no such CA.
    /// </summary>
    public async Task<byte[]?> GetCrlAsync(string? caThumbprint = null, CancellationToken cancellationToken = default)
    {
        var key = $"pki:crl:{caThumbprint?.ToUpperInvariant() ?? "active"}:{Interlocked.Read(ref _revocationVersion)}";
        if (_cache != null && _cache.TryGetValue(key, out byte[]? cached)) return cached;

        await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
        var cas = await SigningCasAsync(db, cancellationToken);
        var row = caThumbprint == null
            ? cas.FirstOrDefault(c => c.Status == "Active")
            : cas.FirstOrDefault(c => string.Equals(c.Thumbprint, caThumbprint, StringComparison.OrdinalIgnoreCase));
        if (row == null) return null;

        using var issuer = X509Certificate2.CreateFromPem(row.RawPem!, row.PrivateKeyPem!);
        var now = _clock.GetUtcNow();
        var revoked = await db.ClientCertificates.AsNoTracking()
            .Where(c => c.Status == RevokedStatus && c.Issuer == issuer.Subject && c.SerialNumber != null && c.ValidTo > now)
            .Select(c => new { c.SerialNumber, c.RevokedAt, c.RevocationReason, c.CreatedAt })
            .ToListAsync(cancellationToken);

        var builder = new CertificateRevocationListBuilder();
        foreach (var entry in revoked)
        {
            builder.AddEntry(Convert.FromHexString(entry.SerialNumber!), entry.RevokedAt ?? entry.CreatedAt, ParseReason(entry.RevocationReason));
        }
        // A CRL number must increase with every CRL a CA issues; milliseconds since the epoch do without state.
        var crlNumber = new BigInteger(now.ToUnixTimeMilliseconds());
        var crl = builder.Build(issuer, crlNumber, now.Add(CrlValidity), HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1, now);
        _cache?.Set(key, crl, ResponseCacheTtl);
        _logger.LogDebug("Built CRL #{Number} of {Ca} with {Count} entries", crlNumber, issuer.Subject, revoked.Count);
        return crl;
    }

    /// <summary>
    /// CRL distribution point and OCSP access extensions for certificates issued while
    /// <paramref name="publicBaseUrl"/> (<c>HEIMDALL_PKI_PUBLIC_URL</c>) is configured; none otherwise.
    /// </summary>
    public static IEnumerable<X509Extension> DistributionExtensions(string? publicBaseUrl, string caThumbprint)
    {
        if (string.IsNullOrWhiteSpace(publicBaseUrl) || !Uri.TryCreate(publicBaseUrl.TrimEnd('/'), UriKind.Absolute, out var baseUri)) yield break;
        var root = baseUri.ToString().TrimEnd('/') + "/api/v1/certificatemanagement";
        yield return CertificateRevocationListBuilder.BuildCrlDistributionPointExtension(new[] { $"{root}/crl?ca={caThumbprint}" });
        yield return new X509AuthorityInformationAccessExtension(new[] { $"{root}/ocsp" }, null);
    }

    // ------------------------------------------------------------------ OCSP

    private sealed record CertId(byte[] Encoded, HashAlgorithmName Hash, byte[] IssuerNameHash, byte[] IssuerKeyHash, string Serial);

    /// <summary>Answers a DER OCSPRequest with a DER OCSPResponse (never throws for bad input).</summary>
    public async Task<byte[]> RespondAsync(byte[] request, CancellationToken cancellationToken = default)
    {
        List<CertId> ids;
        try
        {
            ids = ParseRequest(request);
        }
        catch (Exception ex) when (ex is AsnContentException or CryptographicException or FormatException or ArgumentException)
        {
            return StatusOnly(OcspResponseStatus.MalformedRequest);
        }
        if (ids.Count == 0 || ids.Count > MaxOcspRequestsPerCall) return StatusOnly(OcspResponseStatus.MalformedRequest);

        var key = "pki:ocsp:" + Convert.ToHexString(SHA256.HashData(ids.SelectMany(i => i.Encoded).ToArray())) + ":" + Interlocked.Read(ref _revocationVersion);
        if (_cache != null && _cache.TryGetValue(key, out byte[]? cached)) return cached!;

        try
        {
            await using var db = await _dbFactory.CreateDbContextAsync(cancellationToken);
            var cas = new List<X509Certificate2>();
            try
            {
                foreach (var row in await SigningCasAsync(db, cancellationToken))
                {
                    cas.Add(X509Certificate2.CreateFromPem(row.RawPem!, row.PrivateKeyPem!));
                }

                // All single requests must name the same Heimdall CA: it signs the response.
                var issuer = cas.FirstOrDefault(ca => Matches(ids[0], ca));
                if (issuer == null || ids.Any(id => !Matches(id, issuer))) return StatusOnly(OcspResponseStatus.Unauthorized);

                // Stored serials are X509Certificate2.SerialNumber (hex of the DER integer, possibly with leading zeros).
                var serials = ids.Select(i => i.Serial).ToList();
                var storedForms = serials.SelectMany(s => new[] { s, "0" + s, "00" + s, "000" + s }).Distinct().ToList();
                var records = (await db.ClientCertificates.AsNoTracking()
                        .Where(c => c.Issuer == issuer.Subject && c.SerialNumber != null && storedForms.Contains(c.SerialNumber))
                        .Select(c => new { c.SerialNumber, c.Status, c.RevokedAt, c.RevocationReason, c.CreatedAt })
                        .ToListAsync(cancellationToken))
                    .Where(c => serials.Contains(NormalizeSerial(c.SerialNumber!)))
                    .ToDictionary(c => NormalizeSerial(c.SerialNumber!));

                var now = _clock.GetUtcNow();
                var answers = ids.Select(id => records.TryGetValue(id.Serial, out var r)
                    ? (id, r.Status == RevokedStatus ? CertStatus.Revoked : CertStatus.Good, (DateTimeOffset?)(r.RevokedAt ?? r.CreatedAt), ParseReason(r.RevocationReason))
                    : (id, CertStatus.Unknown, null, X509RevocationReason.Unspecified)).ToList();
                var response = BuildSuccessfulResponse(issuer, answers, now);
                _cache?.Set(key, response, ResponseCacheTtl);
                return response;
            }
            finally
            {
                foreach (var ca in cas) ca.Dispose();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "OCSP responder failed");
            return StatusOnly(OcspResponseStatus.InternalError);
        }
    }

    private enum CertStatus { Good, Revoked, Unknown }

    private static string NormalizeSerial(string hex) => hex.TrimStart('0').ToUpperInvariant();

    private static string NormalizeSerial(ReadOnlySpan<byte> bytes)
    {
        var start = 0;
        while (start < bytes.Length - 1 && bytes[start] == 0) start++;
        return NormalizeSerial(Convert.ToHexString(bytes[start..]));
    }

    private static bool Matches(CertId id, X509Certificate2 ca) =>
        CryptographicOperations.FixedTimeEquals(Hash(id.Hash, ca.SubjectName.RawData), id.IssuerNameHash)
        && CryptographicOperations.FixedTimeEquals(Hash(id.Hash, ca.PublicKey.EncodedKeyValue.RawData), id.IssuerKeyHash);

    private static byte[] Hash(HashAlgorithmName algorithm, byte[] data) => algorithm.Name switch
    {
        "SHA1" => SHA1.HashData(data),
        "SHA256" => SHA256.HashData(data),
        "SHA384" => SHA384.HashData(data),
        "SHA512" => SHA512.HashData(data),
        _ => throw new CryptographicException("Unsupported hash algorithm.")
    };

    private static HashAlgorithmName HashFromOid(string oid) => oid switch
    {
        "1.3.14.3.2.26" => HashAlgorithmName.SHA1,
        "2.16.840.1.101.3.4.2.1" => HashAlgorithmName.SHA256,
        "2.16.840.1.101.3.4.2.2" => HashAlgorithmName.SHA384,
        "2.16.840.1.101.3.4.2.3" => HashAlgorithmName.SHA512,
        _ => throw new CryptographicException($"Unsupported CertID hash algorithm {oid}.")
    };

    /// <summary>The CertIDs of an OCSPRequest. Request signatures and extensions (nonce) are ignored.</summary>
    private static List<CertId> ParseRequest(byte[] der)
    {
        var outer = new AsnReader(der, AsnEncodingRules.DER);
        var ocspRequest = outer.ReadSequence();
        outer.ThrowIfNotEmpty();
        var tbs = ocspRequest.ReadSequence();
        if (tbs.HasData && tbs.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 0))) tbs.ReadEncodedValue(); // version
        if (tbs.HasData && tbs.PeekTag().HasSameClassAndValue(new Asn1Tag(TagClass.ContextSpecific, 1))) tbs.ReadEncodedValue(); // requestorName
        var list = tbs.ReadSequence();
        var result = new List<CertId>();
        while (list.HasData)
        {
            var single = list.ReadSequence();
            var encoded = single.PeekEncodedValue().ToArray();
            var certId = single.ReadSequence();
            var algorithm = certId.ReadSequence();
            var hash = HashFromOid(algorithm.ReadObjectIdentifier());
            var nameHash = certId.ReadOctetString();
            var keyHash = certId.ReadOctetString();
            var serial = certId.ReadIntegerBytes();
            result.Add(new CertId(encoded, hash, nameHash, keyHash, NormalizeSerial(serial.Span)));
            if (result.Count > MaxOcspRequestsPerCall) break;
        }
        return result;
    }

    /// <summary>An OCSPResponse carrying only an error status.</summary>
    public static byte[] StatusOnly(OcspResponseStatus status)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            writer.WriteEnumeratedValue(status);
        }
        return writer.Encode();
    }

    private static byte[] BuildSuccessfulResponse(X509Certificate2 issuer,
        IReadOnlyList<(CertId Id, CertStatus Status, DateTimeOffset? RevokedAt, X509RevocationReason Reason)> answers, DateTimeOffset now)
    {
        // Generalized times without fractions, as DER requires.
        var producedAt = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, now.Minute, now.Second, TimeSpan.Zero);

        var tbs = new AsnWriter(AsnEncodingRules.DER);
        using (tbs.PushSequence())                                                     // ResponseData
        {
            using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 2, true)))   // responderID byKey
            {
                tbs.WriteOctetString(SHA1.HashData(issuer.PublicKey.EncodedKeyValue.RawData));
            }
            tbs.WriteGeneralizedTime(producedAt, omitFractionalSeconds: true);
            using (tbs.PushSequence())                                                 // responses
            {
                foreach (var answer in answers)
                {
                    using (tbs.PushSequence())                                         // SingleResponse
                    {
                        tbs.WriteEncodedValue(answer.Id.Encoded);
                        switch (answer.Status)
                        {
                            case CertStatus.Good:
                                tbs.WriteNull(new Asn1Tag(TagClass.ContextSpecific, 0));
                                break;
                            case CertStatus.Revoked:
                                using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1, true)))
                                {
                                    var at = answer.RevokedAt!.Value.ToUniversalTime();
                                    tbs.WriteGeneralizedTime(new DateTimeOffset(at.Year, at.Month, at.Day, at.Hour, at.Minute, at.Second, TimeSpan.Zero), omitFractionalSeconds: true);
                                    using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
                                    {
                                        tbs.WriteEnumeratedValue(answer.Reason);
                                    }
                                }
                                break;
                            default:
                                tbs.WriteNull(new Asn1Tag(TagClass.ContextSpecific, 2));
                                break;
                        }
                        tbs.WriteGeneralizedTime(producedAt, omitFractionalSeconds: true);  // thisUpdate
                        using (tbs.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
                        {
                            tbs.WriteGeneralizedTime(producedAt.Add(OcspValidity), omitFractionalSeconds: true);  // nextUpdate
                        }
                    }
                }
            }
        }
        var tbsBytes = tbs.Encode();

        using var key = issuer.GetRSAPrivateKey() ?? throw new CryptographicException("The Heimdall CA key is not an RSA key.");
        var signature = key.SignData(tbsBytes, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);

        var basic = new AsnWriter(AsnEncodingRules.DER);
        using (basic.PushSequence())                                                   // BasicOCSPResponse
        {
            basic.WriteEncodedValue(tbsBytes);
            using (basic.PushSequence())
            {
                basic.WriteObjectIdentifier(OidSha256WithRsa);
                basic.WriteNull();
            }
            basic.WriteBitString(signature);
        }

        var response = new AsnWriter(AsnEncodingRules.DER);
        using (response.PushSequence())                                                // OCSPResponse
        {
            response.WriteEnumeratedValue(OcspResponseStatus.Successful);
            using (response.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true)))
            {
                using (response.PushSequence())                                        // ResponseBytes
                {
                    response.WriteObjectIdentifier(OidOcspBasic);
                    response.WriteOctetString(basic.Encode());
                }
            }
        }
        return response.Encode();
    }
}
