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
    /// The stored policy evaluated for the caller: the roles come from the session (never the request), and
    /// <paramref name="lastMfaAt"/> is the caller's last MFA verification as the web app knows it. Any signed-in
    /// user may call it; it reveals only the outcome for themselves, not the policy (which stays
    /// SystemAdministration). The session carries no directory groups, so group rules do not apply here; a role
    /// that is not a Heimdall role (or no role) gets the strictest role rule (<see cref="EvaluateForSession"/>).
    /// </summary>
    [HttpGet("me")]
    [Authorize]
    public async Task<ActionResult<MfaEvaluationResultDto>> EvaluateForCaller([FromQuery] DateTimeOffset? lastMfaAt, CancellationToken cancellationToken)
    {
        var policy = await LoadPolicyAsync(cancellationToken);
        var roles = User.FindAll(ClaimTypes.Role).Select(c => c.Value).ToList();
        return Ok(EvaluateForSession(policy, roles, lastMfaAt));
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

    public static MfaPolicyDto GetDefaultMfaPolicy()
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

    /// <summary>The sandbox: one role (as typed by the administrator) and groups against the policy.</summary>
    public static MfaEvaluationResultDto EvaluateMfaInternal(MfaPolicyDto policy, MfaEvaluationRequestDto request) =>
        Evaluate(policy, string.IsNullOrWhiteSpace(request.Role) ? Array.Empty<string>() : new[] { request.Role }, request.Groups, request.LastMfaAt, unknownRoleFailsClosed: false);

    /// <summary>
    /// A session's roles against the policy. Fail closed: when the session has no role or a role that is not a
    /// Heimdall role (<see cref="HeimdallRoles.All"/>), the strictest of the default and every role rule applies.
    /// </summary>
    public static MfaEvaluationResultDto EvaluateForSession(MfaPolicyDto policy, IReadOnlyCollection<string> roles, DateTimeOffset? lastMfaAt) =>
        Evaluate(policy, roles, null, lastMfaAt, unknownRoleFailsClosed: true);

    /// <summary>
    /// The key a role rule and a role are compared by: letters and digits, lower case, "administrator" shortened to
    /// "admin". Rules name roles by display name (<c>SystemAdministrator</c>, <c>LeadEngineer</c>, the web editor's
    /// suggestions) or by id (<c>system_admin</c>, <c>lead_engineer</c>, the session's role claim); both give
    /// <c>systemadmin</c> / <c>leadengineer</c>.
    /// </summary>
    public static string RoleKey(string role) =>
        new string(role.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray()).Replace("administrator", "admin", StringComparison.Ordinal);

    /// <summary>How long a threshold lets a verification last; shorter is stricter ("always" 0, "never" unlimited).</summary>
    private static double ThresholdMinutes(string? threshold, int? customDays) => threshold?.Trim().ToLowerInvariant() switch
    {
        "always" => 0,
        "never" => double.PositiveInfinity,
        "12h" => 12 * 60,
        "24h" => 24 * 60,
        "7d" => 7 * 24 * 60,
        "14d" => 14 * 24 * 60,
        "30d" => 30 * 24 * 60,
        "90d" => 90 * 24 * 60,
        "custom" => (customDays ?? 7) * 24 * 60,
        _ => 7 * 24 * 60
    };

    private static MfaEvaluationResultDto Evaluate(MfaPolicyDto policy, IReadOnlyCollection<string> roles, IReadOnlyCollection<string>? groups, DateTimeOffset? lastMfaAt, bool unknownRoleFailsClosed)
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

        var roleKeys = roles.Where(r => !string.IsNullOrWhiteSpace(r)).Select(RoleKey).ToHashSet();
        var userGroups = groups?.Select(g => g.Trim()).Where(g => !string.IsNullOrEmpty(g)).ToList() ?? new List<string>();
        var forced = policy.Rules.Where(r => r.ForceMfa && !string.IsNullOrWhiteSpace(r.TargetName)).ToList();
        static bool IsRoleRule(MfaGroupRuleDto r) => string.Equals(r.TargetType, "role", StringComparison.OrdinalIgnoreCase);

        // Every rule that names one of the caller's roles or groups; the strictest of them applies (a role rule no
        // longer hides a stricter group rule).
        var candidates = forced.Where(r =>
                (IsRoleRule(r) && roleKeys.Contains(RoleKey(r.TargetName)))
                || (string.Equals(r.TargetType, "group", StringComparison.OrdinalIgnoreCase) && userGroups.Any(g => g.Equals(r.TargetName.Trim(), StringComparison.OrdinalIgnoreCase))))
            .Select(r => (Rule: (MfaGroupRuleDto?)r, Threshold: (string?)r.TimeoutThreshold))
            .ToList();

        var known = HeimdallRoles.All.Select(RoleKey).ToHashSet();
        var unknownRole = unknownRoleFailsClosed && (roleKeys.Count == 0 || roleKeys.Any(k => !known.Contains(k)));
        if (unknownRole)
        {
            // Fail closed: a role the platform does not know could be any of them, so it gets the strictest.
            candidates.AddRange(forced.Where(IsRoleRule).Select(r => (Rule: (MfaGroupRuleDto?)r, Threshold: (string?)r.TimeoutThreshold)));
        }
        if (candidates.Count == 0 || unknownRole)
        {
            candidates.Add((Rule: null, Threshold: (string?)policy.DefaultThreshold));
        }

        var chosen = candidates.OrderBy(c => ThresholdMinutes(c.Threshold, c.Rule?.CustomDays)).First();
        var matchedRule = chosen.Rule;
        var threshold = string.IsNullOrWhiteSpace(chosen.Threshold) ? "7d" : chosen.Threshold.Trim();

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

        if (lastMfaAt == null)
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

        var minutes = ThresholdMinutes(threshold, matchedRule?.CustomDays);

        var expiresAt = lastMfaAt.Value.AddMinutes(minutes);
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
