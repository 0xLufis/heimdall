using System.Security.Claims;
using App.Backend.Api.Security;
using App.Contracts.Security;
using App.Shared.Data;
using App.Shared.Entities;
using App.Shared.Errors;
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
