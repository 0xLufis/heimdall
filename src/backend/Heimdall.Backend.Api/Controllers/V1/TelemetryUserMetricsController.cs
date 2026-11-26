using System.Security.Cryptography;
using System.Text;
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
    private const int MaxCategoryLength = 64;
    /// <summary>Largest request body of <c>PUT</c>: 200 metrics at their field limits fit with room to spare.</summary>
    public const int MaxRequestBytes = 1024 * 1024;
    /// <summary>The data types a metric may declare (the web app's <c>TelemetryMetricDefinition.dataType</c>).</summary>
    public static readonly IReadOnlyList<string> DataTypes = ["Boolean", "Int", "Float", "String"];

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ILogger<TelemetryUserMetricsController> _logger;

    public TelemetryUserMetricsController(IDbContextFactory<AppDbContext> dbContextFactory, ILogger<TelemetryUserMetricsController> logger)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger;
    }

    [GeneratedRegex(@"^[a-z0-9_]{1,64}\z")]
    private static partial Regex MetricKeyPattern();

    /// <summary>A metric id (the web app's <c>custom-met-&lt;time&gt;</c>, or any short identifier).</summary>
    [GeneratedRegex(@"^[A-Za-z0-9_.:-]{1,64}\z")]
    private static partial Regex MetricIdPattern();

    /// <summary>A source type: an identifier such as <c>SystemCim</c>, <c>BeckhoffAds</c>, <c>OpcUaSubscription</c>.</summary>
    [GeneratedRegex(@"^[A-Za-z0-9_]{1,32}\z")]
    private static partial Regex SourceTypePattern();

    /// <summary>
    /// The caller's organisation's metrics; empty without an organisation or before any were saved. The <c>ETag</c>
    /// header names the stored version, for <c>If-Match</c> on <see cref="Put"/>.
    /// </summary>
    [HttpGet]
    [Authorize]
    public async Task<ActionResult<List<TelemetryUserMetricDto>>> Get(CancellationToken cancellationToken)
    {
        var key = SettingKey();
        if (key == null) return Ok(new List<TelemetryUserMetricDto>());
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var setting = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
        SetETag(setting?.ValueJson);
        return Ok(Parse(setting?.ValueJson));
    }

    /// <summary>
    /// Replaces the caller's organisation's metrics (400 for an invalid list or without an organisation). With
    /// <c>If-Match</c> (the <c>ETag</c> of the <c>GET</c> the list was built from) the list is replaced only while it is
    /// still that version, else 412 <see cref="ErrorCode.ConcurrencyConflict"/>: a read-change-replace by two editors
    /// at once no longer drops one's change. The write itself is conditional on the version read here.
    /// </summary>
    [HttpPut]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    [RequestSizeLimit(MaxRequestBytes)]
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
        var ifMatch = Request?.Headers.IfMatch.ToString().Trim();
        if (!string.IsNullOrEmpty(ifMatch) && ifMatch != "*" && !ifMatch.Split(',').Select(t => t.Trim()).Contains(ETagOf(setting?.ValueJson)))
        {
            return Conflict412();
        }

        var json = JsonSerializer.Serialize(metrics, JsonOptions);
        var updatedBy = User?.Identity?.Name ?? "system";
        var now = DateTimeOffset.UtcNow;
        if (setting == null)
        {
            db.SystemSettings.Add(new SystemSetting { Key = key, Category = "Telemetry", ValueJson = json, UpdatedBy = updatedBy, UpdatedAt = now });
            try
            {
                await db.SaveChangesAsync(cancellationToken);
            }
            catch (DbUpdateException)
            {
                return Conflict412(); // another editor saved the first list at the same moment
            }
        }
        else if (db.Database.IsRelational())
        {
            // Replace only the version read above (no concurrency token on system_settings: compare the value).
            var read = setting.ValueJson;
            var updated = await db.SystemSettings.Where(s => s.Key == key && s.ValueJson == read)
                .ExecuteUpdateAsync(u => u.SetProperty(s => s.ValueJson, json).SetProperty(s => s.UpdatedBy, updatedBy).SetProperty(s => s.UpdatedAt, now), cancellationToken);
            if (updated != 1) return Conflict412();
        }
        else
        {
            // The in-memory test database has no conditional update (one process: nothing to race with).
            setting.ValueJson = json;
            setting.UpdatedBy = updatedBy;
            setting.UpdatedAt = now;
            await db.SaveChangesAsync(cancellationToken);
        }
        SetETag(json);
        _logger.LogInformation("User-defined telemetry metrics of {Key} replaced ({Count}) by {User}", key, metrics.Count, updatedBy);
        return Ok(metrics);
    }

    /// <summary>The version tag of a stored list: a hash of its JSON (<c>"empty"</c> before any list was saved).</summary>
    public static string ETagOf(string? valueJson) => valueJson == null
        ? "\"empty\""
        : $"\"{Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(valueJson)), 0, 16).ToLowerInvariant()}\"";

    private void SetETag(string? valueJson)
    {
        if (Response != null) Response.Headers.ETag = ETagOf(valueJson);
    }

    private ObjectResult Conflict412() => StatusCode(StatusCodes.Status412PreconditionFailed, new ApiError(ErrorCode.ConcurrencyConflict,
        "The metric list was changed by someone else since it was read; reload it and apply the change again.", null));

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
    public static string? Validate(List<TelemetryUserMetricDto>? metrics)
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
            if (m.Id != null && !MetricIdPattern().IsMatch(m.Id)) return $"Metric '{m.Key}': an id is 1-64 letters, digits, '_', '.', ':' or '-'.";
            if (string.IsNullOrWhiteSpace(m.Category) || m.Category.Length > MaxCategoryLength) return $"Metric '{m.Key}' needs a category of at most {MaxCategoryLength} characters.";
            if (m.DataType != null && !DataTypes.Contains(m.DataType, StringComparer.Ordinal)) return $"Metric '{m.Key}': dataType is one of {string.Join(", ", DataTypes)}.";
            if (!SourceTypePattern().IsMatch(m.SourceType ?? string.Empty)) return $"Metric '{m.Key}': sourceType is 1-32 letters, digits or underscores.";
            if (HasControlCharacters(m.Name) || HasControlCharacters(m.Unit) || HasControlCharacters(m.Category) || HasControlCharacters(m.PathOrSymbol))
            {
                return $"Metric '{m.Key}': name, unit, category and path must not contain control characters.";
            }
        }
        return null;
    }

    private static bool HasControlCharacters(string? value) => value != null && value.Any(char.IsControl);
}
