using Microsoft.AspNetCore.Authorization;
using Heimdall.Backend.Api.Dtos;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Contracts.Errors;
using Heimdall.Infrastructure.Security;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

[ApiController]
[Route("api/v1/[controller]")]
[Authorize(Policy = "SystemAdministration")]
[PlatformModule(PlatformModuleId.Core)]
public partial class SystemSettingsController : ControllerBase
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ILogger<SystemSettingsController> _logger;
    private readonly Microsoft.Extensions.Caching.Memory.IMemoryCache? _memoryCache;
    private readonly Heimdall.Contracts.Configuration.BackendFeatureFlags _featureFlags;
    private readonly ICommandSigner? _commandSigner;

    public SystemSettingsController(
        IDbContextFactory<AppDbContext> dbContextFactory,
        ILogger<SystemSettingsController> logger,
        Microsoft.Extensions.Caching.Memory.IMemoryCache? memoryCache = null,
        Heimdall.Contracts.Configuration.BackendFeatureFlags? featureFlags = null,
        ICommandSigner? commandSigner = null)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger;
        _memoryCache = memoryCache;
        _commandSigner = commandSigner;
        _featureFlags = featureFlags ?? new Heimdall.Contracts.Configuration.BackendFeatureFlags { EnableDevFeatures = true, EnableDebugFeatures = true };
    }

    [HttpGet]
    public async Task<IActionResult> GetAll()
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var settings = await db.SystemSettings.ToListAsync();
        return Ok(settings);
    }

    [HttpGet("{category}")]
    public async Task<IActionResult> GetByCategory(string category)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var setting = await db.SystemSettings
            .FirstOrDefaultAsync(s => s.Category.ToLower() == category.ToLower() || s.Key.ToLower() == category.ToLower());

        if (setting == null)
        {
            return Ok(new { Key = category, Category = category, ValueJson = "{}" });
        }
        return Ok(setting);
    }

    [HttpPut("{category}")]
    public async Task<IActionResult> UpdateCategory(string category, [FromBody] UpdateSettingDto dto)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var setting = await db.SystemSettings
            .FirstOrDefaultAsync(s => s.Category.ToLower() == category.ToLower() || s.Key.ToLower() == category.ToLower());

        if (setting == null)
        {
            setting = new SystemSetting
            {
                Key = category,
                Category = category,
                ValueJson = dto.ValueJson,
                UpdatedBy = User?.Identity?.Name ?? "system",
                UpdatedAt = DateTimeOffset.UtcNow
            };
            db.SystemSettings.Add(setting);
        }
        else
        {
            setting.ValueJson = dto.ValueJson;
            setting.UpdatedBy = User?.Identity?.Name ?? "system";
            setting.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync();
        if (_memoryCache != null)
        {
            Heimdall.Backend.Api.Security.DynamicSecurityGroupClaimsTransformer.InvalidateCache(_memoryCache);
        }
        _logger.LogInformation("System setting {Category} updated by {User}", category, setting.UpdatedBy);
        return Ok(setting);
    }

    /// <summary>
    /// Queues SET_MASTER_POLICY, signed per agent by the backend (<see cref="ICommandSigner"/>), for the
    /// client PCs of one organization: <c>organizationId</c>, else the caller's active organization.
    /// Every organization's agents only with an explicit <c>allOrganizations: true</c>. Client PCs that
    /// never reported a machine identifier are skipped (the envelope cannot be bound to them).
    /// 503 when no signing key is available in this environment.
    /// </summary>
    [HttpPost("push-agent-master-policy")]
    public async Task<IActionResult> PushAgentMasterPolicy([FromBody] PushMasterPolicyDto dto)
    {
        if (_commandSigner == null || !_commandSigner.CanSign)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ApiError(ErrorCode.SignatureVerificationFailed,
                "Command signing is unavailable: HEIMDALL_MASTER_PRIVATE_KEY is not configured."));
        }

        var organizationId = string.IsNullOrWhiteSpace(dto.OrganizationId)
            ? User?.FindFirst(Heimdall.Backend.Api.Security.TenantScopeMiddleware.OrgClaimType)?.Value
            : dto.OrganizationId.Trim();
        if (!dto.AllOrganizations && string.IsNullOrWhiteSpace(organizationId))
        {
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField,
                "Choose the target: organizationId (or an active organization), or allOrganizations: true for every organization's agents."));
        }

        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var targets = await db.ClientPcs.AsNoTracking()
            .Where(p => dto.AllOrganizations || p.OrganizationId == organizationId)
            .Select(p => new { p.Id, p.MachineIdentifier, p.OrganizationId })
            .ToListAsync();

        string payload = dto.PolicyJson ?? "{}";
        var createdBy = Heimdall.Backend.Api.Services.AgentCommandSummaries.Actor(User);
        var now = DateTimeOffset.UtcNow;
        var commands = targets
            .Where(t => !string.IsNullOrWhiteSpace(t.MachineIdentifier))
            .Select(t => _commandSigner.Sign(new QueuedAgentCommand
            {
                ClientPcId = t.Id,
                OrganizationId = t.OrganizationId,
                Type = "SET_MASTER_POLICY",
                Payload = payload,
                CreatedBy = createdBy,
                CreatedAt = now
            }, t.MachineIdentifier))
            .ToList();
        var skipped = targets.Count - commands.Count;

        db.QueuedAgentCommands.AddRange(commands);
        await db.SaveChangesAsync();

        _logger.LogInformation("{User} dispatched SET_MASTER_POLICY to {Count} edge agents of {Scope} ({Skipped} without machine identifier skipped).",
            User?.Identity?.Name ?? "unknown", commands.Count, dto.AllOrganizations ? "every organization" : organizationId, skipped);
        return Ok(new
        {
            Message = $"Master policy queued for {commands.Count} edge nodes.",
            DispatchedCount = commands.Count,
            SkippedCount = skipped,
            OrganizationId = dto.AllOrganizations ? null : organizationId
        });
    }
}
