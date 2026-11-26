using System.Security.Claims;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// Security group mappings for outside IT systems, authenticated by an automation API key
/// (<see cref="AutomationApiKeyDefaults.Scheme"/>; session cookies are not accepted). A key bound to
/// an organization sees and changes only that organization's mappings.
/// </summary>
[ApiController]
[Route("api/v1/automation/security-groups")]
[PlatformModule(PlatformModuleId.Core)]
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
        var error = SecurityGroupMappingRules.Validate(candidate, mayGrantPlatformAdministration: false, mayGrantAdministration: KeyOrganizationId == null);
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
            // An organisation's key manages the groups its organisation already maps (security review r10 A3-7).
            if (keyOrganizationId != null
                && await SecurityGroupMappingRules.RefuseUnownedGroupAsync(db, keyOrganizationId, candidate.IdentityProvider, candidate.GroupIdentifier, null, cancellationToken) is { } unowned)
            {
                return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied, unowned));
            }
            mapping = candidate;
            mapping.Id = Guid.NewGuid();
            mapping.CreatedAt = mapping.UpdatedAt = now;
            db.SecurityGroupMappings.Add(mapping);
            db.AuditLogs.Add(SecurityGroupMappingRules.Audit(AuditAction("CREATE"), mapping, ActorId, KeyName));
        }
        else
        {
            if (BeyondKey(existing.MappedRole))
            {
                return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                    "Mappings that grant this role cannot be changed by this automation key."));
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
        if (BeyondKey(mapping.MappedRole))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                "Mappings that grant this role cannot be changed by this automation key."));
        }

        var before = SecurityGroupMappingRules.Snapshot(mapping);
        if (dto.DisplayName != null) mapping.DisplayName = dto.DisplayName.Trim();
        if (dto.MappedRole != null) mapping.MappedRole = dto.MappedRole.Trim();
        if (dto.IsEnabled is { } enabled) mapping.IsEnabled = enabled;
        if ((dto.SourceTicketId ?? dto.TicketId) is { } ticket) mapping.SourceTicketId = SecurityGroupMappingWriteDto.Optional(ticket);
        if (dto.RequestedBy != null) mapping.RequestedBy = SecurityGroupMappingWriteDto.Optional(dto.RequestedBy);
        if (dto.ApprovedBy != null) mapping.ApprovedBy = SecurityGroupMappingWriteDto.Optional(dto.ApprovedBy);
        if (dto.Reason != null) mapping.Reason = SecurityGroupMappingWriteDto.Optional(dto.Reason);
        var error = SecurityGroupMappingRules.Validate(mapping, mayGrantPlatformAdministration: false, mayGrantAdministration: KeyOrganizationId == null);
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
        if (BeyondKey(mapping.MappedRole))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                "Mappings that grant this role cannot be deleted by this automation key."));
        }
        db.SecurityGroupMappings.Remove(mapping);
        db.AuditLogs.Add(SecurityGroupMappingRules.Audit(AuditAction("DELETE"), mapping, ActorId, KeyName));
        await db.SaveChangesAsync(cancellationToken);
        DynamicSecurityGroupClaimsTransformer.InvalidateCache(_memoryCache);
        _logger.LogInformation("Automation key {KeyId} deleted security group mapping {Id}", KeyId, id);
        return NoContent();
    }

    /// <summary>
    /// Membership sync from a directory / ticketing workflow: enrolls the user (by id or e-mail) as a <c>member</c> of
    /// every organization that an enabled mapping visible to the key assigns to one of the given groups. Additive:
    /// existing memberships and their roles stay, nothing is removed. Mappings granting platform administration and
    /// unknown organizations are skipped. Audited as <c>AUTOMATION_MEMBERSHIP_SYNC</c> with the ticket reference.
    /// </summary>
    [HttpPost("sync")]
    [Authorize(AuthenticationSchemes = AutomationApiKeyDefaults.Scheme, Policy = AuthorizationPolicies.AutomationSecurityGroupsWrite)]
    public async Task<ActionResult<AutomationMembershipSyncResponseDto>> SyncMemberships([FromBody] AutomationMembershipSyncRequest request, CancellationToken cancellationToken)
    {
        var userId = SecurityGroupMappingWriteDto.Optional(request?.UserId);
        var email = SecurityGroupMappingWriteDto.Optional(request?.Email);
        if (request == null || (userId == null && email == null) || request.GroupIdentifiers == null || request.GroupIdentifiers.Count == 0)
        {
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "userId (or email) and a non-empty groupIdentifiers array are required."));
        }
        if (request.GroupIdentifiers.Count > MaxSyncGroups)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, $"At most {MaxSyncGroups} group identifiers per sync."));
        }

        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var normalizedEmail = email?.ToLowerInvariant();
        var user = await db.AuthUsers.AsNoTracking()
            .Where(u => userId != null ? u.Id == userId : u.Email.ToLower() == normalizedEmail)
            .Select(u => new { u.Id, u.Email })
            .FirstOrDefaultAsync(cancellationToken);
        // An organisation's key enrols only accounts that belong to no organisation yet or already to its own (review
        // r9 C-10): it neither pulls another organisation's people in nor learns that they exist (the same 404).
        if (user != null && KeyOrganizationId is { } keyOrganization
            && await db.AuthMembers.AsNoTracking().AnyAsync(m => m.UserId == user.Id, cancellationToken)
            && !await db.AuthMembers.AsNoTracking().AnyAsync(m => m.UserId == user.Id && m.OrganizationId == keyOrganization, cancellationToken))
        {
            user = null;
        }
        if (user == null) return NotFound(new ApiError(ErrorCode.EntityNotFound, "No such user."));

        var mappings = await Visible(db).AsNoTracking().Where(m => m.IsEnabled).ToListAsync(cancellationToken);
        var evaluation = SecurityGroupMappingEvaluator.Evaluate(mappings, request.GroupIdentifiers);
        var skipped = new List<string>();
        var targets = new List<string>();
        foreach (var group in evaluation.MatchedMappings.Where(m => !string.IsNullOrEmpty(m.OrganizationId)).GroupBy(m => m.OrganizationId!))
        {
            if (group.Any(m => HeimdallRoles.PlantWideAccess.Contains(m.MappedRole))) skipped.Add($"{group.Key}: platform administration mapping");
            else targets.Add(group.Key);
        }

        var organizations = await db.AuthOrganizations.AsNoTracking().Where(o => targets.Contains(o.Id)).ToDictionaryAsync(o => o.Id, o => o.Name, cancellationToken);
        var memberships = await db.AuthMembers.AsNoTracking().Where(m => m.UserId == user.Id && targets.Contains(m.OrganizationId))
            .ToDictionaryAsync(m => m.OrganizationId, m => m.Role, cancellationToken);
        var enrolled = new List<AutomationEnrolledOrganizationDto>();
        foreach (var organizationId in targets)
        {
            if (!organizations.TryGetValue(organizationId, out var name))
            {
                skipped.Add($"{organizationId}: unknown organization");
                continue;
            }
            if (memberships.TryGetValue(organizationId, out var role))
            {
                enrolled.Add(new AutomationEnrolledOrganizationDto(organizationId, name, role, false));
                continue;
            }
            db.AuthMembers.Add(new AuthMember { Id = Guid.NewGuid().ToString("N"), OrganizationId = organizationId, UserId = user.Id, Role = MemberRole });
            enrolled.Add(new AutomationEnrolledOrganizationDto(organizationId, name, MemberRole, true));
        }

        var result = new AutomationMembershipSyncResultDto
        {
            UserId = user.Id,
            MatchedGroups = evaluation.MatchedMappings.Select(m => m.GroupIdentifier).Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            EnrolledOrganizations = enrolled,
            Skipped = skipped
        };
        var ticket = SecurityGroupMappingWriteDto.Optional(request.TicketId);
        db.AuditLogs.Add(new AuditLog
        {
            UserId = ActorId,
            UserName = KeyName,
            Action = AuditAction("MEMBERSHIP_SYNC"),
            EntityType = "AuthMember",
            EntityId = user.Id,
            NewValuesJson = System.Text.Json.JsonSerializer.Serialize(new { result.MatchedGroups, Enrolled = enrolled.Where(e => e.IsNew).Select(e => e.OrganizationId), Skipped = skipped, Ticket = ticket }),
            OrganizationId = KeyOrganizationId,
            Timestamp = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("Automation key {KeyId} synced memberships of user {UserId}: {New} new of {Total} (ticket {Ticket})",
            KeyId, user.Id, enrolled.Count(e => e.IsNew), enrolled.Count, ticket ?? "-");

        return Ok(new AutomationMembershipSyncResponseDto
        {
            Message = $"Synchronized {enrolled.Count} organization(s) for user '{user.Id}'.",
            SyncResult = result,
            TicketReference = ticket,
            KeyId = KeyId
        });
    }

    /// <summary>
    /// Whether a mapping of <paramref name="role"/> is out of this key's reach: platform administration for every key,
    /// IT and engineering administration for an organisation's key (<see cref="SecurityGroupMappingRules.PlatformOnlyRoles"/>).
    /// </summary>
    private bool BeyondKey(string? role) => role != null && (HeimdallRoles.PlantWideAccess.Contains(role)
        || (KeyOrganizationId != null && SecurityGroupMappingRules.PlatformOnlyRoles.Contains(role)));

    /// <summary>Most group identifiers one sync may carry.</summary>
    public const int MaxSyncGroups = 500;

    /// <summary>Organization role of members enrolled by automation (never owner or admin).</summary>
    public const string MemberRole = "member";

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

