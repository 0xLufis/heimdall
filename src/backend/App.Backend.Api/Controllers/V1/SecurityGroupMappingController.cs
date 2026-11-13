using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using App.Shared.Data;
using App.Shared.Entities;
using System.Security.Claims;
using App.Backend.Api.Dtos;
using App.Backend.Api.Security;
using App.Contracts.Security;
using App.Shared.Errors;

namespace App.Backend.Api.Controllers.V1;

[ApiController]
[Route("api/v1/[controller]")]
[Authorize(Policy = AuthorizationPolicies.ItAdministration)]
public class SecurityGroupMappingController : ControllerBase
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly IMemoryCache _memoryCache;
    private readonly ILogger<SecurityGroupMappingController> _logger;
    private readonly IAuthorizationService? _authorization;

    /// <summary><see cref="SecurityGroupMapping.SourceSystem"/> of mappings created in the Heimdall UI.</summary>
    public const string ManualSourceSystem = "Heimdall";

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

    private async Task<bool> IsPlatformAdminAsync() =>
        _authorization != null
            ? (await _authorization.AuthorizeAsync(User, AuthorizationPolicies.SystemAdministration)).Succeeded
            : HeimdallRoles.PlatformAdministration.Any(User.IsInRole);

    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var list = await db.SecurityGroupMappings
            .OrderByDescending(m => m.CreatedAt)
            .ToListAsync();
        return Ok(list);
    }

    /// <summary>Creates a mapping. Roles granting platform administration need a platform administrator.</summary>
    [HttpPost]
    public async Task<IActionResult> Create([FromBody] SecurityGroupMappingWriteDto dto)
    {
        var mapping = new SecurityGroupMapping();
        dto.ApplyTo(mapping);
        mapping.SourceSystem ??= ManualSourceSystem;
        var error = SecurityGroupMappingRules.Validate(mapping, await IsPlatformAdminAsync());
        if (error != null) return BadRequest(new ApiError(ErrorCode.InvalidInput, error));

        mapping.Id = Guid.NewGuid();
        mapping.CreatedAt = mapping.UpdatedAt = DateTimeOffset.UtcNow;

        await using var db = await _dbContextFactory.CreateDbContextAsync();
        db.SecurityGroupMappings.Add(mapping);
        db.AuditLogs.Add(SecurityGroupMappingRules.Audit("CREATE", mapping, CallerId, User.Identity?.Name));
        await db.SaveChangesAsync();

        DynamicSecurityGroupClaimsTransformer.InvalidateCache(_memoryCache);
        _logger.LogInformation("Created security group mapping: {Group} -> {Role}", mapping.GroupIdentifier, mapping.MappedRole);

        return CreatedAtAction(nameof(GetAll), new { id = mapping.Id }, mapping);
    }

    /// <summary>Replaces a mapping's fields (same rules as <see cref="Create"/>).</summary>
    [HttpPut("{id}")]
    public async Task<IActionResult> Update(Guid id, [FromBody] SecurityGroupMappingWriteDto dto)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var existing = await db.SecurityGroupMappings.FindAsync(id);
        if (existing == null) return NotFound();

        var before = SecurityGroupMappingRules.Snapshot(existing);
        var mayGrantPlatformAdministration = await IsPlatformAdminAsync();
        if (!mayGrantPlatformAdministration && HeimdallRoles.PlatformAdministration.Contains(existing.MappedRole))
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                "Only platform administrators can change a mapping that grants platform administration."));
        }
        dto.ApplyTo(existing);
        existing.SourceSystem ??= ManualSourceSystem;
        var error = SecurityGroupMappingRules.Validate(existing, mayGrantPlatformAdministration);
        if (error != null) return BadRequest(new ApiError(ErrorCode.InvalidInput, error));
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
        var existing = await db.SecurityGroupMappings.FindAsync(id);
        if (existing == null) return NotFound();
        if (HeimdallRoles.PlatformAdministration.Contains(existing.MappedRole) && !await IsPlatformAdminAsync())
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                "Only platform administrators can delete a mapping that grants platform administration."));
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
        var activeMappings = await db.SecurityGroupMappings.AsNoTracking()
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

public class TestEvaluateRequest
{
    public List<string> GroupIdentifiers { get; set; } = new();
}
