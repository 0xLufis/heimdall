namespace Heimdall.Backend.Api.Services.Pki;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;
using Heimdall.Contracts.Sanitization;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

/// <summary>
/// Heimdall's PKI: the trust store (<c>trusted_ca_certificates</c>), Heimdall's own CA (self-signed
/// or subordinate to an AD / enterprise CA), issuance of user and computer certificates, chain
/// validation with revocation of Heimdall-issued certificates, and identity mapping
/// (user certificate → Better-Auth user, computer certificate → ClientPc).
/// BCL only: X509Certificate2, X509Chain, CertificateRequest, RSA.
/// </summary>
public class PkiService
{
    public const string HeimdallRootSubject = "CN=Heimdall Project Industrial Root CA, O=Enterprise Factory Automation, C=US";
    public const string ServerSigningProfile = "Heimdall-Server-Signing";
    public static readonly string[] TrustedStatuses = { "Active", "Superseded" };

    private readonly IDbContextFactory<AppDbContext> _dbFactory;
    private readonly ILogger<PkiService> _logger;
    private readonly X509RevocationMode _externalRevocationMode;
    private readonly string? _publicBaseUrl;
    private readonly IReadOnlyList<string> _platformHostnames;

    /// <summary>
    /// Host names of the platform (the MQTT broker agents connect to, the backend, the web app), comma-separated. A tenant
    /// cannot get a computer certificate for them (review sweep-08: agents accept a Heimdall-issued certificate for the
    /// broker's host name as the broker). The host of <see cref="PublicUrlConfigKey"/>, a non-loopback
    /// <c>MQTT_BROKER_HOST</c> and the broker's TLS host names (<c>MQTT_TLS_HOSTNAMES</c>) are reserved as well.
    /// </summary>
    public const string PlatformHostnamesConfigKey = "HEIMDALL_PLATFORM_HOSTNAMES";

    /// <summary>
    /// Public base URL under which relying parties reach the backend's PKI endpoints. When set, issued
    /// certificates carry a CRL distribution point and an OCSP responder URL (<see cref="CertificateRevocationService"/>).
    /// </summary>
    public const string PublicUrlConfigKey = "HEIMDALL_PKI_PUBLIC_URL";

    public PkiService(IDbContextFactory<AppDbContext> dbFactory, ILogger<PkiService> logger, IConfiguration? configuration = null)
    {
        _dbFactory = dbFactory;
        _logger = logger;
        _externalRevocationMode = Enum.TryParse<X509RevocationMode>(configuration?["Heimdall:Pki:ExternalRevocationMode"], true, out var mode)
            ? mode
            : X509RevocationMode.NoCheck;
        _publicBaseUrl = configuration?[PublicUrlConfigKey];
        _platformHostnames = PlatformHostnames(configuration);
    }

    /// <summary>The reserved platform host names (<see cref="PlatformHostnamesConfigKey"/>), lower case, without a trailing dot.</summary>
    public static IReadOnlyList<string> PlatformHostnames(IConfiguration? configuration)
    {
        var names = new List<string>();
        names.AddRange((configuration?[PlatformHostnamesConfigKey] ?? string.Empty).Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        if (Uri.TryCreate(configuration?[PublicUrlConfigKey], UriKind.Absolute, out var publicUrl)) names.Add(publicUrl.Host);
        // The names in the embedded broker's TLS certificate (MQTT_TLS_HOSTNAMES / Mqtt:TlsHostNames): agents accept a Heimdall
        // CA certificate for them as their broker.
        foreach (var key in new[] { "MQTT_TLS_HOSTNAMES", "Mqtt:TlsHostNames" })
        {
            names.AddRange((configuration?[key] ?? string.Empty).Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        }
        foreach (var key in new[] { "MQTT_BROKER_HOST", "Mqtt:BrokerHost" })
        {
            string? host = configuration?[key]?.Trim();
            bool loopback = string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase)
                            || (System.Net.IPAddress.TryParse(host, out var address) && System.Net.IPAddress.IsLoopback(address));
            if (!string.IsNullOrEmpty(host) && !loopback) names.Add(host);
        }
        return names.Select(NormalizeHostname).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).ToList();
    }

    private static string NormalizeHostname(string name) => name.Trim().TrimEnd('.').ToLowerInvariant();

    private bool IsPlatformHostname(string name) => _platformHostnames.Contains(NormalizeHostname(name), StringComparer.Ordinal);

    /// <summary>
    /// A tenant's computer certificate names one of the tenant's own client PCs (review sweep-08: any host name and machine
    /// identifier used to be accepted, so a tenant IT administrator could obtain a Heimdall certificate that agents of every
    /// tenant accepted as their MQTT broker): its host name (or an FQDN whose first label it is) and / or its machine
    /// identifier, the client PC given by id if any, a common name that is one of those, and never a platform host name.
    /// </summary>
    private async Task EnsureTenantMayIssueComputerAsync(IssueCertificateRequest request, string organizationId)
    {
        string? hostname = string.IsNullOrWhiteSpace(request.Hostname) ? null : request.Hostname.Trim();
        string? machineIdentifier = string.IsNullOrWhiteSpace(request.MachineIdentifier) ? null : request.MachineIdentifier.Trim();
        string? commonName = string.IsNullOrWhiteSpace(request.CommonName) ? null : request.CommonName.Trim();
        foreach (var name in new[] { hostname, commonName })
        {
            if (name != null && IsPlatformHostname(name))
                throw new ArgumentException($"'{name}' is a host name of the Heimdall platform; only a platform administrator issues certificates for it.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync();
        var own = await db.ClientPcs.AsNoTracking().IgnoreQueryFilters()
            .Where(p => p.OrganizationId == organizationId && (request.ClientPcId == null || p.Id == request.ClientPcId))
            .Select(p => new { p.Id, p.Hostname, p.MachineIdentifier })
            .ToListAsync();
        if (request.ClientPcId != null && own.Count == 0)
            throw new ArgumentException("The client PC does not belong to your organization.");

        static bool Same(string? a, string? b) => a != null && b != null && string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase);
        // An FQDN matches by its first label only a PC whose host name is a single RFC 1123 label (security review r10
        // A3-2: a PC imported with host name "*" matched "*.plant.example", a wildcard covering the broker host).
        bool HostMatches(string? pcHostname) => hostname == null || Same(hostname, pcHostname)
            || (hostname.Contains('.', StringComparison.Ordinal) && HostNames.IsSingleLabel(pcHostname?.Trim())
                && Same(hostname.Split('.')[0], pcHostname));
        var match = own.FirstOrDefault(pc => HostMatches(pc.Hostname) && (machineIdentifier == null || Same(machineIdentifier, pc.MachineIdentifier)));
        if (match == null)
            throw new ArgumentException("A computer certificate of an organization names one of its own client PCs: that PC's host name and / or machine identifier.");
        if (commonName != null && !Same(commonName, hostname) && !Same(commonName, machineIdentifier) && !Same(commonName, match.Hostname) && !Same(commonName, match.MachineIdentifier))
            throw new ArgumentException("The common name of a computer certificate is its client PC's host name or machine identifier.");
    }

    /// <summary>
    /// A tenant's user certificate names a member of the tenant's organisation (security review r9 D-3: any UPN or e-mail
    /// used to be accepted, and relying parties that trust the Heimdall CA would accept a platform administrator's
    /// identity minted by a tenant IT administrator): every UPN and e-mail it carries is the e-mail of such a member.
    /// </summary>
    private async Task EnsureTenantMayIssueUserAsync(IssueCertificateRequest request, string organizationId)
    {
        var names = new[] { request.UserPrincipalName, request.Email }
            .Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim().ToLowerInvariant()).Distinct().ToList();
        if (names.Count == 0) return; // refused below: a user certificate needs one of them
        await using var db = await _dbFactory.CreateDbContextAsync();
        var members = await db.AuthUsers.AsNoTracking()
            .Where(u => names.Contains(u.Email.ToLower()) && db.AuthMembers.Any(m => m.UserId == u.Id && m.OrganizationId == organizationId))
            .Select(u => u.Email.ToLower())
            .ToListAsync();
        var foreign = names.Where(n => !members.Contains(n)).ToList();
        if (foreign.Count > 0)
            throw new ArgumentException($"A user certificate of an organization names one of its members: '{foreign[0]}' is not the e-mail of a member of your organization.");
    }

