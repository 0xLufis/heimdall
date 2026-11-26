using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using System.Security.Claims;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

[ApiController]
[Route("api/v1/[controller]")]
[Authorize(Policy = AuthorizationPolicies.ItAdministration)]
[PlatformModule(PlatformModuleId.Core)]
public class SecurityGroupMappingController : ControllerBase
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly IMemoryCache _memoryCache;
    private readonly ILogger<SecurityGroupMappingController> _logger;
    private readonly IAuthorizationService? _authorization;

    /// <summary>
    /// <see cref="SecurityGroupMapping.SourceSystem"/> of mappings written through this (session) controller when
    /// the body names none: the value the web app's BFF used to send.
    /// </summary>
    public const string ManualSourceSystem = "Heimdall Web UI";

    public SecurityGroupMappingController(
        IDbContextFactory<AppDbContext> dbContextFactory,
        IMemoryCache memoryCache,
        ILogger<SecurityGroupMappingController> logger,
        IAuthorizationService? authorization = null)
    {
        _dbContextFactory = dbContextFactory;
        _memoryCache = memoryCache;
        _logger = logger;
        _authorization = authorization;
    }

    private string CallerId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.Identity?.Name ?? "unknown";

    /// <summary>
    /// The signed-in administrator as recorded in a mapping's <c>requestedBy</c> / <c>approvedBy</c>: the e-mail
    /// claim, else the display name or user id.
    /// </summary>
    private string CallerProvenance => User.FindFirstValue(ClaimTypes.Email) is { Length: > 0 } email ? email : User.DisplayNameOrId() ?? CallerId;

    private async Task<bool> IsPlatformAdminAsync() =>
        _authorization != null
            ? (await _authorization.AuthorizeAsync(User, AuthorizationPolicies.SystemAdministration)).Succeeded
            : HeimdallRoles.PlatformAdministration.Any(User.IsInRole);

    /// <summary>
    /// The caller's tenant scope: null for platform administrators, otherwise the active organization
    /// (or <see cref="TenantScopeMiddleware.NoOrganizationSentinel"/>). A mapping's organization becomes the
    /// <c>OrgId</c> of everyone in the group, so tenant IT administrators read and write only their own.
    /// </summary>
    private async Task<string?> CallerScopeAsync()
    {
        if (_authorization != null) return await TenantScopeMiddleware.ResolveScopeAsync(User, _authorization);
        if (HeimdallRoles.PlantWideAccess.Any(User.IsInRole)) return null;
        var organizationId = User.FindFirstValue(TenantScopeMiddleware.OrgClaimType);
        return string.IsNullOrWhiteSpace(organizationId) ? TenantScopeMiddleware.NoOrganizationSentinel : organizationId;
    }

    private static IQueryable<SecurityGroupMapping> Visible(AppDbContext db, string? scope) =>
        scope == null ? db.SecurityGroupMappings : db.SecurityGroupMappings.Where(m => m.OrganizationId == scope);

    /// <summary>Null when the caller may write a mapping for <paramref name="requestedOrganizationId"/>, otherwise the refusal.</summary>
    private ObjectResult? RefuseForeignOrganization(string? scope, string? requestedOrganizationId)
    {
        if (scope == null) return null;
        if (scope == TenantScopeMiddleware.NoOrganizationSentinel)
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied, "Select an active organization to manage its group mappings."));
        if (requestedOrganizationId != null && requestedOrganizationId != scope)
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied, "Mappings can only be written for your own organization."));
        return null;
    }

    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var list = await Visible(db, await CallerScopeAsync())
            .OrderByDescending(m => m.CreatedAt)
            .ToListAsync();
        return Ok(list);
    }

    /// <summary>
    /// Creates a mapping. Roles granting platform administration need a platform administrator. The caller is
    /// recorded as requester and approver (body values are ignored: the audit trail names the signed-in
    /// administrator); <c>sourceSystem</c> defaults to <see cref="ManualSourceSystem"/>.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] SecurityGroupMappingWriteDto dto)
    {
        var scope = await CallerScopeAsync();
        if (RefuseForeignOrganization(scope, SecurityGroupMappingWriteDto.Optional(dto.OrganizationId)) is { } refused) return refused;
        var mapping = new SecurityGroupMapping();
        dto.ApplyTo(mapping);
        mapping.OrganizationId = scope ?? mapping.OrganizationId;
        mapping.SourceSystem ??= ManualSourceSystem;
        mapping.RequestedBy = mapping.ApprovedBy = CallerProvenance;
        var error = SecurityGroupMappingRules.Validate(mapping, await IsPlatformAdminAsync());
        if (error != null) return BadRequest(new ApiError(ErrorCode.InvalidInput, error));

        mapping.Id = Guid.NewGuid();
        mapping.CreatedAt = mapping.UpdatedAt = DateTimeOffset.UtcNow;

        await using var db = await _dbContextFactory.CreateDbContextAsync();
        if (scope != null && await SecurityGroupMappingRules.RefuseUnownedGroupAsync(db, scope, mapping.IdentityProvider, mapping.GroupIdentifier, null) is { } unowned)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied, unowned));
        }
        db.SecurityGroupMappings.Add(mapping);
        db.AuditLogs.Add(SecurityGroupMappingRules.Audit("CREATE", mapping, CallerId, User.Identity?.Name));
        await db.SaveChangesAsync();

        DynamicSecurityGroupClaimsTransformer.InvalidateCache(_memoryCache);
        _logger.LogInformation("Created security group mapping: {Group} -> {Role}", mapping.GroupIdentifier, mapping.MappedRole);

        return CreatedAtAction(nameof(GetAll), new { id = mapping.Id }, mapping);
    }

    /// <summary>
    /// Replaces a mapping's fields (same rules as <see cref="Create"/>). The stored requester is kept and the
    /// caller becomes the approver (body values are ignored); a blank <c>sourceSystem</c> keeps the stored one.
    /// </summary>
    [HttpPut("{id}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] SecurityGroupMappingWriteDto dto)
    {
        var scope = await CallerScopeAsync();
        if (RefuseForeignOrganization(scope, SecurityGroupMappingWriteDto.Optional(dto.OrganizationId)) is { } refused) return refused;
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var existing = await Visible(db, scope).FirstOrDefaultAsync(m => m.Id == id);
        if (existing == null) return NotFound();

        var before = SecurityGroupMappingRules.Snapshot(existing);
        var (requestedBy, sourceSystem) = (existing.RequestedBy, existing.SourceSystem);
        var (storedGroup, storedProvider) = (existing.GroupIdentifier, existing.IdentityProvider);
        var mayGrantPlatformAdministration = await IsPlatformAdminAsync();
        if (!mayGrantPlatformAdministration && SecurityGroupMappingRules.PlatformOnlyRoles.Contains(existing.MappedRole))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                "Only platform administrators can change a mapping that grants an administrative role."));
        }
        dto.ApplyTo(existing);
        existing.OrganizationId = scope ?? existing.OrganizationId;
        existing.SourceSystem ??= sourceSystem ?? ManualSourceSystem;
        existing.RequestedBy = requestedBy;
        existing.ApprovedBy = CallerProvenance;
        var error = SecurityGroupMappingRules.Validate(existing, mayGrantPlatformAdministration);
        if (error != null) return BadRequest(new ApiError(ErrorCode.InvalidInput, error));
        // Moving a mapping to another group is introducing that group (security review r10 A3-7).
        if (scope != null
            && (!string.Equals(storedGroup.Trim(), existing.GroupIdentifier.Trim(), StringComparison.OrdinalIgnoreCase)
                || !string.Equals(storedProvider.Trim(), existing.IdentityProvider.Trim(), StringComparison.OrdinalIgnoreCase))
            && await SecurityGroupMappingRules.RefuseUnownedGroupAsync(db, scope, existing.IdentityProvider, existing.GroupIdentifier, existing.Id) is { } unowned)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied, unowned));
        }
        existing.UpdatedAt = DateTimeOffset.UtcNow;

        db.AuditLogs.Add(SecurityGroupMappingRules.Audit("UPDATE", existing, CallerId, User.Identity?.Name, before));
        await db.SaveChangesAsync();
        DynamicSecurityGroupClaimsTransformer.InvalidateCache(_memoryCache);
        _logger.LogInformation("Updated security group mapping {Id}", id);

        return Ok(existing);
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> Delete(Guid id)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var existing = await Visible(db, await CallerScopeAsync()).FirstOrDefaultAsync(m => m.Id == id);
        if (existing == null) return NotFound();
        if (SecurityGroupMappingRules.PlatformOnlyRoles.Contains(existing.MappedRole) && !await IsPlatformAdminAsync())
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                "Only platform administrators can delete a mapping that grants an administrative role."));
        }

        db.SecurityGroupMappings.Remove(existing);
        db.AuditLogs.Add(SecurityGroupMappingRules.Audit("DELETE", existing, CallerId, User.Identity?.Name));
        await db.SaveChangesAsync();

        DynamicSecurityGroupClaimsTransformer.InvalidateCache(_memoryCache);
        _logger.LogInformation("Deleted security group mapping {Id}", id);

        return NoContent();
    }

    [HttpPost("test-evaluate")]
    public async Task<IActionResult> TestEvaluate([FromBody] TestEvaluateRequest request)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var activeMappings = await Visible(db, await CallerScopeAsync()).AsNoTracking()
            .Where(m => m.IsEnabled)
            .ToListAsync();

        var evaluation = SecurityGroupMappingEvaluator.Evaluate(activeMappings, request.GroupIdentifiers ?? new List<string>());
        return Ok(new
        {
            evaluation.InputCount,
            MatchedCount = evaluation.MatchedMappings.Count,
            evaluation.MatchedMappings,
            evaluation.ResolvedRoles,
            evaluation.ResolvedOrganizationId
        });
    }
}

