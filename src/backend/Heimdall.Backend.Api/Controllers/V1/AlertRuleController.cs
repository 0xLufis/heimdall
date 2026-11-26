using System.Security.Claims;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services.Alerts;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// Alert rules (<c>alert_rules</c>) and raised alerts (<c>alert_events</c>). Rules belong to the
/// caller's active organization; platform administrators may create rules for another organization
/// or for every organization (empty <c>organizationId</c>). Reads are tenant-filtered.
/// </summary>
[ApiController]
[Authorize]
[PlatformModule(PlatformModuleId.Core)]
public class AlertRuleController : ControllerBase
{
    /// <summary>Longest page of raised alerts.</summary>
    public const int MaxAlertPage = 500;

    private readonly AppDbContext _db;
    private readonly IAlertRuleCache _cache;
    private readonly IAuthorizationService _authorization;

    public AlertRuleController(AppDbContext db, IAlertRuleCache cache, IAuthorizationService authorization)
    {
        _db = db;
        _cache = cache;
        _authorization = authorization;
    }

    private string CallerId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.Identity?.Name ?? "unknown";

    [HttpGet("api/v1/alert-rules")]
    public async Task<ActionResult<List<AlertRule>>> List(CancellationToken cancellationToken) =>
        Ok(await _db.AlertRules.AsNoTracking().OrderBy(r => r.Name).ToListAsync(cancellationToken));

    [HttpGet("api/v1/alert-rules/{id:guid}")]
    public async Task<ActionResult<AlertRule>> Get(Guid id, CancellationToken cancellationToken)
    {
        var rule = await _db.AlertRules.AsNoTracking().FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
        return rule == null ? NotFound() : Ok(rule);
    }