    // ------------------------------------------------------------------ trust store

    public async Task<List<TrustedCaCertificate>> ListTrustStoreAsync()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await db.TrustedCaCertificates.AsNoTracking().OrderByDescending(c => c.CreatedAt).ToListAsync();
    }

    /// <summary>Trusted CA certificates (Active or Superseded) with their sources.</summary>
    public async Task<List<TrustedCa>> LoadTrustedCasAsync()
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var rows = await db.TrustedCaCertificates.AsNoTracking()
            .Where(c => TrustedStatuses.Contains(c.Status) && c.RawPem != null)
            .ToListAsync();
        var result = new List<TrustedCa>();
        foreach (var row in rows)
        {
            try { result.Add(new TrustedCa(X509Certificate2.CreateFromPem(row.RawPem!), row.Source)); }
            catch (CryptographicException ex) { _logger.LogWarning(ex, "Skipping unreadable trusted CA {Id}", row.Id); }
        }
        return result;
    }

    /// <summary>
    /// PEM bundle of all trusted CA certificates (public data; agents use it to verify plugin signatures and their MQTT
    /// broker). Each certificate is preceded by its source (<see cref="TrustBundle"/>), so agents know which entries are
    /// Heimdall's own CA: the plugin countersigner and the broker certificate must be issued by one (reviews sweep-02,
    /// sweep-08). Readers that ignore the source lines (older agents) read the same certificates.
    /// </summary>
    public async Task<string> GetTrustBundlePemAsync()
    {
        var cas = await LoadTrustedCasAsync();
        return TrustBundle.Format(cas);
    }

    /// <summary>
    /// Imports CA certificates (one or more PEM blocks, e.g. an AD CS root + issuing CA) into the trust
    /// store. Every certificate must be a CA (basicConstraints cA=TRUE) and currently valid. <paramref name="organizationId"/>
    /// binds them to an organisation (<see cref="TrustedCaCertificate.OrganizationId"/>; null: a platform CA). A certificate
    /// already in the store keeps its binding: importing it again for another organisation is refused (change the binding
    /// with <see cref="SetTrustOrganizationAsync"/>).
    /// </summary>
    public async Task<List<TrustedCaCertificate>> ImportTrustedCasAsync(string pem, string source, string? notes, string? createdBy, string? organizationId = null)
    {
        organizationId = string.IsNullOrWhiteSpace(organizationId) ? null : organizationId.Trim();
        if (source != TrustSources.ActiveDirectory && source != TrustSources.Imported)
            throw new ArgumentException($"Source must be '{TrustSources.ActiveDirectory}' or '{TrustSources.Imported}'.");
        List<X509Certificate2> certs;
        try { certs = CertificateChainValidator.ParsePemBundle(pem); }
        catch (CryptographicException ex) { throw new ArgumentException($"Not a PEM certificate bundle: {ex.Message}"); }
        if (certs.Count == 0) throw new ArgumentException("No certificate found in the PEM text.");

        var now = DateTimeOffset.UtcNow;
        foreach (var cert in certs)
        {
            if (!CertificateChainValidator.IsCertificateAuthority(cert))
                throw new ArgumentException($"'{cert.Subject}' is not a CA certificate (basicConstraints cA=TRUE required).");
            if (cert.NotAfter.ToUniversalTime() < now.UtcDateTime || cert.NotBefore.ToUniversalTime() > now.UtcDateTime)
                throw new ArgumentException($"'{cert.Subject}' is outside its validity period.");
        }

        await using var db = await _dbFactory.CreateDbContextAsync();
        var imported = new List<TrustedCaCertificate>();
        foreach (var cert in certs)
        {
            var existing = await db.TrustedCaCertificates.FirstOrDefaultAsync(c => c.Thumbprint == cert.Thumbprint);
            if (existing != null)
            {
                if (existing.OrganizationId != organizationId)
                    throw new ArgumentException($"'{cert.Subject}' is already in the trust store for {(existing.OrganizationId == null ? "every organisation" : $"organisation {existing.OrganizationId}")}; change its organisation instead of importing it again.");
                if (existing.Status == "Disabled") { existing.Status = "Active"; existing.UpdatedAt = now; }
                imported.Add(existing);
                continue;
            }
            var row = ToTrustRow(cert, source, "Active", createdBy);
            row.Notes = notes;
            row.OrganizationId = organizationId;
            db.TrustedCaCertificates.Add(row);
            imported.Add(row);
        }
        await db.SaveChangesAsync();
        _logger.LogInformation("Imported {Count} CA certificate(s) into the trust store (source {Source}) by {User}", imported.Count, source, createdBy);
        return imported;
    }

    /// <summary>
    /// Binds an external CA (source <c>ad</c> / <c>imported</c>) to <paramref name="organizationId"/>, or makes it a platform
    /// CA (null), and writes the audit row. Null when the row does not exist; <see cref="ArgumentException"/> for a Heimdall
    /// CA, which always keeps its platform role.
    /// </summary>
    public async Task<TrustedCaCertificate?> SetTrustOrganizationAsync(Guid id, string? organizationId, string? changedBy)
    {
        organizationId = string.IsNullOrWhiteSpace(organizationId) ? null : organizationId.Trim();
        await using var db = await _dbFactory.CreateDbContextAsync();
        var row = await db.TrustedCaCertificates.FirstOrDefaultAsync(c => c.Id == id);
        if (row == null) return null;
        if (TrustSources.IsHeimdall(row.Source))
            throw new ArgumentException("Heimdall's own CAs serve every organisation; only external (AD or imported) CAs are bound to one.");
        if (row.OrganizationId == organizationId) return row;
        var previous = row.OrganizationId;
        row.OrganizationId = organizationId;
        row.UpdatedAt = DateTimeOffset.UtcNow;
        db.AuditLogs.Add(new AuditLog
        {
            UserId = changedBy ?? "unknown",
            UserName = changedBy,
            Action = "TrustedCaOrganizationChanged",
            EntityType = nameof(TrustedCaCertificate),
            EntityId = row.Id.ToString(),
            OldValuesJson = System.Text.Json.JsonSerializer.Serialize(new { organizationId = previous, row.Thumbprint, row.Subject }),
            NewValuesJson = System.Text.Json.JsonSerializer.Serialize(new { organizationId })
        });
        await db.SaveChangesAsync();
        _logger.LogWarning("Trusted CA {Subject} ({Thumbprint}) bound to organisation {Organization} (was {Previous}) by {User}",
            row.Subject, row.Thumbprint, organizationId ?? "(platform)", previous ?? "(platform)", changedBy);
        return row;
    }

    public async Task<TrustedCaCertificate?> SetTrustStatusAsync(Guid id, bool enabled)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var row = await db.TrustedCaCertificates.FindAsync(id);
        if (row == null || row.Status == "PendingSignature") return row;
        if (!enabled) row.Status = "Disabled";
        else if (TrustSources.IsHeimdall(row.Source) && await HasOtherActiveHeimdallCa(db, row.Id)) row.Status = "Superseded";
        else row.Status = "Active";
        row.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        return row;
    }

    /// <summary>
    /// Removes a CA certificate (and, for a Heimdall CA, its key) from the trust store. The active Heimdall issuing CA
    /// cannot be removed (replace it first: a new self-signed root or a completed subordinate CA).
    /// </summary>
    public async Task<TrustStoreRemoval> RemoveTrustedCaAsync(Guid id, string? removedBy)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var row = await db.TrustedCaCertificates.FirstOrDefaultAsync(c => c.Id == id);
        if (row == null) return TrustStoreRemoval.NotFound;
        if (TrustSources.IsHeimdall(row.Source) && row.Status == "Active") return TrustStoreRemoval.ActiveHeimdallCa;
        db.TrustedCaCertificates.Remove(row);
        await db.SaveChangesAsync();
        _logger.LogWarning("Removed {Source} CA {Subject} ({Thumbprint}, {Status}) from the trust store by {User}", row.Source, row.Subject, row.Thumbprint, row.Status, removedBy);
        return TrustStoreRemoval.Removed;
    }

    private static Task<bool> HasOtherActiveHeimdallCa(AppDbContext db, Guid id) =>
        db.TrustedCaCertificates.AnyAsync(c => c.Id != id && c.Status == "Active" &&
            (c.Source == TrustSources.HeimdallSelfSigned || c.Source == TrustSources.HeimdallSubordinate));

    // ------------------------------------------------------------------ Heimdall CA

    /// <summary>The active Heimdall issuing CA (with private key); creates a self-signed root on first use.</summary>
    public async Task<TrustedCaCertificate> EnsureHeimdallCaAsync(string? createdBy = null)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var active = await ActiveHeimdallCaRow(db);
        if (active != null) return active;
        return await CreateSelfSignedRootInternalAsync(db, createdBy ?? "system");
    }

    /// <summary>Creates a new self-signed Heimdall root; the previous Heimdall CA stays trusted as Superseded.</summary>
    public async Task<TrustedCaCertificate> CreateSelfSignedRootAsync(string? createdBy, string? subject = null)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        return await CreateSelfSignedRootInternalAsync(db, createdBy ?? "system", subject);
    }

    private async Task<TrustedCaCertificate> CreateSelfSignedRootInternalAsync(AppDbContext db, string createdBy, string? subject = null)
    {
        using var key = RSA.Create(4096);
        var request = new CertificateRequest(subject ?? HeimdallRootSubject, key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        AddCaExtensions(request, pathLength: 1);
        var cert = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddYears(10));

        await SupersedeActiveHeimdallCas(db);
        var row = ToTrustRow(cert, TrustSources.HeimdallSelfSigned, "Active", createdBy);
        row.PrivateKeyPem = key.ExportPkcs8PrivateKeyPem();
        db.TrustedCaCertificates.Add(row);
        await db.SaveChangesAsync();
        _logger.LogInformation("Created self-signed Heimdall root CA {Subject} ({Thumbprint})", row.Subject, row.Thumbprint);
        return row;
    }

    /// <summary>
    /// Starts a subordinate Heimdall CA: generates a key and returns a PKCS#10 CSR for an AD /
    /// enterprise CA to sign (e.g. <c>certreq -submit -attrib "CertificateTemplate:SubCA"</c>).
    /// A previous pending request is replaced.
    /// </summary>
    public async Task<TrustedCaCertificate> CreateSubordinateRequestAsync(string? subject, string? createdBy)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var stale = await db.TrustedCaCertificates.Where(c => c.Status == "PendingSignature").ToListAsync();
        db.TrustedCaCertificates.RemoveRange(stale);

        using var key = RSA.Create(4096);
        var request = new CertificateRequest(string.IsNullOrWhiteSpace(subject) ? "CN=Heimdall Issuing CA, O=Enterprise Factory Automation" : subject,
            key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        AddCaExtensions(request, pathLength: 0);

        var row = new TrustedCaCertificate
        {
            Subject = request.SubjectName.Name,
            Source = TrustSources.HeimdallSubordinate,
            Status = "PendingSignature",
            CsrPem = request.CreateSigningRequestPem(),
            PrivateKeyPem = key.ExportPkcs8PrivateKeyPem(),
            CreatedBy = createdBy,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        db.TrustedCaCertificates.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    /// <summary>
    /// Completes the subordinate CA with the CA-signed certificate and its chain (PEM, up to the root).
    /// Validated on import: the certificate must carry the pending key, be a CA and chain to a root
    /// contained in <paramref name="chainPem"/> or already trusted. Chain certificates are added to the
    /// trust store (source "ad"); the new CA becomes the active issuer.
    /// </summary>
    public async Task<TrustedCaCertificate> CompleteSubordinateAsync(string certificatePem, string? chainPem, string? createdBy)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var pending = await db.TrustedCaCertificates.FirstOrDefaultAsync(c => c.Status == "PendingSignature")
            ?? throw new InvalidOperationException("No subordinate CA request is pending. Create a CSR first.");

        List<X509Certificate2> certs;
        try { certs = CertificateChainValidator.ParsePemBundle(certificatePem + "\n" + (chainPem ?? string.Empty)); }
        catch (CryptographicException ex) { throw new ArgumentException($"Not a PEM certificate bundle: {ex.Message}"); }

        using var key = RSA.Create();
        key.ImportFromPem(pending.PrivateKeyPem);
        var spki = key.ExportSubjectPublicKeyInfo();
        var signed = certs.FirstOrDefault(c => c.PublicKey.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(spki))
            ?? throw new ArgumentException("None of the supplied certificates carries the key of the pending request.");
        if (!CertificateChainValidator.IsCertificateAuthority(signed))
            throw new ArgumentException("The signed certificate is not a CA certificate (basicConstraints cA=TRUE required).");

        var chainCerts = certs.Where(c => c.Thumbprint != signed.Thumbprint).ToList();
        var anchors = (await LoadTrustedCasAsync())
            .Concat(chainCerts.Where(CertificateChainValidator.IsSelfIssued).Select(c => new TrustedCa(c, TrustSources.ActiveDirectory)))
            .ToList();
        var validation = CertificateChainValidator.Validate(signed, anchors, chainCerts, requireEndEntity: false);
        if (!validation.IsValid)
            throw new ArgumentException($"The signed certificate does not validate: {validation.Status} - {validation.Reason}");

        foreach (var ca in chainCerts.Where(CertificateChainValidator.IsCertificateAuthority))
        {
            if (!await db.TrustedCaCertificates.AnyAsync(c => c.Thumbprint == ca.Thumbprint))
                db.TrustedCaCertificates.Add(ToTrustRow(ca, TrustSources.ActiveDirectory, "Active", createdBy));
        }

        await SupersedeActiveHeimdallCas(db);
        pending.Subject = signed.Subject;
        pending.Issuer = signed.Issuer;
        pending.Thumbprint = signed.Thumbprint;
        pending.SerialNumber = signed.SerialNumber;
        pending.IsSelfSigned = false;
        pending.ValidFrom = signed.NotBefore.ToUniversalTime();
        pending.ValidTo = signed.NotAfter.ToUniversalTime();
        pending.RawPem = signed.ExportCertificatePem();
        pending.Status = "Active";
        pending.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();
        _logger.LogInformation("Heimdall subordinate CA {Subject} activated, issued by {Issuer}", pending.Subject, pending.Issuer);
        return pending;
    }

    private static async Task<TrustedCaCertificate?> ActiveHeimdallCaRow(AppDbContext db) =>
        await db.TrustedCaCertificates
            .Where(c => c.Status == "Active" && c.PrivateKeyPem != null && c.RawPem != null &&
                        (c.Source == TrustSources.HeimdallSelfSigned || c.Source == TrustSources.HeimdallSubordinate))
            .OrderByDescending(c => c.CreatedAt)
            .FirstOrDefaultAsync();

    private static async Task SupersedeActiveHeimdallCas(AppDbContext db)
    {
        var actives = await db.TrustedCaCertificates
            .Where(c => c.Status == "Active" && (c.Source == TrustSources.HeimdallSelfSigned || c.Source == TrustSources.HeimdallSubordinate))
            .ToListAsync();
        foreach (var ca in actives) { ca.Status = "Superseded"; ca.UpdatedAt = DateTimeOffset.UtcNow; }
    }

    private static X509Certificate2 LoadWithKey(TrustedCaCertificate row) =>
        X509Certificate2.CreateFromPem(row.RawPem!, row.PrivateKeyPem!);

    private static void AddCaExtensions(CertificateRequest request, int pathLength)
    {
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, pathLength, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign | X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
    }

    private static TrustedCaCertificate ToTrustRow(X509Certificate2 cert, string source, string status, string? createdBy) => new()
    {
        Subject = cert.Subject,
        Issuer = cert.Issuer,
        Thumbprint = cert.Thumbprint,
        SerialNumber = cert.SerialNumber,
        Source = source,
        Status = status,
        IsSelfSigned = CertificateChainValidator.IsSelfIssued(cert),
        ValidFrom = cert.NotBefore.ToUniversalTime(),
        ValidTo = cert.NotAfter.ToUniversalTime(),
        RawPem = cert.ExportCertificatePem(),
        CreatedBy = createdBy,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    // ------------------------------------------------------------------ issuance

    /// <summary>
    /// Issues a user or computer certificate from the active Heimdall CA.
    /// SAN conventions: user = UPN otherName and/or rfc822Name e-mail; computer = dNSName
    /// (hostname or FQDN) plus URI <c>urn:heimdall:machine:&lt;machine identifier&gt;</c>.
    /// With <see cref="IssueCertificateRequest.CsrPem"/> the requester keeps its key; otherwise a key is
    /// generated and returned once as PKCS#12 (never stored, except for the server's own certificate).
    /// The kind is compared trimmed and case-insensitively: <c>server</c> (the countersigning identity agents
    /// accept) and its profile name are refused here; only <see cref="GetOrCreateServerSigningCertificateAsync"/> issues it.
    /// </summary>
    /// <param name="request">What to issue.</param>
    /// <param name="issuedBy">Audit name of the issuer.</param>
    /// <param name="organizationId">
    /// Organization of the issuing caller, recorded when the certificate has no client PC (a client PC's own
    /// organization wins); null for platform certificates.
    /// </param>
    public Task<IssuedCertificate> IssueAsync(IssueCertificateRequest request, string? issuedBy, string? organizationId = null)
    {
        if (NormalizeKind(request.Kind) == "server") throw new ArgumentException("The server certificate is created by Heimdall itself.");
        if (string.Equals(request.ProfileName?.Trim(), ServerSigningProfile, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("The profile name is reserved for the Heimdall server certificate.");
        return IssueCoreAsync(request, issuedBy, organizationId);
    }

    /// <summary>The certificate kind as issuance compares it: trimmed, lower case, <c>computer</c> when empty.</summary>
    public static string NormalizeKind(string? kind) => string.IsNullOrWhiteSpace(kind) ? "computer" : kind.Trim().ToLowerInvariant();

    private async Task<IssuedCertificate> IssueCoreAsync(IssueCertificateRequest request, string? issuedBy, string? organizationId)
    {
        var kind = NormalizeKind(request.Kind);
        if (kind is not ("user" or "computer" or "server")) throw new ArgumentException("Kind must be user, computer or server.");
        // Only a computer certificate is bound to a client PC (its thumbprint becomes the PC's workstation identity); a user
        // certificate naming one would rebind that PC's kiosk identity to whoever holds the user certificate.
        if (kind == "user" && request.ClientPcId != null)
            throw new ArgumentException("A user certificate is not bound to a client PC; issue a computer certificate for the client PC.");
        if (kind == "computer" && organizationId != null) await EnsureTenantMayIssueComputerAsync(request, organizationId);
        if (kind == "user" && organizationId != null) await EnsureTenantMayIssueUserAsync(request, organizationId);

        var san = new SubjectAlternativeNameBuilder();
        string commonName;
        if (kind == "user")
        {
            if (string.IsNullOrWhiteSpace(request.UserPrincipalName) && string.IsNullOrWhiteSpace(request.Email))
                throw new ArgumentException("A user certificate needs a UserPrincipalName or an Email.");
            if (!string.IsNullOrWhiteSpace(request.UserPrincipalName)) san.AddUserPrincipalName(request.UserPrincipalName.Trim());
            if (!string.IsNullOrWhiteSpace(request.Email)) san.AddEmailAddress(request.Email.Trim());
            commonName = request.CommonName ?? request.UserPrincipalName ?? request.Email!;
        }
        else
        {
            if (string.IsNullOrWhiteSpace(request.Hostname) && string.IsNullOrWhiteSpace(request.MachineIdentifier))
                throw new ArgumentException("A computer certificate needs a Hostname and/or a MachineIdentifier.");
            if (kind != "server" && string.Equals(request.MachineIdentifier?.Trim(), Heimdall.Contracts.Plugins.PluginSignatures.ServerMachineIdentifier, StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("The machine identifier is reserved for the Heimdall server certificate.");
            // Second line of defence (security review r10 A3-2): whatever the caller and whichever PC row the name came from, a
            // dNSName is an RFC 1123 host name: no wildcard, no underscore, no white space. The server's own certificate
            // names the machine only when its name is one (its identity is the machine URI).
            var dnsName = string.IsNullOrWhiteSpace(request.Hostname) ? null : request.Hostname.Trim();
            if (dnsName != null && !HostNames.IsDnsName(dnsName))
            {
                if (kind != "server")
                    throw new ArgumentException($"'{dnsName}' is not a host name: letters, digits and hyphens in dot-separated labels, no wildcard.");
                dnsName = null;
            }
            if (dnsName != null) san.AddDnsName(dnsName);
            if (!string.IsNullOrWhiteSpace(request.MachineIdentifier)) san.AddUri(new Uri(CertificateIdentity.MachineUri(request.MachineIdentifier)));
            commonName = request.CommonName ?? dnsName ?? request.MachineIdentifier!;
            if (commonName.Contains('*', StringComparison.Ordinal) || commonName.Any(char.IsControl))
                throw new ArgumentException("The common name of a computer certificate has no wildcard and no control characters.");
        }

        var caRow = await EnsureHeimdallCaAsync(issuedBy);
        using var issuer = LoadWithKey(caRow);

        RSA? generatedKey = null;
        CertificateRequest certRequest;
        var subject = new X500DistinguishedName("CN=" + commonName.Replace(",", "\\,").Replace("+", "\\+").Replace("=", "\\="));
        if (!string.IsNullOrWhiteSpace(request.CsrPem))
        {
            CertificateRequest csr;
            try { csr = CertificateRequest.LoadSigningRequestPem(request.CsrPem, HashAlgorithmName.SHA256, CertificateRequestLoadOptions.Default, RSASignaturePadding.Pkcs1); }
            catch (CryptographicException ex) { throw new ArgumentException($"Invalid CSR: {ex.Message}"); }
            certRequest = new CertificateRequest(subject, csr.PublicKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }
        else
        {
            generatedKey = RSA.Create(2048);
            certRequest = new CertificateRequest(subject, generatedKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        }

        try
        {
            certRequest.CertificateExtensions.Add(san.Build());
            certRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            certRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
            var eku = new OidCollection { new Oid("1.3.6.1.5.5.7.3.2") }; // clientAuth
            if (kind == "user") eku.Add(new Oid("1.3.6.1.5.5.7.3.3"));          // codeSigning (plugin signatures)
            if (kind == "computer") eku.Add(new Oid("1.3.6.1.5.5.7.3.1"));      // serverAuth
            if (kind == "server") { eku.Add(new Oid("1.3.6.1.5.5.7.3.1")); eku.Add(new Oid("1.3.6.1.5.5.7.3.3")); }
            certRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(eku, false));
            certRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(certRequest.PublicKey, false));
            certRequest.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(issuer, true, false));
            foreach (var extension in CertificateRevocationService.DistributionExtensions(_publicBaseUrl, issuer.Thumbprint))
            {
                certRequest.CertificateExtensions.Add(extension);
            }

            var notBefore = DateTimeOffset.UtcNow.AddMinutes(-5);
            var notAfter = DateTimeOffset.UtcNow.AddDays(request.ValidityDays is > 0 and <= 3650 ? request.ValidityDays.Value : 365);
            var issuerNotAfter = new DateTimeOffset(issuer.NotAfter.ToUniversalTime());
            if (notAfter > issuerNotAfter) notAfter = issuerNotAfter;

            var serial = RandomNumberGenerator.GetBytes(16);
            serial[0] &= 0x7F;
            using var cert = certRequest.Create(issuer, notBefore, notAfter, serial);

            var record = new ClientCertificateRecord
            {
                Id = Guid.NewGuid(),
                ClientPcId = request.ClientPcId,
                CommonName = commonName,
                Thumbprint = cert.Thumbprint,
                ValidFrom = cert.NotBefore.ToUniversalTime(),
                ValidTo = cert.NotAfter.ToUniversalTime(),
                Status = "Active",
                Issuer = cert.Issuer,
                SerialNumber = cert.SerialNumber,
                KeyAlgorithm = "RSA-2048",
                ProfileName = request.ProfileName ?? kind switch { "user" => "Heimdall-User", "server" => ServerSigningProfile, _ => "Heimdall-Computer" },
                RawPem = cert.ExportCertificatePem(),
                PrivateKeyPem = kind == "server" ? generatedKey?.ExportPkcs8PrivateKeyPem() : null,
                CreatedAt = DateTimeOffset.UtcNow
            };

            await using var db = await _dbFactory.CreateDbContextAsync();
            record.OrganizationId = organizationId;
            db.ClientCertificates.Add(record);
            if (kind != "user" && request.ClientPcId is { } pcId && await db.ClientPcs.FindAsync(pcId) is { } pc
                && (organizationId == null || pc.OrganizationId == organizationId))
            {
                pc.CertificateThumbprint = cert.Thumbprint;
                pc.CertificateProfileName = record.ProfileName;
                record.OrganizationId = pc.OrganizationId ?? organizationId;
            }
            await db.SaveChangesAsync();

            string? pfx = null, pfxPassword = null;
            if (generatedKey != null && kind != "server")
            {
                pfxPassword = Convert.ToBase64String(RandomNumberGenerator.GetBytes(18));
                using var withKey = cert.CopyWithPrivateKey(generatedKey);
                pfx = Convert.ToBase64String(withKey.ExportPkcs12(Pkcs12ExportPbeParameters.Pbes2Aes256Sha256, pfxPassword));
            }

            _logger.LogInformation("Issued {Kind} certificate {Subject} ({Thumbprint}) from {Issuer} for {User}", kind, cert.Subject, cert.Thumbprint, issuer.Subject, issuedBy);
            return new IssuedCertificate(record, cert.ExportCertificatePem(), issuer.ExportCertificatePem(), pfx, pfxPassword);
        }
        finally
        {
            generatedKey?.Dispose();
        }
    }

    /// <summary>
    /// The Heimdall server's own computer certificate (with key) used to countersign plugins.
    /// Issued from the Heimdall CA on first use and kept in <c>client_certificates</c>, key encrypted at rest.
    /// </summary>
    public async Task<X509Certificate2> GetOrCreateServerSigningCertificateAsync()
    {
        await using (var db = await _dbFactory.CreateDbContextAsync())
        {
            var now = DateTimeOffset.UtcNow.AddDays(1);
            // Only the server's own certificate: issued by IssueCoreAsync (the public IssueAsync refuses kind and profile),
            // platform-owned, without a client PC, with its stored key.
            var existing = await db.ClientCertificates.AsNoTracking().IgnoreQueryFilters()
                .Where(c => c.ProfileName == ServerSigningProfile && c.OrganizationId == null && c.ClientPcId == null
                    && c.Status == "Active" && c.PrivateKeyPem != null && c.RawPem != null && c.ValidTo > now)
                .OrderByDescending(c => c.CreatedAt)
                .FirstOrDefaultAsync();
            if (existing != null) return X509Certificate2.CreateFromPem(existing.RawPem!, existing.PrivateKeyPem!);
        }

        var host = Environment.MachineName;
        var issued = await IssueCoreAsync(new IssueCertificateRequest
        {
            Kind = "server",
            CommonName = $"Heimdall Server ({host})",
            Hostname = host,
            MachineIdentifier = Heimdall.Contracts.Plugins.PluginSignatures.ServerMachineIdentifier,
            ValidityDays = 730
        }, "system", organizationId: null);
        await using var db2 = await _dbFactory.CreateDbContextAsync();
        var row = await db2.ClientCertificates.AsNoTracking().FirstAsync(c => c.Id == issued.Record.Id);
        return X509Certificate2.CreateFromPem(row.RawPem!, row.PrivateKeyPem!);
    }

    /// <summary>Profile name of the embedded MQTT broker's TLS server certificate.</summary>
    public const string MqttBrokerProfile = "Heimdall-Mqtt-Broker";

    /// <summary>A broker certificate is replaced this long before it expires.</summary>
    public static readonly TimeSpan MqttBrokerRenewBefore = TimeSpan.FromDays(30);

    private const int MqttBrokerValidityDays = 365;

    /// <summary>
    /// The embedded MQTT broker's TLS server certificate (with key) for <paramref name="hostNames"/>: serverAuth only, issued
    /// by the active Heimdall CA, kept in <c>client_certificates</c> under <see cref="MqttBrokerProfile"/> with its key
    /// encrypted at rest, reissued when the host names change, the issuing CA is no longer the active one, or it expires
    /// within <see cref="MqttBrokerRenewBefore"/>. Never creates a CA: without an active Heimdall CA it throws
    /// <see cref="InvalidOperationException"/> (create or complete one under PKI first). Agents accept it because their trust
    /// bundle marks the Heimdall CA; the host names must be reserved platform host names, so no tenant gets a certificate
    /// for them (<see cref="PlatformHostnames"/>).
    /// </summary>
    public async Task<X509Certificate2> GetOrCreateMqttBrokerCertificateAsync(IReadOnlyCollection<string> hostNames)
    {
        var names = hostNames.Select(NormalizeHostname).Where(n => n.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal).ToList();
        if (names.Count == 0) throw new ArgumentException("The broker certificate needs at least one host name.");
        var invalid = names.FirstOrDefault(n => !HostNames.IsDnsName(n) && !IpAddressLiteral.IsValid(n));
        if (invalid != null) throw new ArgumentException($"'{invalid}' is not a host name or IP address.");

        await using var db = await _dbFactory.CreateDbContextAsync();
        var caRow = await ActiveHeimdallCaRow(db)
            ?? throw new InvalidOperationException("No active Heimdall CA: create or complete one under PKI before agents can connect over TLS.");
        var renewAfter = DateTimeOffset.UtcNow.Add(MqttBrokerRenewBefore);
        var candidates = await db.ClientCertificates.AsNoTracking().IgnoreQueryFilters()
            .Where(c => c.ProfileName == MqttBrokerProfile && c.OrganizationId == null && c.ClientPcId == null
                && c.Status == "Active" && c.PrivateKeyPem != null && c.RawPem != null && c.ValidTo > renewAfter)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync();
        using (var activeCa = X509Certificate2.CreateFromPem(caRow.RawPem!))
        {
            foreach (var candidate in candidates)
            {
                var existing = X509Certificate2.CreateFromPem(candidate.RawPem!, candidate.PrivateKeyPem!);
                var existingNames = CertificateIdentity.FromCertificate(existing).DnsNames.Select(NormalizeHostname)
                    .Concat(IpSans(existing)).Distinct(StringComparer.Ordinal).OrderBy(n => n, StringComparer.Ordinal);
                if (existingNames.SequenceEqual(names, StringComparer.Ordinal) && existing.IssuerName.RawData.AsSpan().SequenceEqual(activeCa.SubjectName.RawData))
                    return existing;
                existing.Dispose();
            }
        }

        using var issuer = LoadWithKey(caRow);
        using var key = RSA.Create(2048);
        var request = new CertificateRequest(new X500DistinguishedName("CN=" + names[0]), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        foreach (var name in names)
        {
            if (System.Net.IPAddress.TryParse(name, out var address)) san.AddIpAddress(address);
            else san.AddDnsName(name);
        }
        request.CertificateExtensions.Add(san.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new Oid("1.3.6.1.5.5.7.3.1") }, false)); // serverAuth
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(issuer, true, false));
        foreach (var extension in CertificateRevocationService.DistributionExtensions(_publicBaseUrl, issuer.Thumbprint))
        {
            request.CertificateExtensions.Add(extension);
        }

        var notAfter = DateTimeOffset.UtcNow.AddDays(MqttBrokerValidityDays);
        var issuerNotAfter = new DateTimeOffset(issuer.NotAfter.ToUniversalTime());
        if (notAfter > issuerNotAfter) notAfter = issuerNotAfter;
        var serial = RandomNumberGenerator.GetBytes(16);
        serial[0] &= 0x7F;
        using var cert = request.Create(issuer, DateTimeOffset.UtcNow.AddMinutes(-5), notAfter, serial);
        db.ClientCertificates.Add(new ClientCertificateRecord
        {
            Id = Guid.NewGuid(),
            CommonName = names[0],
            Thumbprint = cert.Thumbprint,
            ValidFrom = cert.NotBefore.ToUniversalTime(),
            ValidTo = cert.NotAfter.ToUniversalTime(),
            Status = "Active",
            Issuer = cert.Issuer,
            SerialNumber = cert.SerialNumber,
            KeyAlgorithm = "RSA-2048",
            ProfileName = MqttBrokerProfile,
            RawPem = cert.ExportCertificatePem(),
            PrivateKeyPem = key.ExportPkcs8PrivateKeyPem(),
            CreatedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        _logger.LogInformation("Issued the MQTT broker certificate for {HostNames} ({Thumbprint}) from {Issuer}", string.Join(", ", names), cert.Thumbprint, issuer.Subject);
        return cert.CopyWithPrivateKey(key);
    }

    private static IEnumerable<string> IpSans(X509Certificate2 certificate) =>
        certificate.Extensions.OfType<X509SubjectAlternativeNameExtension>().SelectMany(e => e.EnumerateIPAddresses()).Select(a => a.ToString());

    /// <summary>Certificates of the chain from <paramref name="leaf"/> up to its trust anchor, as PEM (leaf first).</summary>
    public async Task<string> BuildChainPemAsync(X509Certificate2 leaf)
    {
        var result = CertificateChainValidator.Validate(leaf, await LoadTrustedCasAsync(), requireEndEntity: false);
        var chain = result.Chain.Count > 0 ? result.Chain : new[] { leaf };
        return string.Join("\n", chain.Select(c => c.ExportCertificatePem()));
    }

    // ------------------------------------------------------------------ validation and mapping

    /// <summary>
    /// Validates a certificate (PEM, optionally followed by its intermediates) against the trust store,
    /// checks revocation of Heimdall-issued certificates in the registry, and maps the identity.
    /// </summary>
    public async Task<PkiValidationResult> ValidateAsync(string certificatePem, string? chainPem = null, DateTimeOffset? at = null)
    {
        List<X509Certificate2> certs;
        try { certs = CertificateChainValidator.ParsePemBundle(certificatePem + "\n" + (chainPem ?? string.Empty)); }
        catch (CryptographicException ex) { return PkiValidationResult.Invalid("Malformed", $"Not a PEM certificate: {ex.Message}"); }
        if (certs.Count == 0) return PkiValidationResult.Invalid("Malformed", "No certificate found.");

        var leaf = certs[0];
        var trusted = await LoadTrustedCasAsync();
        var chain = CertificateChainValidator.Validate(leaf, trusted, certs.Skip(1), at, externalRevocationMode: _externalRevocationMode);
        var identity = CertificateIdentity.FromCertificate(leaf);

        await using var db = await _dbFactory.CreateDbContextAsync();
        var status = chain.Status;
        var reason = chain.Reason;
        bool heimdallIssued = TrustSources.IsHeimdall(chain.IssuerSource);
        string? issuingOrganization = null;
        if (chain.IsValid && heimdallIssued)
        {
            var record = await db.ClientCertificates.AsNoTracking().FirstOrDefaultAsync(c => c.Thumbprint == leaf.Thumbprint);
            if (record == null) { status = "Unregistered"; reason = "Issued by a Heimdall CA but unknown to the certificate registry."; }
            else if (record.Status == "Revoked") { status = "Revoked"; reason = "The certificate has been revoked in Heimdall."; }
            else issuingOrganization = record.OrganizationId;
        }
        // An external certificate belongs to the organisation of the trust-store CA(s) in its chain (none bound: a
        // platform CA). CAs bound to different organisations in one chain vouch for nobody.
        string? trustOrganization = null;
        if (chain.IsValid && !heimdallIssued && status == "Valid")
        {
            var caThumbprints = chain.Chain.Skip(1).Select(c => c.Thumbprint).ToList();
            var bound = await db.TrustedCaCertificates.AsNoTracking()
                .Where(c => caThumbprints.Contains(c.Thumbprint) && TrustedStatuses.Contains(c.Status) && c.OrganizationId != null)
                .Select(c => c.OrganizationId!).Distinct().ToListAsync();
            if (bound.Count > 1) { status = "UntrustedIssuer"; reason = "The certificate's chain runs through CAs bound to different organisations."; }
            else trustOrganization = bound.SingleOrDefault();
        }
        bool valid = status == "Valid";

        var computer = valid ? await MapComputerAsync(db, leaf, identity, issuingOrganization, externalIssuer: !heimdallIssued, trustOrganization) : null;
        // A tenant-issued user certificate maps only to a member of the issuing organisation (D-3), like one of a bound CA.
        var user = valid ? await MapUserAsync(db, identity, trustOrganization ?? issuingOrganization) : null;

        return new PkiValidationResult
        {
            Valid = valid,
            Status = status,
            Reason = reason,
            Subject = leaf.Subject,
            Issuer = leaf.Issuer,
            Thumbprint = leaf.Thumbprint,
            SerialNumber = leaf.SerialNumber,
            NotBefore = leaf.NotBefore.ToUniversalTime(),
            NotAfter = leaf.NotAfter.ToUniversalTime(),
            IssuerSource = chain.IssuerSource,
            AnchorSource = chain.AnchorSource,
            HeimdallIssued = heimdallIssued,
            TrustOrganizationId = trustOrganization,
            Identity = identity,
            Computer = computer,
            User = user,
            Warnings = chain.Warnings
        };
    }

    /// <summary>Computer certificate → ClientPc: machine URI, else DNS name = hostname, else registered thumbprint.</summary>
    /// <remarks>
    /// A certificate a tenant issued (<paramref name="issuingOrganization"/>, from the registry) maps only to that
    /// organization's client PCs (never to an organization-less one): the SAN names are chosen by the issuer, and a tenant
    /// IT administrator must not mint a kiosk identity for another organization's or a shared controller (and its
    /// stations). The registered thumbprint maps only a computer certificate (<see cref="IsComputerCertificate"/>).
    /// A certificate of an external CA (<paramref name="externalIssuer"/>: AD or imported) maps by stricter rules
    /// (<see cref="MapExternalComputerAsync"/>): only to client PCs of <paramref name="trustOrganization"/> when its CA is
    /// bound to an organisation (never to an organisation-less PC), across organisations for a platform CA.
    /// </remarks>
    public static async Task<ComputerMapping?> MapComputerAsync(AppDbContext db, X509Certificate2 cert, CertificateIdentity identity,
        string? issuingOrganization = null, bool externalIssuer = false, string? trustOrganization = null)
    {
        var candidates = db.ClientPcs.AsNoTracking().IgnoreQueryFilters()
            .Where(p => issuingOrganization == null || p.OrganizationId == issuingOrganization);
        if (externalIssuer)
        {
            if (trustOrganization != null) candidates = candidates.Where(p => p.OrganizationId == trustOrganization);
            return await MapExternalComputerAsync(candidates, cert, identity);
        }
        var machineId = identity.MachineIdentifier;
        if (!string.IsNullOrWhiteSpace(machineId))
        {
            var lowered = machineId.ToLowerInvariant();
            var byUri = await candidates.FirstOrDefaultAsync(p => p.MachineIdentifier != null && p.MachineIdentifier.ToLower() == lowered);
            if (byUri != null) return new ComputerMapping(byUri.Id, byUri.Name, byUri.Hostname, byUri.MachineIdentifier, "machine-uri");
        }

        var hostCandidates = identity.DnsNames
            .SelectMany(d => new[] { d, d.Split('.')[0] })
            .Select(d => d.Trim().ToLowerInvariant())
            .Where(d => d.Length > 0)
            .Distinct()
            .ToList();
        if (hostCandidates.Count > 0)
        {
            var byHost = await candidates.FirstOrDefaultAsync(p => p.Hostname != null && hostCandidates.Contains(p.Hostname.ToLower()));
            if (byHost != null) return new ComputerMapping(byHost.Id, byHost.Name, byHost.Hostname, byHost.MachineIdentifier, "dns-hostname");
        }

        // A thumbprint registered on a client PC identifies it only for a computer certificate (EKU serverAuth): a user
        // certificate (clientAuth + codeSigning) is never a workstation identity, whatever thumbprint a PC carries.
        if (!IsComputerCertificate(cert)) return null;
        var thumbprint = cert.Thumbprint.ToUpperInvariant();
        var byThumb = await candidates.FirstOrDefaultAsync(p => p.CertificateThumbprint != null && p.CertificateThumbprint.ToUpper() == thumbprint);
        return byThumb == null ? null : new ComputerMapping(byThumb.Id, byThumb.Name, byThumb.Hostname, byThumb.MachineIdentifier, "thumbprint");
    }

    /// <summary>True when the certificate carries the serverAuth EKU that Heimdall's computer profile has and its user profile lacks.</summary>
    public static bool IsComputerCertificate(X509Certificate2 cert) =>
        cert.Extensions.OfType<X509EnhancedKeyUsageExtension>()
            .Any(e => e.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == "1.3.6.1.5.5.7.3.1"));

    /// <summary>
    /// Mapping of an external CA's certificate. Its CA vouches for names in every organization, so nothing narrows the
    /// candidates and a name is only taken when it is exact and unambiguous: the thumbprint registered on a client PC,
    /// else the machine URI, else a dNSName equal to the whole host name (no first-label match: <c>ipc-07.any.domain</c>
    /// does not name <c>IPC-07</c>). A piece of evidence that matches more than one client PC, of any organizations,
    /// refuses the mapping instead of picking one.
    /// </summary>
    private static async Task<ComputerMapping?> MapExternalComputerAsync(IQueryable<ClientPc> candidates, X509Certificate2 cert, CertificateIdentity identity)
    {
        static async Task<(ClientPc? Match, bool Ambiguous)> UniqueAsync(IQueryable<ClientPc> query)
        {
            var matches = await query.OrderBy(p => p.Id).Take(2).ToListAsync();
            return (matches.Count == 1 ? matches[0] : null, matches.Count > 1);
        }
        static ComputerMapping Mapping(ClientPc pc, string mappedBy) => new(pc.Id, pc.Name, pc.Hostname, pc.MachineIdentifier, mappedBy);

        var thumbprint = cert.Thumbprint.ToUpperInvariant();
        var (byThumb, thumbAmbiguous) = await UniqueAsync(candidates.Where(p => p.CertificateThumbprint != null && p.CertificateThumbprint.ToUpper() == thumbprint));
        if (thumbAmbiguous) return null;
        if (byThumb != null) return Mapping(byThumb, "thumbprint");

        if (!string.IsNullOrWhiteSpace(identity.MachineIdentifier))
        {
            var lowered = identity.MachineIdentifier.Trim().ToLowerInvariant();
            var (byUri, uriAmbiguous) = await UniqueAsync(candidates.Where(p => p.MachineIdentifier != null && p.MachineIdentifier.ToLower() == lowered));
            if (uriAmbiguous) return null;
            if (byUri != null) return Mapping(byUri, "machine-uri");
        }

        var dnsNames = identity.DnsNames
            .Select(d => d.Trim().TrimEnd('.').ToLowerInvariant())
            .Where(d => d.Length > 0)
            .Distinct()
            .ToList();
        if (dnsNames.Count == 0) return null;
        var (byHost, _) = await UniqueAsync(candidates.Where(p => p.Hostname != null && dnsNames.Contains(p.Hostname.ToLower())));
        return byHost == null ? null : Mapping(byHost, "dns-hostname");
    }

    /// <summary>
    /// User certificate → Better-Auth user: UPN or rfc822Name e-mail equals the user's e-mail (case-insensitive). A
    /// certificate of a CA bound to <paramref name="trustOrganization"/> maps only to members of that organisation.
    /// </summary>
    public static async Task<UserMapping?> MapUserAsync(AppDbContext db, CertificateIdentity identity, string? trustOrganization = null)
    {
        var candidates = identity.UserCandidates;
        if (candidates.Count == 0) return null;
        var users = db.AuthUsers.AsNoTracking().Where(u => candidates.Contains(u.Email.ToLower()));
        if (trustOrganization != null) users = users.Where(u => db.AuthMembers.Any(m => m.UserId == u.Id && m.OrganizationId == trustOrganization));
        var user = await users.FirstOrDefaultAsync();
        return user == null ? null : new UserMapping(user.Id, user.Email, user.Name, user.Role);
    }

    /// <summary>
    /// Kiosk workstation identity: a valid computer certificate mapped to a ClientPc, plus the stations
    /// bound to that controller (StationControllers).
    /// </summary>
    public async Task<WorkstationIdentity> ResolveWorkstationAsync(string certificatePem)
    {
        var validation = await ValidateAsync(certificatePem);
        if (!validation.Valid)
            return new WorkstationIdentity(false, validation.Status, validation.Reason, null, Array.Empty<string>());
        if (validation.Computer == null)
            return new WorkstationIdentity(false, "Unmapped", "The certificate does not map to exactly one registered controller (machine URI, DNS hostname or thumbprint).", null, Array.Empty<string>());

        return new WorkstationIdentity(true, "Valid", null, validation.Computer, await StationKeysAsync(validation.Computer.ClientPcId));
    }

    /// <summary>
    /// Identity of a workstation the BFF already authenticated by other means (kiosk token): the registered
    /// client PC and its bound stations. Null when no such client PC exists.
    /// </summary>
    public async Task<WorkstationIdentity?> ResolveWorkstationByClientPcAsync(Guid clientPcId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var pc = await db.ClientPcs.AsNoTracking().IgnoreQueryFilters().FirstOrDefaultAsync(p => p.Id == clientPcId);
        if (pc == null) return null;
        var computer = new ComputerMapping(pc.Id, pc.Name, pc.Hostname, pc.MachineIdentifier, "clientPcId");
        return new WorkstationIdentity(true, "Valid", null, computer, await StationKeysAsync(pc.Id));
    }

    /// <summary>Ids and custom identifiers of the stations bound to a client PC.</summary>
    private async Task<IReadOnlyList<string>> StationKeysAsync(Guid clientPcId)
    {
        await using var db = await _dbFactory.CreateDbContextAsync();
        var stations = await db.StationControllers.AsNoTracking().IgnoreQueryFilters()
            .Where(sc => sc.ClientPcId == clientPcId)
            .Select(sc => new { sc.MachineId, sc.Machine!.CustomIdentifier })
            .ToListAsync();
        return stations.SelectMany(s => new[] { s.MachineId.ToString(), s.CustomIdentifier })
            .Where(k => !string.IsNullOrWhiteSpace(k))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}

/// <summary>Issuance request (POST /api/v1/certificatemanagement/issue).</summary>
public class IssueCertificateRequest
{
    /// <summary>user, computer or server.</summary>
    public string? Kind { get; set; } = "computer";
    public string? CommonName { get; set; }
    public string? UserPrincipalName { get; set; }
    public string? Email { get; set; }
    /// <summary>Computer DNS name (hostname or FQDN) → dNSName SAN.</summary>
    public string? Hostname { get; set; }
    /// <summary>Machine identifier → URI SAN urn:heimdall:machine:&lt;id&gt;.</summary>
    public string? MachineIdentifier { get; set; }
    public Guid? ClientPcId { get; set; }
    public int? ValidityDays { get; set; }
    public string? ProfileName { get; set; }
    /// <summary>Optional PKCS#10 request; when given, the key stays with the requester.</summary>
    public string? CsrPem { get; set; }
}

/// <summary>Outcome of <see cref="PkiService.RemoveTrustedCaAsync"/>.</summary>
public enum TrustStoreRemoval
{
    Removed,
    NotFound,
    /// <summary>The CA is the active Heimdall issuing CA, which cannot be removed.</summary>
    ActiveHeimdallCa
}

public sealed record IssuedCertificate(ClientCertificateRecord Record, string CertificatePem, string IssuerPem, string? Pkcs12Base64, string? Pkcs12Password);

public sealed record ComputerMapping(Guid ClientPcId, string Name, string? Hostname, string? MachineIdentifier, string MappedBy);

public sealed record UserMapping(string UserId, string Email, string Name, string? Role);

public sealed record WorkstationIdentity(bool Valid, string Status, string? Reason, ComputerMapping? Computer, IReadOnlyList<string> StationKeys);

public sealed record PkiValidationResult
{
    public bool Valid { get; init; }
    public string Status { get; init; } = "Invalid";
    public string? Reason { get; init; }
    public string? Subject { get; init; }
    public string? Issuer { get; init; }
    public string? Thumbprint { get; init; }
    public string? SerialNumber { get; init; }
    public DateTimeOffset? NotBefore { get; init; }
    public DateTimeOffset? NotAfter { get; init; }
    public string? IssuerSource { get; init; }
    public string? AnchorSource { get; init; }
    public bool HeimdallIssued { get; init; }
    /// <summary>The organisation the external CA of the chain is bound to (null: Heimdall-issued, or a platform CA).</summary>
    public string? TrustOrganizationId { get; init; }
    public CertificateIdentity? Identity { get; init; }
    public ComputerMapping? Computer { get; init; }
    public UserMapping? User { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    public static PkiValidationResult Invalid(string status, string reason) => new() { Valid = false, Status = status, Reason = reason };
}
