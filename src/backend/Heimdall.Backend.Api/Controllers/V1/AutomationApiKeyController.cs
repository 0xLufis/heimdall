using Heimdall.Backend.Api.Security.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Claims;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Security;
using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// Outside IT automation API keys (<c>automation_api_keys</c>). IT administrators manage the keys of
/// their active organization; platform administrators manage every key and may create keys bound to
/// no organization. The raw key is returned once, on creation.
/// </summary>
[ApiController]
[Route("api/v1/automation-api-keys")]
[Authorize(Policy = AuthorizationPolicies.ItAdministration)]
[PlatformModule(PlatformModuleId.Core)]
public class AutomationApiKeyController : ControllerBase
{
    /// <summary>Longest lifetime a key can be created with.</summary>
    public const int MaxLifetimeDays = 3650;

    private readonly IAutomationApiKeyService _keys;
    private readonly IAuthorizationService _authorization;
    private readonly ILogger<AutomationApiKeyController> _logger;
    private readonly TimeProvider _clock;

    public AutomationApiKeyController(
        IAutomationApiKeyService keys,
        IAuthorizationService authorization,
        ILogger<AutomationApiKeyController> logger,
        TimeProvider? clock = null)
    {
        _keys = keys;
        _authorization = authorization;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    private string CallerId => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.Identity?.Name ?? "unknown";

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<AutomationApiKeyDto>>> List(CancellationToken cancellationToken)
    {
        var scope = await TenantScopeMiddleware.ResolveScopeAsync(User, _authorization);
        var now = _clock.GetUtcNow();
        var keys = await _keys.ListAsync(scope, cancellationToken);
        return Ok(keys.Select(k => AutomationApiKeyDto.From(k, now)).ToList());
    }

    [HttpPost]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<ActionResult<CreatedAutomationApiKeyDto>> Create([FromBody] CreateAutomationApiKeyDto dto, CancellationToken cancellationToken)
    {
        var scope = await TenantScopeMiddleware.ResolveScopeAsync(User, _authorization);
        string? organizationId;
        if (scope == null)
        {
            organizationId = string.IsNullOrWhiteSpace(dto.OrganizationId) ? null : dto.OrganizationId.Trim();
        }
        else if (scope == TenantScopeMiddleware.NoOrganizationSentinel)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                "Select an active organization before creating an automation API key."));
        }
        else if (!string.IsNullOrWhiteSpace(dto.OrganizationId) && dto.OrganizationId != scope)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                "Automation API keys can only be created for your active organization."));
        }
        else
        {
            organizationId = scope;
        }

        if (dto.ExpiresInDays is { } days && (days < 1 || days > MaxLifetimeDays))
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, $"expiresInDays must be between 1 and {MaxLifetimeDays}."));
        }

        var now = _clock.GetUtcNow();
        CreatedAutomationApiKey created;
        try
        {
            created = await _keys.CreateAsync(new AutomationApiKeyCreateRequest(
                dto.Name, dto.Description, dto.SystemType, dto.Scopes, organizationId,
                dto.ExpiresInDays is { } d ? now.AddDays(d) : null, CallerId), cancellationToken);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, ex.Message));
        }

        _logger.LogInformation("Automation API key {KeyId} ({Name}) created by {User} for organization {Organization} with scopes {Scopes}",
            created.Key.Id, created.Key.Name, CallerId, created.Key.OrganizationId ?? "(all)", created.Key.Scopes);
        return StatusCode(StatusCodes.Status201Created, new CreatedAutomationApiKeyDto
        {
            ApiKey = AutomationApiKeyDto.From(created.Key, now),
            RawKey = created.RawKey
        });
    }

    /// <summary>Revokes the key (it stays listed with <c>revokedAt</c>); 404 outside the caller's organization.</summary>
    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Revoke(Guid id, CancellationToken cancellationToken)
    {
        var scope = await TenantScopeMiddleware.ResolveScopeAsync(User, _authorization);
        if (!await _keys.RevokeAsync(id, CallerId, scope, cancellationToken)) return NotFound();
        _logger.LogInformation("Automation API key {KeyId} revoked by {User}", id, CallerId);
        return NoContent();
    }

    /// <summary>Checks a raw key (and optionally a scope) without calling an automation endpoint.</summary>
    [HttpPost("verify")]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<ActionResult<AutomationApiKeyVerificationDto>> Verify([FromBody] VerifyAutomationApiKeyDto dto, CancellationToken cancellationToken)
    {
        var key = await _keys.ValidateAsync(dto.RawKey ?? string.Empty, cancellationToken);
        var scope = await TenantScopeMiddleware.ResolveScopeAsync(User, _authorization);
        if (key == null || (scope != null && key.OrganizationId != scope))
        {
            return Ok(new AutomationApiKeyVerificationDto { Valid = false, Message = "The key is unknown, revoked or expired." });
        }
        if (!string.IsNullOrWhiteSpace(dto.RequiredScope)
            && !AutomationApiKeyService.ParseScopes(key.Scopes).Contains(dto.RequiredScope.Trim().ToLowerInvariant()))
        {
            return Ok(new AutomationApiKeyVerificationDto
            {
                Valid = false,
                Message = $"The key lacks the scope '{dto.RequiredScope}'.",
                Key = AutomationApiKeyDto.From(key, _clock.GetUtcNow())
            });
        }
        return Ok(new AutomationApiKeyVerificationDto
        {
            Valid = true,
            Message = "The key is active.",
            Key = AutomationApiKeyDto.From(key, _clock.GetUtcNow())
        });
    }
}
