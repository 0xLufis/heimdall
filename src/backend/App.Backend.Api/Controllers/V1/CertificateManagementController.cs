using App.Backend.Api.Security.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Cryptography;
using App.Backend.Api.Dtos;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using App.Backend.Api.Security;
using App.Backend.Api.Services.Pki;
using App.Contracts.Security;
using App.Shared.Data;
using App.Shared.Entities;

namespace App.Backend.Api.Controllers.V1;

/// <summary>
/// Controller for managing enterprise and industrial X.509 PKI certificates: the trust store
/// (Heimdall root / intermediate, imported AD / enterprise CA chains), Heimdall's CA (self-signed or
/// subordinate), issuance of user and computer certificates, validation and identity mapping, and
/// Active Directory Organizational Unit (OU) certificate auto-enrollment rules.
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Authorize(Policy = "ItAdministration")]
public class CertificateManagementController : ControllerBase
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ILogger<CertificateManagementController> _logger;
    private readonly PkiService _pki;

    /// <summary>
    /// Initializes a new instance of <see cref="CertificateManagementController"/>.
    /// </summary>
    /// <param name="dbContextFactory">Factory for creating database context instances.</param>
    /// <param name="logger">Structured logger instance.</param>
    /// <param name="pki">PKI service (trust store, issuance, validation); built from the factory when not injected.</param>
    private readonly CertificateRevocationService _revocation;
    private readonly ITrustBundleDistributor? _distributor;

    public CertificateManagementController(IDbContextFactory<AppDbContext> dbContextFactory, ILogger<CertificateManagementController> logger, PkiService? pki = null,
        CertificateRevocationService? revocation = null, ITrustBundleDistributor? distributor = null)
    {
        _distributor = distributor;
        _dbContextFactory = dbContextFactory;
        _logger = logger;
        _pki = pki ?? new PkiService(dbContextFactory, NullLogger<PkiService>.Instance);
        _revocation = revocation ?? new CertificateRevocationService(dbContextFactory, NullLogger<CertificateRevocationService>.Instance);
    }

    /// <summary>Pushes the changed trust bundle to every organization's agents (the trust store is global); never fails the request.</summary>
    private async Task TrustChangedAsync(string reason)
    {
        if (_distributor != null) await _distributor.QueueAfterTrustChangeAsync(reason, CurrentUser, HttpContext?.RequestAborted ?? default);
    }

    private string CurrentUser => User?.FindFirstValue(ClaimTypes.Email) ?? User?.Identity?.Name ?? "system";

    /// <summary>The Heimdall CA in the legacy root-CA response shape (the admin UI reads it).</summary>
    private static ClientCertificateRecord AsRootRecord(TrustedCaCertificate ca) => new()
    {
        Id = ca.Id,
        CommonName = ca.Subject,
        Issuer = ca.Issuer,
        Thumbprint = ca.Thumbprint,
        ValidFrom = ca.ValidFrom ?? ca.CreatedAt,
        ValidTo = ca.ValidTo ?? ca.CreatedAt,
        Status = ca.Status,
        IsRootCa = true,
        ProfileName = ca.Source,
        KeyAlgorithm = "RSA",
        SerialNumber = ca.SerialNumber,
        RawPem = ca.RawPem,
        CreatedAt = ca.CreatedAt
    };

    /// <summary>Tenant scope of the request: null for platform administrators (see <see cref="TenantScopeMiddleware"/>).</summary>
    private string? Scope => TenantScopeMiddleware.RequestScope(HttpContext);

    /// <summary>A tenant-scoped caller without an active organization may read but not create or change tenant rows.</summary>
    private bool HasNoOrganization => Scope == TenantScopeMiddleware.NoOrganizationSentinel;

    private ObjectResult Forbidden(string message) =>
        StatusCode(StatusCodes.Status403Forbidden, new App.Contracts.Errors.ApiError(App.Contracts.Errors.ErrorCode.AccessDenied, message));

    /// <summary>
    /// Certificates the caller may see: those of the caller's organization (the <c>client_certificates</c> query
    /// filter, organization from the client PC or the issuing caller). Platform administrators see all.
    /// <paramref name="db"/> must be tenant scoped (<see cref="TenantScopedDbContextFactoryExtensions"/>).
    /// </summary>
    private static IQueryable<ClientCertificateRecord> VisibleCertificates(AppDbContext db) => db.ClientCertificates;

    /// <summary>True when the client PC exists in the caller's tenant scope.</summary>
    private async Task<bool> IsVisibleClientPcAsync(Guid clientPcId)
    {
        await using var db = await _dbContextFactory.CreateTenantScopedDbContextAsync(HttpContext);
        return await db.ClientPcs.AsNoTracking().AnyAsync(p => p.Id == clientPcId);
    }

    /// <summary>
    /// Retrieves the client and machine certificates visible to the caller, newest first.
    /// </summary>
    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        await using var db = await _dbContextFactory.CreateTenantScopedDbContextAsync(HttpContext);
        var certs = await VisibleCertificates(db)
            .OrderByDescending(c => c.CreatedAt)
            .ToListAsync();
        return Ok(certs);
    }

    /// <summary>
    /// The active Heimdall issuing CA (self-signed root or subordinate CA). A self-signed root is
    /// created on first use. Kept in the trust store (<c>trusted_ca_certificates</c>) with its key.
    /// </summary>
    [HttpGet("root-ca")]
    public async Task<IActionResult> GetRootCa()
    {
        var ca = await _pki.EnsureHeimdallCaAsync(CurrentUser);
        return Ok(AsRootRecord(ca));
    }

    /// <summary>
    /// Imports enterprise CA certificate(s) (PEM, one or more blocks) into the trust store.
    /// <c>Source</c> is "ad" (AD CS chain) or "imported" (default). Heimdall's own issuing CA is not
    /// changed; use root-ca/subordinate/* to make Heimdall's CA subordinate to an enterprise CA.
    /// </summary>
    /// <param name="request">Request containing raw PEM (or Base64 DER) certificate text and profile metadata.</param>
    [Authorize(Policy = AuthorizationPolicies.SystemAdministration)] // global trust: platform administrators only (also ItAdministration from the class)
    [HttpPost("root-ca/import")]
    public async Task<IActionResult> ImportRootCertificate([FromBody] ImportRootCertRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.RawPem))
        {
            return BadRequest(new App.Contracts.Errors.ApiError(App.Contracts.Errors.ErrorCode.MissingRequiredField, "Raw certificate PEM or CRT text is required."));
        }

        var pem = request.RawPem.Contains("-----BEGIN", StringComparison.Ordinal)
            ? request.RawPem
            : "-----BEGIN CERTIFICATE-----\n" + request.RawPem.Trim() + "\n-----END CERTIFICATE-----";
        try
        {
            var imported = await _pki.ImportTrustedCasAsync(pem, request.Source ?? TrustSources.Imported, request.Description ?? request.ProfileName, CurrentUser);
            await TrustChangedAsync("CA import");
            var first = AsRootRecord(imported[0]);
            first.ProfileName = request.ProfileName ?? imported[0].Source;
            return Ok(first);
        }
        catch (ArgumentException ex)
        {
            _logger.LogWarning("Rejected CA import: {Message}", ex.Message);
            return BadRequest(new { Message = ex.Message });
        }
    }

    /// <summary>Downloads the active Heimdall CA certificate (with its chain for a subordinate CA) as PEM.</summary>
    [HttpGet("root-ca/download")]
    public async Task<IActionResult> DownloadRootCertificate()
    {
        var ca = await _pki.EnsureHeimdallCaAsync(CurrentUser);
        using var certificate = X509Certificate2.CreateFromPem(ca.RawPem!);
        var pem = await _pki.BuildChainPemAsync(certificate);
        return File(Encoding.UTF8.GetBytes(pem), "application/x-x509-ca-cert", "heimdall-project-root-ca.crt");
    }

    /// <summary>Creates a new self-signed Heimdall root CA; the previous Heimdall CA stays trusted (Superseded).</summary>
    [Authorize(Policy = AuthorizationPolicies.SystemAdministration)] // global trust: platform administrators only (also ItAdministration from the class)
    [HttpPost("root-ca/self-signed")]
    public async Task<IActionResult> CreateSelfSignedRoot([FromBody] CreateCaRequest? request)
    {
        var ca = await _pki.CreateSelfSignedRootAsync(CurrentUser, string.IsNullOrWhiteSpace(request?.Subject) ? null : request!.Subject);
        await TrustChangedAsync("new self-signed root");
        return Ok(AsRootRecord(ca));
    }

    /// <summary>
    /// Subordinate root, step 1: generates the Heimdall CA key and returns a PKCS#10 CSR to be signed by
    /// an AD / enterprise CA (SubCA template).
    /// </summary>
    [Authorize(Policy = AuthorizationPolicies.SystemAdministration)] // global trust: platform administrators only (also ItAdministration from the class)
    [HttpPost("root-ca/subordinate/csr")]
    public async Task<IActionResult> CreateSubordinateCsr([FromBody] CreateCaRequest? request)
    {
        var pending = await _pki.CreateSubordinateRequestAsync(request?.Subject, CurrentUser);
        return Ok(new { pending.Id, pending.Subject, pending.Status, pending.CsrPem });
    }

    /// <summary>
    /// Subordinate root, step 2: imports the CA-signed certificate and its chain (PEM, up to the root).
    /// Validated on import (key match, CA flag, chain); the chain is added to the trust store as "ad".
    /// </summary>
    [Authorize(Policy = AuthorizationPolicies.SystemAdministration)] // global trust: platform administrators only (also ItAdministration from the class)
    [HttpPost("root-ca/subordinate/complete")]
    public async Task<IActionResult> CompleteSubordinate([FromBody] CompleteSubordinateRequest request)
    {
        if (string.IsNullOrWhiteSpace(request?.CertificatePem))
            return BadRequest(new { Message = "CertificatePem is required." });
        try
        {
            var ca = await _pki.CompleteSubordinateAsync(request.CertificatePem, request.ChainPem, CurrentUser);
            await TrustChangedAsync("subordinate CA completed");
            return Ok(AsRootRecord(ca));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or CryptographicException)
        {
            return BadRequest(new { Message = ex.Message });
        }
    }

    /// <summary>The trust store: trusted CA certificates with source and status (keys are never returned).</summary>
    [HttpGet("trust-store")]
    public async Task<IActionResult> GetTrustStore() => Ok(await _pki.ListTrustStoreAsync());

    /// <summary>
    /// Imports CA certificate(s) into the trust store (Source "ad" or "imported"), for the organisation named by
    /// <c>organizationId</c> (its certificates then authenticate and map only inside it) or, without one, for every
    /// organisation (a platform CA). 400 for an organisation that does not exist.
    /// </summary>
    [Authorize(Policy = AuthorizationPolicies.SystemAdministration)] // global trust: platform administrators only (also ItAdministration from the class)
    [HttpPost("trust-store/import")]
    public async Task<IActionResult> ImportTrustedCa([FromBody] ImportTrustedCaRequest request)
    {
        if (string.IsNullOrWhiteSpace(request?.Pem)) return BadRequest(new { Message = "Pem is required." });
        if (await UnknownOrganizationAsync(request.OrganizationId) is { } unknown) return unknown;
        try
        {
            var imported = await _pki.ImportTrustedCasAsync(request.Pem, request.Source ?? TrustSources.Imported, request.Notes, CurrentUser, request.OrganizationId);
            await TrustChangedAsync("trust-store import");
            return Ok(imported);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { Message = ex.Message });
        }
    }

    /// <summary>
    /// Binds an external (AD or imported) CA of the trust store to an organisation (<c>organizationId</c>), or makes it a
    /// platform CA again (null / empty): its certificates then authenticate and map only inside that organisation.
    /// Audited (<c>TrustedCaOrganizationChanged</c>). 400 for a Heimdall CA (it keeps its platform role) or an unknown
    /// organisation, 404 for an unknown row.
    /// </summary>
    [Authorize(Policy = AuthorizationPolicies.SystemAdministration)] // global trust: platform administrators only (also ItAdministration from the class)
    [HttpPut("trust-store/{id:guid}/organization")]
    public async Task<IActionResult> SetTrustedCaOrganization(Guid id, [FromBody] TrustedCaOrganizationRequest request)
    {
        if (await UnknownOrganizationAsync(request?.OrganizationId) is { } unknown) return unknown;
        try
        {
            if (await _pki.SetTrustOrganizationAsync(id, request?.OrganizationId, CurrentUser) is not { } row) return NotFound();
            return Ok(row);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { Message = ex.Message });
        }
    }

    /// <summary>400 for a named organisation that does not exist; null when none is named or it exists.</summary>
    private async Task<IActionResult?> UnknownOrganizationAsync(string? organizationId)
    {
        if (string.IsNullOrWhiteSpace(organizationId)) return null;
        var id = organizationId.Trim();
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        return await db.AuthOrganizations.AsNoTracking().AnyAsync(o => o.Id == id) ? null : BadRequest(new { Message = $"Organization '{id}' does not exist." });
    }

    /// <summary>Stops trusting a CA certificate (certificates chaining only to it no longer validate).</summary>
    [Authorize(Policy = AuthorizationPolicies.SystemAdministration)] // global trust: platform administrators only (also ItAdministration from the class)
    [HttpPost("trust-store/{id:guid}/disable")]
    public async Task<IActionResult> DisableTrustedCa(Guid id)
    {
        if (await _pki.SetTrustStatusAsync(id, enabled: false) is not { } row) return NotFound();
        await TrustChangedAsync("trust-store disable");
        return Ok(row);
    }

    /// <summary>Trusts a previously disabled CA certificate again.</summary>
    [Authorize(Policy = AuthorizationPolicies.SystemAdministration)] // global trust: platform administrators only (also ItAdministration from the class)
    [HttpPost("trust-store/{id:guid}/enable")]
    public async Task<IActionResult> EnableTrustedCa(Guid id)
    {
        if (await _pki.SetTrustStatusAsync(id, enabled: true) is not { } row) return NotFound();
        await TrustChangedAsync("trust-store enable");
        return Ok(row);
    }

    /// <summary>
    /// Removes a CA certificate from the trust store (a pending subordinate CSR included). 409 for the active Heimdall
    /// CA: replace it first. Certificates chaining only to the removed CA stop validating; agents get the new bundle.
    /// </summary>
    [Authorize(Policy = AuthorizationPolicies.SystemAdministration)] // global trust: platform administrators only (also ItAdministration from the class)
    [HttpDelete("trust-store/{id:guid}")]
    public async Task<IActionResult> RemoveTrustedCa(Guid id)
    {
        switch (await _pki.RemoveTrustedCaAsync(id, CurrentUser))
        {
            case TrustStoreRemoval.NotFound:
                return NotFound();
            case TrustStoreRemoval.ActiveHeimdallCa:
                return Conflict(new App.Contracts.Errors.ApiError(App.Contracts.Errors.ErrorCode.InvalidInput,
                    "The active Heimdall CA cannot be removed; create a new root or complete a subordinate CA first."));
            default:
                await TrustChangedAsync("trust-store delete");
                return NoContent();
        }
    }

    /// <summary>
    /// Queues the current trust bundle for agents as a signed <c>SET_MASTER_POLICY</c> carrying only
    /// <c>TrustedCaCertificatesPem</c>. Scoped like the master policy push: tenant IT administrators reach their own
    /// organization's agents; platform administrators choose <c>organizationId</c> (default: their active organization)
    /// or <c>allOrganizations: true</c>. 503 when commands cannot be signed. Trust-store changes push automatically.
    /// </summary>
    [HttpPost("trust-bundle/push")]
    public async Task<IActionResult> PushTrustBundle([FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] TrustBundlePushRequest? request = null)
    {
        if (_distributor is not { CanDistribute: true })
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new App.Contracts.Errors.ApiError(App.Contracts.Errors.ErrorCode.SignatureVerificationFailed,
                "Command signing is unavailable: HEIMDALL_MASTER_PRIVATE_KEY is not configured."));
        }
        string? organizationId;
        var all = false;
        if (Scope != null)
        {
            if (HasNoOrganization) return Forbidden("Select an active organization to push the trust bundle to its agents.");
            if (request?.AllOrganizations == true || (!string.IsNullOrWhiteSpace(request?.OrganizationId) && request!.OrganizationId.Trim() != Scope))
                return Forbidden("Only platform administrators push to other organizations' agents.");
            organizationId = Scope;
        }
        else
        {
            all = request?.AllOrganizations == true;
            organizationId = string.IsNullOrWhiteSpace(request?.OrganizationId)
                ? User?.FindFirst(TenantScopeMiddleware.OrgClaimType)?.Value
                : request!.OrganizationId.Trim();
            if (!all && string.IsNullOrWhiteSpace(organizationId))
                return BadRequest(new App.Contracts.Errors.ApiError(App.Contracts.Errors.ErrorCode.MissingRequiredField,
                    "Choose the target: organizationId (or an active organization), or allOrganizations: true."));
        }
        try
        {
            return Ok(await _distributor.QueueAsync(organizationId, all, CurrentUser, HttpContext.RequestAborted));
        }
        catch (TrustBundleEmptyException ex)
        {
            return Conflict(new App.Contracts.Errors.ApiError(App.Contracts.Errors.ErrorCode.InvalidInput, ex.Message));
        }
    }

    /// <summary>
    /// PEM bundle of the trusted CA certificates. Public data (CA certificates); agents use it as
    /// <c>TrustedCaCertificatesPem</c> to verify plugin signatures.
    /// </summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Anonymous)]
    [HttpGet("trust-bundle")]
    public async Task<IActionResult> GetTrustBundle() =>
        Content(await _pki.GetTrustBundlePemAsync(), "application/x-pem-file");

    /// <summary>
    /// Certificate revocation list of the active Heimdall CA (or of the CA with thumbprint <paramref name="ca"/>),
    /// DER (<c>application/pkix-crl</c>) or PEM with <c>format=pem</c>. Public, like the CA certificates.
    /// </summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Anonymous)]
    [HttpGet("crl")]
    public async Task<IActionResult> GetCrl([FromQuery] string? ca, [FromQuery] string? format, CancellationToken cancellationToken)
    {
        var crl = await _revocation.GetCrlAsync(string.IsNullOrWhiteSpace(ca) ? null : ca.Trim(), cancellationToken);
        if (crl == null) return NotFound(new { Message = "No Heimdall CA with a signing key matches." });
        return string.Equals(format, "pem", StringComparison.OrdinalIgnoreCase)
            ? Content(PemEncoding.WriteString("X509 CRL", crl) + "\n", "application/x-pem-file")
            : File(crl, CertificateRevocationService.CrlContentType, "heimdall-ca.crl");
    }

    /// <summary>OCSP responder (RFC 6960, POST with <c>application/ocsp-request</c>) for Heimdall-issued certificates.</summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Anonymous)]
    [HttpPost("ocsp")]
    [RequestSizeLimit(CertificateRevocationService.MaxOcspRequestBytes)]
    [Consumes(CertificateRevocationService.OcspRequestContentType)]
    public async Task<IActionResult> Ocsp(CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        await Request.Body.CopyToAsync(buffer, cancellationToken);
        return File(await _revocation.RespondAsync(buffer.ToArray(), cancellationToken), CertificateRevocationService.OcspResponseContentType);
    }

    /// <summary>OCSP over GET (RFC 6960 appendix A.1): the DER request base64- and URL-encoded in the path.</summary>
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Anonymous)]
    [HttpGet("ocsp/{**request}")]
    public async Task<IActionResult> OcspGet(string request, CancellationToken cancellationToken)
    {
        byte[] der;
        try
        {
            der = Convert.FromBase64String(Uri.UnescapeDataString(request ?? string.Empty));
        }
        catch (FormatException)
        {
            der = Array.Empty<byte>();
        }
        var response = der.Length is 0 or > CertificateRevocationService.MaxOcspRequestBytes
            ? CertificateRevocationService.StatusOnly(CertificateRevocationService.OcspResponseStatus.MalformedRequest)
            : await _revocation.RespondAsync(der, cancellationToken);
        return File(response, CertificateRevocationService.OcspResponseContentType);
    }

    /// <summary>
    /// Issues a user or computer certificate from the Heimdall CA (SAN conventions: users UPN / e-mail,
    /// computers DNS hostname + urn:heimdall:machine:&lt;id&gt;). Without a CSR the generated key is
    /// returned once as PKCS#12 with a random password.
    /// </summary>
    [HttpPost("issue")]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> Issue([FromBody] IssueCertificateRequest request)
    {
        if (request == null) return BadRequest(new { Message = "Request body is required." });
        // Compared as issuance reads it (trimmed, any case): "server " is the server's countersigning identity too.
        if (PkiService.NormalizeKind(request.Kind) == "server")
            return BadRequest(new { Message = "The server certificate is created by Heimdall itself." });
        if (request.ClientPcId is { } requestedPc && !await IsVisibleClientPcAsync(requestedPc))
            return NotFound(new { Message = $"Client PC {requestedPc} was not found." });
        if (HasNoOrganization) return Forbidden("Select an active organization to issue certificates.");
        try
        {
            return Ok(await _pki.IssueAsync(request, CurrentUser, Scope));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new { Message = ex.Message });
        }
    }

    /// <summary>Validates a certificate (chain, validity, revocation) and maps it to a ClientPc / user.</summary>
    [HttpPost("validate")]
    public async Task<IActionResult> Validate([FromBody] ValidateCertificateRequest request)
    {
        if (string.IsNullOrWhiteSpace(request?.CertificatePem)) return BadRequest(new { Message = "CertificatePem is required." });
        return Ok(await _pki.ValidateAsync(request.CertificatePem, request.ChainPem));
    }

    /// <summary>
    /// Retrieves all configured Active Directory OU certificate assignment and auto-enrollment rules.
    /// </summary>
    /// <remarks>
    /// Tenants see the global rules (no organization, maintained by platform administrators) and their own; the
    /// example rules are seeded as global rules once, when the table is empty.
    /// </remarks>
    [HttpGet("ou-rules")]
    public async Task<IActionResult> GetOuRules()
    {
        await using var db = await _dbContextFactory.CreateTenantScopedDbContextAsync(HttpContext);
        var rules = await db.OuCertificateRules
            .OrderBy(r => r.OuPath)
            .ToListAsync();

        if (rules.Count == 0 && !await db.OuCertificateRules.IgnoreQueryFilters().AnyAsync())
        {
            // Seed initial industrial OU rules (global) if none exist
            var defaultRules = new List<OuCertificateRule>
            {
                new()
                {
                    Id = Guid.NewGuid(),
                    OuPath = "OU=Robotics,OU=VLAN10-Production,DC=factory,DC=corp",
                    ProfileName = "High-Assurance-Robotics-mTLS",
                    ValidityYears = 2,
                    AutoEnroll = true,
                    KeyAlgorithm = "RSA-2048",
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                new()
                {
                    Id = Guid.NewGuid(),
                    OuPath = "OU=Fastening,OU=VLAN50-Joining,DC=factory,DC=corp",
                    ProfileName = "Line-Gateway-Joining-mTLS",
                    ValidityYears = 2,
                    AutoEnroll = true,
                    KeyAlgorithm = "RSA-2048",
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                },
                new()
                {
                    Id = Guid.NewGuid(),
                    OuPath = "OU=AOI-Vision,OU=VLAN20-Inspection,DC=factory,DC=corp",
                    ProfileName = "Vision-Edge-Telemetry-Profile",
                    ValidityYears = 3,
                    AutoEnroll = true,
                    KeyAlgorithm = "ECDSA-P256",
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                }
            };

            db.OuCertificateRules.AddRange(defaultRules);
            await db.SaveChangesAsync();
            rules = defaultRules;
        }

        return Ok(rules);
    }

    /// <summary>
    /// Creates or updates an Active Directory OU certificate assignment rule.
    /// </summary>
    /// <param name="dto">Rule specification containing OU path, profile name, and validity parameters.</param>
    [HttpPost("ou-rules")]
    public async Task<IActionResult> SaveOuRule([FromBody] SaveOuRuleDto dto)
    {
        if (string.IsNullOrWhiteSpace(dto.OuPath) || string.IsNullOrWhiteSpace(dto.ProfileName))
        {
            return BadRequest(new { Message = "OuPath and ProfileName are required." });
        }

        if (HasNoOrganization) return Forbidden("Select an active organization to manage its OU certificate rules.");
        await using var db = await _dbContextFactory.CreateTenantScopedDbContextAsync(HttpContext);

        OuCertificateRule? rule = null;
        if (dto.Id.HasValue && dto.Id.Value != Guid.Empty)
        {
            rule = await db.OuCertificateRules.FirstOrDefaultAsync(r => r.Id == dto.Id.Value);
            if (rule != null && Scope != null && rule.OrganizationId != Scope)
                return Forbidden("Global OU certificate rules can only be changed by platform administrators.");
        }

        else
        {
            // No id: one rule per (organization, OU path). Saving the same OU again updates that rule
            // instead of adding a duplicate (OU paths are LDAP names, compared case-insensitively).
            var ouPath = dto.OuPath.Trim();
            var organizationId = Scope;
            var candidates = await db.OuCertificateRules
                .Where(r => r.OrganizationId == organizationId)
                .ToListAsync();
            rule = candidates.FirstOrDefault(r => string.Equals(r.OuPath.Trim(), ouPath, StringComparison.OrdinalIgnoreCase));
        }

        if (rule == null)
        {
            rule = new OuCertificateRule
            {
                Id = Guid.NewGuid(),
                OrganizationId = Scope,
                OuPath = dto.OuPath.Trim(),
                ProfileName = dto.ProfileName.Trim(),
                ValidityYears = dto.ValidityYears > 0 ? dto.ValidityYears : 2,
                AutoEnroll = dto.AutoEnroll,
                KeyAlgorithm = dto.KeyAlgorithm ?? "RSA-2048",
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            db.OuCertificateRules.Add(rule);
        }
        else
        {
            rule.OuPath = dto.OuPath.Trim();
            rule.ProfileName = dto.ProfileName.Trim();
            rule.ValidityYears = dto.ValidityYears > 0 ? dto.ValidityYears : 2;
            rule.AutoEnroll = dto.AutoEnroll;
            rule.KeyAlgorithm = dto.KeyAlgorithm ?? rule.KeyAlgorithm;
            rule.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync();
        _logger.LogInformation("Saved OU certificate assignment rule: {OuPath} -> {Profile}", rule.OuPath, rule.ProfileName);
        return Ok(rule);
    }

    /// <summary>
    /// Deletes an OU certificate assignment rule by its identifier.
    /// </summary>
    /// <param name="id">Unique identifier of the rule to delete.</param>
    [HttpDelete("ou-rules/{id}")]
    public async Task<IActionResult> DeleteOuRule(Guid id)
    {
        await using var db = await _dbContextFactory.CreateTenantScopedDbContextAsync(HttpContext);
        var rule = await db.OuCertificateRules.FirstOrDefaultAsync(r => r.Id == id);
        if (rule == null) return NotFound();
        if (Scope != null && rule.OrganizationId != Scope)
            return Forbidden("Global OU certificate rules can only be changed by platform administrators.");

        db.OuCertificateRules.Remove(rule);
        await db.SaveChangesAsync();
        _logger.LogInformation("Deleted OU certificate rule {Id} ({OuPath})", id, rule.OuPath);
        return Ok(new { Message = "Rule deleted successfully" });
    }

    /// <summary>
    /// Reconciles client PCs with active auto-enrollment OU certificate rules, issuing certificates for uncertified nodes.
    /// </summary>
    [HttpPost("sync-ou-certificates")]
    public async Task<IActionResult> SyncOuCertificates()
    {
        // Tenant IT administrators reconcile only their organization's client PCs.
        await using var db = await _dbContextFactory.CreateTenantScopedDbContextAsync(HttpContext);
        // A tenant's own rules take precedence over global ones for the same OU.
        var rules = await db.OuCertificateRules.Where(r => r.AutoEnroll).OrderBy(r => r.OrganizationId == null).ToListAsync();
        var pcs = await db.ClientPcs.Where(p => !string.IsNullOrEmpty(p.AdOuPath)).ToListAsync();

        int syncedCount = 0;

        foreach (var pc in pcs)
        {
            // Find rule matching OU path
            var matchingRule = rules.FirstOrDefault(r =>
                pc.AdOuPath!.Equals(r.OuPath, StringComparison.OrdinalIgnoreCase) ||
                pc.AdOuPath!.Contains(r.OuPath, StringComparison.OrdinalIgnoreCase));

            if (matchingRule == null) continue;

            // Check if active cert with this profile already exists
            var existingCert = await db.ClientCertificates
                .FirstOrDefaultAsync(c => c.ClientPcId == pc.Id && c.Status == "Active" && c.ProfileName == matchingRule.ProfileName);

            if (existingCert == null)
            {
                IssuedCertificate issued;
                try
                {
                    issued = await _pki.IssueAsync(new IssueCertificateRequest
                    {
                        Kind = "computer",
                        CommonName = pc.Hostname ?? pc.Name,
                        Hostname = pc.Hostname ?? pc.Name,
                        MachineIdentifier = pc.MachineIdentifier,
                        ClientPcId = pc.Id,
                        ProfileName = matchingRule.ProfileName,
                        ValidityDays = matchingRule.ValidityYears * 365
                    }, CurrentUser, Scope);
                }
                catch (ArgumentException ex)
                {
                    // A tenant enrols only its own client PCs, never under a platform host name (PkiService.IssueAsync).
                    _logger.LogWarning("OU certificate sync skipped client PC {ClientPcId}: {Reason}", pc.Id, ex.Message);
                    continue;
                }

                pc.CertificateThumbprint = issued.Record.Thumbprint;
                pc.CertificateProfileName = matchingRule.ProfileName;
                syncedCount++;
            }
            else
            {
                pc.CertificateThumbprint = existingCert.Thumbprint;
                pc.CertificateProfileName = matchingRule.ProfileName;
            }
        }

        await db.SaveChangesAsync();
        _logger.LogInformation("Synced OU certificates: {Count} devices auto-enrolled across {Rules} active rules", syncedCount, rules.Count);
        return Ok(new { Message = $"OU Certificate Synchronization complete. {syncedCount} hosts enrolled.", SyncedCount = syncedCount, ActiveRulesCount = rules.Count });
    }

    /// <summary>
    /// Generates and assigns an X.509 client certificate for a specified common name or industrial controller.
    /// </summary>
    /// <param name="request">Certificate generation request parameters.</param>
    [HttpPost("generate")]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> GenerateCertificate([FromBody] GenerateCertRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.CommonName))
        {
            return BadRequest(new { Message = "CommonName is required." });
        }

        if (HasNoOrganization) return Forbidden("Select an active organization to issue certificates.");
        string? hostname = request.CommonName;
        string? machineIdentifier = null;
        if (request.ClientPcId is { } pcId)
        {
            await using var db = await _dbContextFactory.CreateTenantScopedDbContextAsync(HttpContext);
            var pc = await db.ClientPcs.AsNoTracking().FirstOrDefaultAsync(p => p.Id == pcId);
            if (pc == null) return NotFound(new { Message = $"Client PC {pcId} was not found." });
            hostname = pc.Hostname ?? hostname;
            machineIdentifier = pc.MachineIdentifier;
        }

        var issued = await _pki.IssueAsync(new IssueCertificateRequest
        {
            Kind = "computer",
            CommonName = request.CommonName,
            Hostname = hostname,
            MachineIdentifier = machineIdentifier,
            ClientPcId = request.ClientPcId,
            ValidityDays = (request.ValidityYears > 0 ? request.ValidityYears : 1) * 365
        }, CurrentUser, Scope);

        _logger.LogInformation("Generated client certificate for {CommonName} (Thumbprint: {Thumbprint})", issued.Record.CommonName, issued.Record.Thumbprint);
        return Ok(issued.Record);
    }

    /// <summary>
    /// Revokes an issued client certificate by its unique identifier.
    /// </summary>
    /// <param name="id">Unique identifier of the certificate record to revoke.</param>
    /// <param name="request">Optional RFC 5280 reason (<c>KeyCompromise</c>, <c>Superseded</c>, <c>CessationOfOperation</c> ...).</param>
    [HttpPost("{id}/revoke")]
    public async Task<IActionResult> RevokeCertificate(Guid id,
        [FromBody(EmptyBodyBehavior = Microsoft.AspNetCore.Mvc.ModelBinding.EmptyBodyBehavior.Allow)] RevokeCertificateRequest? request = null)
    {
        await using var db = await _dbContextFactory.CreateTenantScopedDbContextAsync(HttpContext);
        var cert = await VisibleCertificates(db).FirstOrDefaultAsync(c => c.Id == id);
        if (cert == null) return NotFound();

        CertificateRevocationService.MarkRevoked(cert, CertificateRevocationService.ParseReason(request?.Reason), DateTimeOffset.UtcNow, CurrentUser);
        await db.SaveChangesAsync();

        _logger.LogInformation("Revoked client certificate {Id} (Thumbprint: {Thumbprint})", id, cert.Thumbprint);
        return Ok(new { Message = "Certificate revoked successfully", Certificate = cert });
    }
}

