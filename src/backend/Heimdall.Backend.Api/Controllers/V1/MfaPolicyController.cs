using System.Security.Claims;
using System.Text.Json;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// The MFA policy (system setting <c>Auth.MfaPolicy</c>): platform administrators read, write and test it
/// (<c>SystemAdministration</c>); every signed-in user can ask what it means for themselves (<c>GET me</c>).
/// Split from <see cref="SystemSettingsController"/>, whose class-wide <c>SystemAdministration</c> policy cannot
/// be relaxed per action. The web app has no copy of the policy (the former BFF store was removed).
/// </summary>
[ApiController]
[PlatformModule(PlatformModuleId.Core)]
[Route("api/v1/systemsettings/mfa-policy")]
public class MfaPolicyController : ControllerBase
{
    /// <summary>Key of the system setting that holds the policy JSON.</summary>
    private const string MfaPolicySettingKey = "Auth.MfaPolicy";

    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ILogger<MfaPolicyController> _logger;

    public MfaPolicyController(IDbContextFactory<AppDbContext> dbContextFactory, ILogger<MfaPolicyController> logger)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger;
    }

    /// <summary>The stored policy, or the default when it was never saved.</summary>
    [HttpGet]
    [Authorize(Policy = AuthorizationPolicies.SystemAdministration)]
    public async Task<IActionResult> GetMfaPolicy()
        => Ok(await LoadPolicyAsync(HttpContext?.RequestAborted ?? CancellationToken.None));

    /// <summary>Stores the policy (replaces it).</summary>
    [HttpPut]
    [Authorize(Policy = AuthorizationPolicies.SystemAdministration)]
    public async Task<IActionResult> UpdateMfaPolicy([FromBody] MfaPolicyDto dto)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var setting = await db.SystemSettings
            .FirstOrDefaultAsync(s => s.Key == MfaPolicySettingKey);

        var json = JsonSerializer.Serialize(dto, new JsonSerializerOptions { WriteIndented = true });

        if (setting == null)
        {
            setting = new SystemSetting
            {
                Key = MfaPolicySettingKey,
                Category = "Auth",
                ValueJson = json,
                UpdatedBy = User?.Identity?.Name ?? "system",
                UpdatedAt = DateTimeOffset.UtcNow
            };
            db.SystemSettings.Add(setting);
        }
        else
        {
            setting.ValueJson = json;
            setting.UpdatedBy = User?.Identity?.Name ?? "system";
            setting.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync();
        _logger.LogInformation("MFA policy updated with {Count} rules by {User}", dto.Rules.Count, setting.UpdatedBy);
        return Ok(dto);
    }

    /// <summary>Evaluates a role / groups / last-MFA time against the stored policy (the System Settings sandbox).</summary>
    [HttpPost("evaluate")]
    [Authorize(Policy = AuthorizationPolicies.SystemAdministration)]
    public async Task<IActionResult> EvaluateMfa([FromBody] MfaEvaluationRequestDto request)
    {
        var policy = await LoadPolicyAsync(HttpContext?.RequestAborted ?? CancellationToken.None);
        return Ok(EvaluateMfaInternal(policy, request));
    }

    /// <summary>
    /// The stored policy evaluated for the caller: the role comes from the session (never the request), and
    /// <paramref name="lastMfaAt"/> is the caller's last MFA verification as the web app knows it. Any signed-in
    /// user may call it; it reveals only the outcome for themselves, not the policy (which stays
    /// SystemAdministration).
    /// </summary>
    [HttpGet("me")]
    [Authorize]
    public async Task<ActionResult<MfaEvaluationResultDto>> EvaluateForCaller([FromQuery] DateTimeOffset? lastMfaAt, CancellationToken cancellationToken)
    {
        var policy = await LoadPolicyAsync(cancellationToken);
        var role = User.FindFirst(ClaimTypes.Role)?.Value;
        return Ok(EvaluateMfaInternal(policy, new MfaEvaluationRequestDto { Role = role, LastMfaAt = lastMfaAt }));
    }

    /// <summary>The stored policy (<c>Auth.MfaPolicy</c>), or the default when it is unset or unreadable.</summary>
    private async Task<MfaPolicyDto> LoadPolicyAsync(CancellationToken cancellationToken)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var setting = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == MfaPolicySettingKey, cancellationToken);
        if (setting == null || string.IsNullOrWhiteSpace(setting.ValueJson)) return GetDefaultMfaPolicy();
        try
        {
            return JsonSerializer.Deserialize<MfaPolicyDto>(setting.ValueJson, new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? GetDefaultMfaPolicy();
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Stored Auth.MfaPolicy is not valid JSON; using the default MFA policy");
            return GetDefaultMfaPolicy();
        }
    }

    internal static MfaPolicyDto GetDefaultMfaPolicy()
    {
        return new MfaPolicyDto
        {
            Enabled = true,
            DefaultThreshold = "7d",
            Rules = new List<MfaGroupRuleDto>
            {
                new()
                {
                    Id = "rule-sysadmin",
                    TargetType = "role",
                    TargetName = "SystemAdministrator",
                    ForceMfa = true,
                    TimeoutThreshold = "always",
                    Description = "System Administrators must re-verify MFA on every sign-in ('always')"
                },
                new()
                {
                    Id = "rule-engineer",
                    TargetType = "role",
                    TargetName = "Engineer",
                    ForceMfa = true,
                    TimeoutThreshold = "7d",
                    Description = "Engineers must re-verify MFA once a week (7 days)"
                },
                new()
                {
                    Id = "rule-technician",
                    TargetType = "role",
                    TargetName = "Technician",
                    ForceMfa = true,
                    TimeoutThreshold = "30d",
                    Description = "Technicians must re-verify MFA once a month (30 days)"
                },
                new()
                {
                    Id = "rule-maint-leads",
                    TargetType = "group",
                    TargetName = "Maintenance Leads",
                    ForceMfa = true,
                    TimeoutThreshold = "14d",
                    Description = "Maintenance group & shift leaders must re-verify MFA bi-weekly (14 days)"
                }
            }
        };
    }

    internal static MfaEvaluationResultDto EvaluateMfaInternal(MfaPolicyDto policy, MfaEvaluationRequestDto request)
    {
        if (!policy.Enabled)
        {
            return new MfaEvaluationResultDto
            {
                MfaRequired = false,
                Reason = "Global MFA enforcement is currently disabled.",
                IsExpired = false
            };
        }

        var userRole = request.Role?.Trim() ?? string.Empty;
        var userGroups = request.Groups?.Select(g => g.Trim()).Where(g => !string.IsNullOrEmpty(g)).ToList() ?? new List<string>();

        MfaGroupRuleDto? matchedRule = null;

        if (!string.IsNullOrEmpty(userRole))
        {
            matchedRule = policy.Rules.FirstOrDefault(r =>
                r.TargetType.Equals("role", StringComparison.OrdinalIgnoreCase) &&
                r.TargetName.Equals(userRole, StringComparison.OrdinalIgnoreCase) &&
                r.ForceMfa);
        }

        if (matchedRule == null && userGroups.Count > 0)
        {
            matchedRule = policy.Rules.FirstOrDefault(r =>
                r.TargetType.Equals("group", StringComparison.OrdinalIgnoreCase) &&
                userGroups.Any(ug => ug.Equals(r.TargetName, StringComparison.OrdinalIgnoreCase)) &&
                r.ForceMfa);
        }

        var threshold = matchedRule?.TimeoutThreshold ?? policy.DefaultThreshold;

        if (matchedRule != null && !matchedRule.ForceMfa)
        {
            return new MfaEvaluationResultDto
            {
                MfaRequired = false,
                Reason = $"MFA explicitly exempt for {matchedRule.TargetType} '{matchedRule.TargetName}'.",
                MatchedRuleTarget = matchedRule.TargetName,
                AppliedThreshold = "exempt",
                IsExpired = false
            };
        }

        if (threshold.Equals("always", StringComparison.OrdinalIgnoreCase))
        {
            return new MfaEvaluationResultDto
            {
                MfaRequired = true,
                Reason = matchedRule != null
                    ? $"Policy requires MFA challenge on every login for '{matchedRule.TargetName}'."
                    : "Default policy requires MFA challenge on every login.",
                MatchedRuleTarget = matchedRule?.TargetName,
                AppliedThreshold = "always",
                IsExpired = true
            };
        }

        if (threshold.Equals("never", StringComparison.OrdinalIgnoreCase))
        {
            return new MfaEvaluationResultDto
            {
                MfaRequired = false,
                Reason = "Policy threshold is set to 'never'.",
                MatchedRuleTarget = matchedRule?.TargetName,
                AppliedThreshold = "never",
                IsExpired = false
            };
        }

        if (request.LastMfaAt == null)
        {
            return new MfaEvaluationResultDto
            {
                MfaRequired = true,
                Reason = "No previous MFA verification timestamp recorded for session.",
                MatchedRuleTarget = matchedRule?.TargetName,
                AppliedThreshold = threshold,
                IsExpired = true
            };
        }

        var minutes = threshold switch
        {
            "12h" => 12 * 60,
            "24h" => 24 * 60,
            "7d" => 7 * 24 * 60,
            "14d" => 14 * 24 * 60,
            "30d" => 30 * 24 * 60,
            "90d" => 90 * 24 * 60,
            "custom" => (matchedRule?.CustomDays ?? 7) * 24 * 60,
            _ => 7 * 24 * 60
        };

        var expiresAt = request.LastMfaAt.Value.AddMinutes(minutes);
        var now = DateTimeOffset.UtcNow;
        var isExpired = now >= expiresAt;

        return new MfaEvaluationResultDto
        {
            MfaRequired = isExpired,
            Reason = isExpired
                ? $"MFA session expired after {threshold} interval (expired at {expiresAt:yyyy-MM-dd HH:mm:ss} UTC)."
                : $"MFA session valid until {expiresAt:yyyy-MM-dd HH:mm:ss} UTC ({Math.Round((expiresAt - now).TotalHours, 1)} hours remaining).",
            MatchedRuleTarget = matchedRule?.TargetName,
            AppliedThreshold = threshold,
            ExpiresAt = expiresAt,
            IsExpired = isExpired
        };
    }
}