    [HttpPost("api/v1/alert-rules")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<ActionResult<AlertRule>> Create([FromBody] AlertRuleWriteDto dto, CancellationToken cancellationToken)
    {
        var (organizationId, error) = await ResolveOrganizationAsync(dto.OrganizationId, current: null);
        if (error != null) return error;
        var rule = new AlertRule { Id = Guid.NewGuid(), CreatedBy = CallerId, CreatedAt = DateTimeOffset.UtcNow };
        dto.ApplyTo(rule);
        rule.OrganizationId = organizationId;
        rule.UpdatedAt = rule.CreatedAt;
        var invalid = await ValidateAsync(rule, cancellationToken);
        if (invalid != null) return invalid;

        _db.AlertRules.Add(rule);
        await _db.SaveChangesAsync(cancellationToken);
        _cache.Invalidate();
        return CreatedAtAction(nameof(Get), new { id = rule.Id }, rule);
    }

    [HttpPut("api/v1/alert-rules/{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<ActionResult<AlertRule>> Update(Guid id, [FromBody] AlertRuleWriteDto dto, CancellationToken cancellationToken)
    {
        var rule = await _db.AlertRules.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (rule == null) return NotFound();
        if (!await CanWriteAsync(rule)) return Forbidden("Only platform administrators may change rules that apply to every organization.");
        var (organizationId, error) = await ResolveOrganizationAsync(dto.OrganizationId, current: rule.OrganizationId);
        if (error != null) return error;

        dto.ApplyTo(rule);
        rule.OrganizationId = organizationId;
        rule.UpdatedAt = DateTimeOffset.UtcNow;
        var invalid = await ValidateAsync(rule, cancellationToken);
        if (invalid != null) return invalid;

        await _db.SaveChangesAsync(cancellationToken);
        _cache.Invalidate();
        return Ok(rule);
    }

    [HttpDelete("api/v1/alert-rules/{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var rule = await _db.AlertRules.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (rule == null) return NotFound();
        if (!await CanWriteAsync(rule)) return Forbidden("Only platform administrators may delete rules that apply to every organization.");
        _db.AlertRules.Remove(rule);
        await _db.SaveChangesAsync(cancellationToken);
        _cache.Invalidate();
        return NoContent();
    }

    /// <summary>
    /// Raised alerts, newest first; optionally one station, one rule (<c>ruleId</c>), since a time, or
    /// unacknowledged only. Every filter applies before <c>limit</c>, so a rule's page is that rule's
    /// newest alerts rather than its share of the newest alerts of all rules.
    /// </summary>
    [HttpGet("api/v1/alerts")]
    public async Task<ActionResult<List<AlertEvent>>> ListAlerts(
        [FromQuery] Guid? machineId, [FromQuery] DateTimeOffset? since, [FromQuery] bool unacknowledged = false,
        [FromQuery] int limit = 100, [FromQuery] Guid? ruleId = null, CancellationToken cancellationToken = default)
    {
        var query = _db.AlertEvents.AsNoTracking();
        if (ruleId.HasValue) query = query.Where(a => a.RuleId == ruleId.Value);
        if (machineId.HasValue) query = query.Where(a => a.MachineId == machineId.Value);
        if (since.HasValue) query = query.Where(a => a.TriggeredAt >= since.Value);
        if (unacknowledged) query = query.Where(a => a.AcknowledgedAt == null);
        return Ok(await query.OrderByDescending(a => a.TriggeredAt).Take(Math.Clamp(limit, 1, MaxAlertPage)).ToListAsync(cancellationToken));
    }

    [HttpPost("api/v1/alerts/{id:guid}/acknowledge")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<AlertEvent>> Acknowledge(Guid id, CancellationToken cancellationToken)
    {
        var alert = await _db.AlertEvents.FirstOrDefaultAsync(a => a.Id == id, cancellationToken);
        if (alert == null) return NotFound();
        // An alert of a shared (organisation-less) station is read by every organisation but acknowledged only in the
        // platform scope: a tenant must not silence it for everyone (security review r9 D-6; 403).
        Heimdall.Shared.Data.TenantWriteScope.EnsureMayChange(_db, alert.OrganizationId);
        if (alert.AcknowledgedAt == null)
        {
            alert.AcknowledgedAt = DateTimeOffset.UtcNow;
            alert.AcknowledgedBy = User.Identity?.Name ?? CallerId;
            await _db.SaveChangesAsync(cancellationToken);
        }
        return Ok(alert);
    }

    private async Task<bool> IsPlatformAdminAsync() =>
        (await _authorization.AuthorizeAsync(User, AuthorizationPolicies.PlantWideAccess)).Succeeded;

    /// <summary>Global rules (no organization) are platform-managed; tenant rules are visible only to their tenant anyway.</summary>
    private async Task<bool> CanWriteAsync(AlertRule rule) => rule.OrganizationId != null || await IsPlatformAdminAsync();

    private async Task<(string? OrganizationId, ActionResult? Error)> ResolveOrganizationAsync(string? requested, string? current)
    {
        if (await IsPlatformAdminAsync())
        {
            // Create: the posted organization, empty for every organization, none posted = the active one.
            if (requested == null) return (current ?? User.FindFirstValue(TenantScopeMiddleware.OrgClaimType), null);
            return (string.IsNullOrWhiteSpace(requested) ? null : requested.Trim(), null);
        }
        var active = User.FindFirstValue(TenantScopeMiddleware.OrgClaimType);
        if (string.IsNullOrWhiteSpace(active))
        {
            return (null, Forbidden("Select an active organization before managing alert rules."));
        }
        // Members keep rules in their organization; a posted other organization is ignored.
        return (current ?? active, null);
    }

    private async Task<ActionResult?> ValidateAsync(AlertRule rule, CancellationToken cancellationToken)
    {
        var problem = AlertRuleLogic.Validate(rule);
        if (problem != null) return BadRequest(new ApiError(ErrorCode.InvalidInput, problem));
        // The station must be visible to the caller (tenant-filtered machines).
        if (rule.MachineId is { } machineId && !await _db.Machines.AnyAsync(m => m.Id == machineId, cancellationToken))
        {
            return BadRequest(new ApiError(ErrorCode.MachineNotFound, $"Machine {machineId} was not found."));
        }
        return null;
    }

    private ObjectResult Forbidden(string message) => StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied, message));
}
