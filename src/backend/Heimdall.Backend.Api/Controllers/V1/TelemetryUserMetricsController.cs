using System.Text.Json;
using System.Text.RegularExpressions;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// User-defined telemetry metrics, per organisation, kept in the system setting <c>Telemetry.UserMetrics:{organisationId}</c>
/// (no table of their own). Every signed-in member reads their organisation's list (the alert rule editor offers them);
/// <c>EndpointConfigManagement</c> replaces it. A caller without an active organisation reads an empty list and cannot
/// write. They used to live in the web app's process memory, lost on every restart (review ssr-bff 4.1).
/// </summary>
[ApiController]
[PlatformModule(PlatformModuleId.Core)]
[Route("api/v1/telemetry/user-metrics")]
public partial class TelemetryUserMetricsController : ControllerBase
{
    /// <summary>Prefix of the system-setting key; the organisation id follows.</summary>
    public const string SettingKeyPrefix = "Telemetry.UserMetrics:";
    /// <summary>Most metrics one organisation defines.</summary>
    public const int MaxMetrics = 200;
    private const int MaxSettingKeyLength = 100;
    private const int MaxNameLength = 128;
    private const int MaxUnitLength = 32;
    private const int MaxTextLength = 512;

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ILogger<TelemetryUserMetricsController> _logger;

    public TelemetryUserMetricsController(IDbContextFactory<AppDbContext> dbContextFactory, ILogger<TelemetryUserMetricsController> logger)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger;
    }

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    private static partial Regex MetricKeyPattern();

    /// <summary>The caller's organisation's metrics; empty without an organisation or before any were saved.</summary>
    [HttpGet]
    [Authorize]
    public async Task<ActionResult<List<TelemetryUserMetricDto>>> Get(CancellationToken cancellationToken)
    {
        var key = SettingKey();
        if (key == null) return Ok(new List<TelemetryUserMetricDto>());
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var setting = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
        return Ok(Parse(setting?.ValueJson));
    }

    /// <summary>Replaces the caller's organisation's metrics (400 for an invalid list or without an organisation).</summary>
    [HttpPut]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<ActionResult<List<TelemetryUserMetricDto>>> Put([FromBody] List<TelemetryUserMetricDto> metrics, CancellationToken cancellationToken)
    {
        var key = SettingKey();
        if (key == null)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "User-defined metrics belong to an organisation; select one first.", null));
        }
        var problem = Validate(metrics);
        if (problem != null) return BadRequest(new ApiError(ErrorCode.InvalidInput, problem, null));

        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var setting = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
        var json = JsonSerializer.Serialize(metrics, JsonOptions);
        var updatedBy = User?.Identity?.Name ?? "system";
        if (setting == null)
        {
            db.SystemSettings.Add(new SystemSetting { Key = key, Category = "Telemetry", ValueJson = json, UpdatedBy = updatedBy, UpdatedAt = DateTimeOffset.UtcNow });
        }
        else
        {
            setting.ValueJson = json;
            setting.UpdatedBy = updatedBy;
            setting.UpdatedAt = DateTimeOffset.UtcNow;
        }
        await db.SaveChangesAsync(cancellationToken);
        _logger.LogInformation("User-defined telemetry metrics of {Key} replaced ({Count}) by {User}", key, metrics.Count, updatedBy);
        return Ok(metrics);
    }

    /// <summary>The system-setting key of the caller's organisation, or null without one (or an id too long for a key).</summary>
    private string? SettingKey()
    {
        var orgId = User?.FindFirst(TenantScopeMiddleware.OrgClaimType)?.Value;
        if (string.IsNullOrWhiteSpace(orgId)) return null;
        var key = SettingKeyPrefix + orgId;
        return key.Length <= MaxSettingKeyLength ? key : null;
    }

    private List<TelemetryUserMetricDto> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<TelemetryUserMetricDto>>(json, JsonOptions) ?? [];
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "A stored user-defined telemetry metric list is not valid JSON; answering it as empty");
            return [];
        }
    }

    /// <summary>The first problem of the list, or null when it is valid.</summary>
    internal static string? Validate(List<TelemetryUserMetricDto>? metrics)
    {
        if (metrics == null) return "A list of metrics is required.";
        if (metrics.Count > MaxMetrics) return $"At most {MaxMetrics} metrics per organisation.";
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in metrics)
        {
            var key = m?.Key ?? string.Empty;
            if (m == null || !MetricKeyPattern().IsMatch(key)) return "A metric key is 1-64 lower-case letters, digits or underscores.";
            if (!keys.Add(key)) return $"The metric key '{key}' appears twice.";
            if (string.IsNullOrWhiteSpace(m.Name) || m.Name.Length > MaxNameLength) return $"Metric '{m.Key}' needs a name of at most {MaxNameLength} characters.";
            if (string.IsNullOrWhiteSpace(m.Unit) || m.Unit.Length > MaxUnitLength) return $"Metric '{m.Key}' needs a unit of at most {MaxUnitLength} characters.";
            if ((m.Description?.Length ?? 0) > MaxTextLength || (m.PathOrSymbol?.Length ?? 0) > MaxTextLength) return $"Metric '{m.Key}': description and path are limited to {MaxTextLength} characters.";
        }
        return null;
    }
}
