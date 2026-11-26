using System.Text.Json;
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
/// Saved telemetry templates (data point recipes, the web app's <c>TelemetryTemplate</c>), per organisation, kept in the
/// system setting <c>Telemetry.Templates:{organisationId}</c> (no table of their own). Every signed-in member reads their
/// organisation's list; <c>EndpointConfigManagement</c> replaces it, the policy of the other telemetry configuration
/// (user metrics, component bindings, agent telemetry config), so a controls engineer manages them (owner decision
/// 2026-11-26). They used to be the platform-wide setting <c>TelemetryTemplates</c> under SystemAdministration: an
/// organisation without a list of its own reads that one until its first save, so nothing saved before is lost.
/// The template body is the web app's; the backend checks the list's shape and bounds, not every field.
/// </summary>
[ApiController]
[PlatformModule(PlatformModuleId.Core)]
[Route("api/v1/telemetry/templates")]
public class TelemetryTemplatesController : ControllerBase
{
    /// <summary>Prefix of the system-setting key; the organisation id follows.</summary>
    public const string SettingKeyPrefix = "Telemetry.Templates:";
    /// <summary>The former platform-wide setting, read while an organisation has no list of its own.</summary>
    public const string LegacySettingKey = "TelemetryTemplates";
    /// <summary>Most templates one organisation saves.</summary>
    public const int MaxTemplates = 200;
    /// <summary>Longest recipe id.</summary>
    public const int MaxRecipeIdLength = 128;
    /// <summary>Largest request body of <c>PUT</c>.</summary>
    public const int MaxRequestBytes = 2 * 1024 * 1024;
    private const int MaxSettingKeyLength = 100;

    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ILogger<TelemetryTemplatesController> _logger;

    public TelemetryTemplatesController(IDbContextFactory<AppDbContext> dbContextFactory, ILogger<TelemetryTemplatesController> logger)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger;
    }

    /// <summary>The caller's organisation's templates (a JSON array); empty without an organisation or before any were saved.</summary>
    [HttpGet]
    [Authorize]
    public async Task<ActionResult<JsonElement>> Get(CancellationToken cancellationToken)
    {
        var key = SettingKey();
        if (key == null) return Ok(EmptyList());
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var own = await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
        var stored = own ?? await db.SystemSettings.AsNoTracking().FirstOrDefaultAsync(s => s.Key == LegacySettingKey, cancellationToken);
        return Ok(Parse(stored?.ValueJson));
    }

    /// <summary>Replaces the caller's organisation's templates (400 for an invalid list or without an organisation).</summary>
    [HttpPut]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    [RequestSizeLimit(MaxRequestBytes)]
    public async Task<ActionResult<JsonElement>> Put([FromBody] JsonElement templates, CancellationToken cancellationToken)
    {
        var key = SettingKey();
        if (key == null)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "Telemetry templates belong to an organisation; select one first.", null));
        }
        var problem = Validate(templates);
        if (problem != null) return BadRequest(new ApiError(ErrorCode.InvalidInput, problem, null));

        var json = templates.GetRawText();
        var updatedBy = User?.Identity?.Name ?? "system";
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var setting = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == key, cancellationToken);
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
        _logger.LogInformation("Telemetry templates of {Key} replaced ({Count}) by {User}", key, templates.GetArrayLength(), updatedBy);
        return Ok(templates);
    }

    /// <summary>The first problem of the list, or null when it is valid: an array of objects with unique, bounded <c>recipeId</c>s.</summary>
    public static string? Validate(JsonElement templates)
    {
        if (templates.ValueKind != JsonValueKind.Array) return "A list of templates is required.";
        if (templates.GetArrayLength() > MaxTemplates) return $"At most {MaxTemplates} templates per organisation.";
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var template in templates.EnumerateArray())
        {
            if (template.ValueKind != JsonValueKind.Object) return "Every template is an object.";
            if (!template.TryGetProperty("recipeId", out var id) || id.ValueKind != JsonValueKind.String) return "Every template needs a recipeId.";
            var value = id.GetString() ?? string.Empty;
            if (value.Length == 0 || value.Length > MaxRecipeIdLength || value.Any(char.IsControl))
            {
                return $"A recipeId is 1-{MaxRecipeIdLength} characters without control characters.";
            }
            if (!ids.Add(value)) return $"The recipeId '{value}' appears twice.";
        }
        return null;
    }

    private static JsonElement EmptyList() => JsonDocument.Parse("[]").RootElement.Clone();

    /// <summary>A stored list, or an empty one when nothing (or no array, such as the backend's unset <c>{}</c>) is stored.</summary>
    private JsonElement Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return EmptyList();
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.ValueKind == JsonValueKind.Array ? document.RootElement.Clone() : EmptyList();
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "A stored telemetry template list is not valid JSON; answering it as empty");
            return EmptyList();
        }
    }

    /// <summary>The system-setting key of the caller's organisation, or null without one (or an id too long for a key).</summary>
    private string? SettingKey()
    {
        var orgId = User?.FindFirst(TenantScopeMiddleware.OrgClaimType)?.Value;
        if (string.IsNullOrWhiteSpace(orgId)) return null;
        var key = SettingKeyPrefix + orgId;
        return key.Length <= MaxSettingKeyLength ? key : null;
    }
}
