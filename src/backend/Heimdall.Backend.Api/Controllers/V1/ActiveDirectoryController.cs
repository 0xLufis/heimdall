using System.Text.Json;
using Heimdall.Backend.Api.Dtos;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// Active Directory OU discovery, OU approval (governance) and host import. The simulated discovery (OUs, test
/// connection, import preview) exists in dev builds only (<c>ActiveDirectoryController.Dev.cs</c>). Tenant scoped: a tenant sees whether
/// candidate hosts exist among its own client PCs only, imports into its own organization, and keeps its own OU
/// approvals; global approvals (no organization, by platform administrators) apply to tenants without their own.
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Authorize(Policy = "ItAdministration")]
[PlatformModule(PlatformModuleId.Core)]
public partial class ActiveDirectoryController : ControllerBase
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ILogger<ActiveDirectoryController> _logger;
    private readonly BackendFeatureFlags _featureFlags;

    public ActiveDirectoryController(
        IDbContextFactory<AppDbContext> dbContextFactory,
        ILogger<ActiveDirectoryController> logger,
        BackendFeatureFlags? featureFlags = null)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger;
        _featureFlags = featureFlags ?? new BackendFeatureFlags { EnableDevFeatures = true, EnableDebugFeatures = true };
    }

    /// <summary>Tenant scope of the request: null for platform administrators.</summary>
    private string? Scope => TenantScopeMiddleware.RequestScope(HttpContext);

    /// <summary>
    /// Governance rows that apply to the caller, the caller's own before the global ones. Platform administrators
    /// (unscoped) work on the global rows only.
    /// </summary>
    private async Task<List<AdOuGovernance>> ApplicableGovernancesAsync(AppDbContext db)
    {
        var scope = Scope;
        var rows = await db.AdOuGovernances.Where(g => scope != null || g.OrganizationId == null).ToListAsync();
        return rows.OrderBy(g => g.OrganizationId == null).ToList();
    }

    [HttpPost("ous/approve")]
    public async Task<IActionResult> ApproveOrganizationalUnit([FromBody] AdOuApprovalRequest request)
    {
        if (string.IsNullOrWhiteSpace(request.OuPath))
        {
            return BadRequest(new { Message = "OU path must be specified." });
        }

        var scope = Scope;
        if (scope == TenantScopeMiddleware.NoOrganizationSentinel)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(
                Heimdall.Contracts.Errors.ErrorCode.AccessDenied, "Select an active organization to approve OUs for it."));
        }

        // Tenants record their own approval (never change a global one); platform administrators the global one.
        await using var db = await _dbContextFactory.CreateTenantScopedDbContextAsync(HttpContext);
        var normalizedPath = request.OuPath.Trim();
        var gov = await db.AdOuGovernances
            .FirstOrDefaultAsync(g => g.OrganizationId == scope && g.OuPath.ToLower() == normalizedPath.ToLower());

        var isApproved = !string.Equals(request.AccessLevel, "unapproved", StringComparison.OrdinalIgnoreCase);
        var actorName = ControllerContext?.HttpContext?.User?.Identity?.Name ?? "it_admin";

        if (gov == null)
        {
            gov = new AdOuGovernance
            {
                Id = Guid.NewGuid(),
                OrganizationId = scope,
                OuPath = normalizedPath,
                AccessLevel = request.AccessLevel,
                IsApproved = isApproved,
                ApprovedBy = actorName,
                ApprovedAt = DateTimeOffset.UtcNow,
                Notes = request.Notes,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow
            };
            db.AdOuGovernances.Add(gov);
        }
        else
        {
            gov.AccessLevel = request.AccessLevel;
            gov.IsApproved = isApproved;
            gov.ApprovedBy = actorName;
            gov.ApprovedAt = DateTimeOffset.UtcNow;
            gov.Notes = request.Notes;
            gov.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync();
        _logger.LogInformation("OU governance updated for '{OuPath}': AccessLevel={AccessLevel}, Approved={Approved}", gov.OuPath, gov.AccessLevel, gov.IsApproved);

        return Ok(new
        {
            Message = $"Organizational Unit '{gov.OuPath}' governance updated.",
            Governance = gov
        });
    }

    [HttpPost("import-hosts")]
    public async Task<IActionResult> ImportHosts([FromBody] AdHostImportRequest request)
    {
        if (request.Hosts == null || request.Hosts.Count == 0)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.MissingRequiredField, "No hosts provided for import."));
        }

        var scope = Scope;
        if (scope == TenantScopeMiddleware.NoOrganizationSentinel)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(
                Heimdall.Contracts.Errors.ErrorCode.AccessDenied, "Select an active organization to import hosts into it."));
        }

        await using var db = await _dbContextFactory.CreateTenantScopedDbContextAsync(HttpContext);
        // A tenant's own rules and approvals take precedence over the global ones.
        var ouRules = await db.OuCertificateRules.Where(r => r.AutoEnroll).OrderBy(r => r.OrganizationId == null).ToListAsync();
        var governances = await ApplicableGovernancesAsync(db);

        // Enforce IT Admin Read/Write OU Approval check
        var targetOuPaths = request.Hosts
            .Select(h => h.AdOuPath)
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var ouPath in targetOuPaths)
        {
            var gov = governances.FirstOrDefault(g => g.OuPath.Equals(ouPath, StringComparison.OrdinalIgnoreCase));
            if (gov == null || !gov.IsApproved || !string.Equals(gov.AccessLevel, "read_write", StringComparison.OrdinalIgnoreCase))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(
                    Heimdall.Contracts.Errors.ErrorCode.OuNotApproved,
                    $"Active Directory Organizational Unit '{ouPath}' is not approved for Read/Write in Heimdall. Approval by an IT Administrator is required."));
            }
        }

        int importedCount = 0;
        int updatedCount = 0;
        // Machine identifiers are unique across organisations (agent reports and signed commands follow them):
        // a new host whose identifier is taken, or named twice in the request, refuses the whole import (409).
        var claimedIdentifiers = new HashSet<string>(StringComparer.Ordinal);

        foreach (var hostItem in request.Hosts)
        {
            // Tenants update only their own client PCs (not shared, organization-less ones).
            var existing = await db.ClientPcs
                .Where(p => scope == null || p.OrganizationId == scope)
                .FirstOrDefaultAsync(p => (hostItem.MacAddress != "" && p.MacAddress == hostItem.MacAddress) || (p.Hostname != null && p.Hostname == hostItem.Hostname));

            var tagsJson = hostItem.OuTags != null ? JsonSerializer.Serialize(hostItem.OuTags) : "{}";
            var tagsDoc = JsonDocument.Parse(tagsJson);

            // Determine if OU rule matches for auto-enrollment
            string? assignedThumbprint = null;
            string? assignedProfile = null;

            if (!string.IsNullOrEmpty(hostItem.AdOuPath))
            {
                var matchingRule = ouRules.FirstOrDefault(r =>
                    hostItem.AdOuPath.Equals(r.OuPath, StringComparison.OrdinalIgnoreCase) ||
                    hostItem.AdOuPath.Contains(r.OuPath, StringComparison.OrdinalIgnoreCase));

                if (matchingRule != null)
                {
                    assignedProfile = matchingRule.ProfileName;
                    assignedThumbprint = Guid.NewGuid().ToString("N").ToUpper();
                }
            }

            if (existing == null)
            {
                var machineIdentifier = string.IsNullOrWhiteSpace(hostItem.MachineIdentifier) ? null : hostItem.MachineIdentifier.Trim();
                if (machineIdentifier != null && (!claimedIdentifiers.Add(machineIdentifier) ||
                    await db.ClientPcs.IgnoreQueryFilters().AnyAsync(p => p.MachineIdentifier == machineIdentifier)))
                {
                    return Conflict(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.DuplicateEntity,
                        $"Host '{hostItem.Hostname}': a client PC with machine identifier '{machineIdentifier}' is already registered."));
                }
                var newPc = new ClientPc
                {
                    Id = Guid.NewGuid(),
                    OrganizationId = scope,
                    Name = hostItem.Name,
                    MacAddress = hostItem.MacAddress,
                    IpAddress = hostItem.IpAddress,
                    Hostname = hostItem.Hostname,
                    MachineIdentifier = machineIdentifier,
                    LastOnline = DateTimeOffset.UtcNow,
                    VlanId = hostItem.VlanId,
                    VlanName = hostItem.VlanName,
                    Subnet = hostItem.Subnet,
                    AdOuPath = hostItem.AdOuPath,
                    OuTags = tagsDoc,
                    CertificateThumbprint = assignedThumbprint,
                    CertificateProfileName = assignedProfile
                };
                db.ClientPcs.Add(newPc);
                importedCount++;
            }
            else
            {
                existing.Name = hostItem.Name;
                existing.IpAddress = hostItem.IpAddress;
                existing.VlanId = hostItem.VlanId;
                existing.VlanName = hostItem.VlanName;
                existing.Subnet = hostItem.Subnet;
                existing.AdOuPath = hostItem.AdOuPath;
                existing.OuTags = tagsDoc;
                if (!string.IsNullOrEmpty(assignedThumbprint))
                {
                    existing.CertificateThumbprint = assignedThumbprint;
                    existing.CertificateProfileName = assignedProfile;
                }
                updatedCount++;
            }
        }

        try
        {
            await db.SaveChangesAsync();
        }
        catch (DbUpdateException)
        {
            // A concurrent registration took a MAC address or machine identifier (unique indexes): nothing was imported.
            return Conflict(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.DuplicateEntity,
                "A host's MAC address or machine identifier is already registered; nothing was imported."));
        }
        _logger.LogInformation("Imported {Imported} new and updated {Updated} client PCs via Active Directory VLAN OU discovery.", importedCount, updatedCount);

        return Ok(new
        {
            Message = $"Successfully processed {request.Hosts.Count} hosts: {importedCount} imported, {updatedCount} updated.",
            ImportedCount = importedCount,
            UpdatedCount = updatedCount,
            TotalProcessed = request.Hosts.Count
        });
    }
}

