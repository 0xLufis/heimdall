using System.Security.Claims;
using App.Backend.Api.Dtos;
using App.Backend.Api.Security;
using App.Contracts.Security;
using App.Shared.Data;
using App.Shared.Entities;
using App.Contracts.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace App.Backend.Api.Controllers.V1;

/// <summary>
/// Security group mappings for outside IT systems, authenticated by an automation API key
/// (<see cref="AutomationApiKeyDefaults.Scheme"/>; session cookies are not accepted). A key bound to
/// an organization sees and changes only that organization's mappings.
/// </summary>
[ApiController]
[Route("api/v1/automation/security-groups")]
public class AutomationSecurityGroupController : ControllerBase
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly IMemoryCache _memoryCache;
    private readonly ILogger<AutomationSecurityGroupController> _logger;

    public AutomationSecurityGroupController(
        IDbContextFactory<AppDbContext> dbContextFactory,
        IMemoryCache memoryCache,
        ILogger<AutomationSecurityGroupController> logger)
    {
        _dbContextFactory = dbContextFactory;
        _memoryCache = memoryCache;
        _logger = logger;
    }

    /// <summary>Organization of the calling key; null for a key over every organization.</summary>
    private string? KeyOrganizationId => User.FindFirstValue(TenantScopeMiddleware.OrgClaimType);

    private string KeyId => User.FindFirstValue(AutomationApiKeyDefaults.KeyIdClaimType) ?? "unknown";

    private string KeyName => User.Identity?.Name ?? "automation";

    /// <summary>Audit actor: the key, not a user.</summary>
    private string ActorId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? $"automation-key:{KeyId}";

    /// <summary>Claim carrying the key's system type (ServiceNow, Jira, ...), the default <see cref="SecurityGroupMapping.SourceSystem"/>.</summary>
    public const string AutomationSystemTypeClaim = AutomationApiKeyDefaults.SystemTypeClaimType;

    private static string AuditAction(string verb) => $"AUTOMATION_{verb}";

    private IQueryable<SecurityGroupMapping> Visible(AppDbContext db)
    {
        var organizationId = KeyOrganizationId;
        return organizationId == null
            ? db.SecurityGroupMappings
            : db.SecurityGroupMappings.Where(m => m.OrganizationId == organizationId);
    }

    /// <summary>Mappings visible to the key, optionally filtered (case-insensitive) by provider, role and organization.</summary>
    [HttpGet("mappings")]
    [Authorize(AuthenticationSchemes = AutomationApiKeyDefaults.Scheme, Policy = AuthorizationPolicies.AutomationSecurityGroupsRead)]
    public async Task<ActionResult<AutomationMappingListDto>> ListMappings(
        [FromQuery] string? identityProvider, [FromQuery] string? role, [FromQuery] string? organizationId,
        CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var mappings = await Visible(db).AsNoTracking().OrderByDescending(m => m.CreatedAt).ToListAsync(cancellationToken);
        var filtered = mappings
            .Where(m => identityProvider == null || string.Equals(m.IdentityProvider, identityProvider, StringComparison.OrdinalIgnoreCase))
            .Where(m => role == null || string.Equals(m.MappedRole, role, StringComparison.OrdinalIgnoreCase))
            .Where(m => organizationId == null || string.Equals(m.OrganizationId, organizationId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        return Ok(new AutomationMappingListDto { Count = filtered.Count, KeyId = KeyId, Data = filtered });
    }

    /// <summary>
    /// Creates or updates (same identity provider, group and organization) a mapping from a ticketing
    /// workflow, with its provenance. A key bound to an organization always writes that organization;
    /// roles granting platform administration are refused. 201 when created, 200 when updated.
    /// </summary>
    [HttpPost("mappings")]
    [Authorize(AuthenticationSchemes = AutomationApiKeyDefaults.Scheme, Policy = AuthorizationPolicies.AutomationSecurityGroupsWrite)]
    public async Task<ActionResult<AutomationMappingWriteResultDto>> UpsertMapping([FromBody] SecurityGroupMappingWriteDto dto, CancellationToken cancellationToken)
    {
        var keyOrganizationId = KeyOrganizationId;
        var requestedOrganizationId = SecurityGroupMappingWriteDto.Optional(dto.OrganizationId);
        if (keyOrganizationId != null && requestedOrganizationId != null && requestedOrganizationId != keyOrganizationId)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                "This key can only write mappings of its own organization."));
        }

        var candidate = new SecurityGroupMapping();
        dto.ApplyTo(candidate);
        candidate.OrganizationId = keyOrganizationId ?? requestedOrganizationId;
        candidate.SourceSystem ??= User.FindFirstValue(AutomationSystemTypeClaim) ?? KeyName;
        var error = SecurityGroupMappingRules.Validate(candidate, mayGrantPlatformAdministration: false);
        if (error != null) return BadRequest(new ApiError(ErrorCode.InvalidInput, error));

        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var existing = await db.SecurityGroupMappings.FirstOrDefaultAsync(m =>
            m.IdentityProvider == candidate.IdentityProvider
            && m.GroupIdentifier == candidate.GroupIdentifier
            && m.OrganizationId == candidate.OrganizationId, cancellationToken);

        var now = DateTimeOffset.UtcNow;
        SecurityGroupMapping mapping;
        if (existing == null)
        {
            mapping = candidate;
            mapping.Id = Guid.NewGuid();
            mapping.CreatedAt = mapping.UpdatedAt = now;
            db.SecurityGroupMappings.Add(mapping);
            db.AuditLogs.Add(SecurityGroupMappingRules.Audit(AuditAction("CREATE"), mapping, ActorId, KeyName));
        }
        else
        {
            if (HeimdallRoles.PlatformAdministration.Contains(existing.MappedRole))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                    "Mappings that grant platform administration cannot be changed by automation."));
            }
            var before = SecurityGroupMappingRules.Snapshot(existing);
            dto.ApplyTo(existing);
            existing.OrganizationId = candidate.OrganizationId;
            existing.SourceSystem = candidate.SourceSystem;
            existing.UpdatedAt = now;
            mapping = existing;
            db.AuditLogs.Add(SecurityGroupMappingRules.Audit(AuditAction("UPDATE"), mapping, ActorId, KeyName, before));
        }
        await db.SaveChangesAsync(cancellationToken);
        DynamicSecurityGroupClaimsTransformer.InvalidateCache(_memoryCache);
        _logger.LogInformation("Automation key {KeyId} {Action} security group mapping {Group} -> {Role} (ticket {Ticket})",
            KeyId, existing == null ? "created" : "updated", mapping.GroupIdentifier, mapping.MappedRole, mapping.SourceTicketId ?? "-");

        var result = new AutomationMappingWriteResultDto { Created = existing == null, KeyId = KeyId, Mapping = mapping };
        return existing == null ? StatusCode(StatusCodes.Status201Created, result) : Ok(result);
    }

    /// <summary>Partial update of a mapping visible to the key.</summary>
    [HttpPatch("mappings/{id:guid}")]
    [Authorize(AuthenticationSchemes = AutomationApiKeyDefaults.Scheme, Policy = AuthorizationPolicies.AutomationSecurityGroupsWrite)]
    public async Task<ActionResult<SecurityGroupMapping>> PatchMapping(Guid id, [FromBody] SecurityGroupMappingPatchDto dto, CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var mapping = await Visible(db).FirstOrDefaultAsync(m => m.Id == id, cancellationToken);
        if (mapping == null) return NotFound();
        if (HeimdallRoles.PlatformAdministration.Contains(mapping.MappedRole))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                "Mappings that grant platform administration cannot be changed by automation."));
        }

        var before = SecurityGroupMappingRules.Snapshot(mapping);
        if (dto.DisplayName != null) mapping.DisplayName = dto.DisplayName.Trim();
        if (dto.MappedRole != null) mapping.MappedRole = dto.MappedRole.Trim();
        if (dto.IsEnabled is { } enabled) mapping.IsEnabled = enabled;
        if ((dto.SourceTicketId ?? dto.TicketId) is { } ticket) mapping.SourceTicketId = SecurityGroupMappingWriteDto.Optional(ticket);
        if (dto.RequestedBy != null) mapping.RequestedBy = SecurityGroupMappingWriteDto.Optional(dto.RequestedBy);
        if (dto.ApprovedBy != null) mapping.ApprovedBy = SecurityGroupMappingWriteDto.Optional(dto.ApprovedBy);
        if (dto.Reason != null) mapping.Reason = SecurityGroupMappingWriteDto.Optional(dto.Reason);
        var error = SecurityGroupMappingRules.Validate(mapping, mayGrantPlatformAdministration: false);
        if (error != null) return BadRequest(new ApiError(ErrorCode.InvalidInput, error));
        mapping.UpdatedAt = DateTimeOffset.UtcNow;

        db.AuditLogs.Add(SecurityGroupMappingRules.Audit(AuditAction("UPDATE"), mapping, ActorId, KeyName, before));
        await db.SaveChangesAsync(cancellationToken);
        DynamicSecurityGroupClaimsTransformer.InvalidateCache(_memoryCache);
        return Ok(mapping);
    }

    /// <summary>Deletes a mapping visible to the key (mappings granting platform administration excepted).</summary>
    [HttpDelete("mappings/{id:guid}")]
    [Authorize(AuthenticationSchemes = AutomationApiKeyDefaults.Scheme, Policy = AuthorizationPolicies.AutomationSecurityGroupsWrite)]
    public async Task<IActionResult> DeleteMapping(Guid id, CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var mapping = await Visible(db).FirstOrDefaultAsync(m => m.Id == id, cancellationToken);
        if (mapping == null) return NotFound();
        if (HeimdallRoles.PlatformAdministration.Contains(mapping.MappedRole))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                "Mappings that grant platform administration cannot be deleted by automation."));
        }
        db.SecurityGroupMappings.Remove(mapping);
        db.AuditLogs.Add(SecurityGroupMappingRules.Audit(AuditAction("DELETE"), mapping, ActorId, KeyName));
        await db.SaveChangesAsync(cancellationToken);
        DynamicSecurityGroupClaimsTransformer.InvalidateCache(_memoryCache);
        _logger.LogInformation("Automation key {KeyId} deleted security group mapping {Id}", KeyId, id);
        return NoContent();
    }

    /// <summary>Pre-flight: which roles and organizations the given directory groups resolve to (mappings visible to the key).</summary>
    [HttpPost("evaluate")]
    [Authorize(AuthenticationSchemes = AutomationApiKeyDefaults.Scheme, Policy = AuthorizationPolicies.AutomationSecurityGroupsEvaluate)]
    public async Task<ActionResult<SecurityGroupMappingEvaluation>> Evaluate([FromBody] TestEvaluateRequest request, CancellationToken cancellationToken)
    {
        if (request.GroupIdentifiers == null || request.GroupIdentifiers.Count == 0)
        {
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "groupIdentifiers must be a non-empty array."));
        }
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var mappings = await Visible(db).AsNoTracking().Where(m => m.IsEnabled).ToListAsync(cancellationToken);
        return Ok(SecurityGroupMappingEvaluator.Evaluate(mappings, request.GroupIdentifiers));
    }
}

/// <summary>Response of <c>GET api/v1/automation/security-groups/mappings</c>.</summary>
public sealed class AutomationMappingListDto
{
    public int Count { get; init; }
    /// <summary>Id of the key that made the call.</summary>
    public string KeyId { get; init; } = string.Empty;
    public IReadOnlyList<SecurityGroupMapping> Data { get; init; } = Array.Empty<SecurityGroupMapping>();
}

/// <summary>Response of <c>POST api/v1/automation/security-groups/mappings</c>.</summary>
public sealed class AutomationMappingWriteResultDto
{
    /// <summary>True when a new mapping was created, false when an existing one was updated.</summary>
    public bool Created { get; init; }
    public string KeyId { get; init; } = string.Empty;
    public SecurityGroupMapping Mapping { get; init; } = new();
}
