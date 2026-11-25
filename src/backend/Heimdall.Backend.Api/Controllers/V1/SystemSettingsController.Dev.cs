#if HEIMDALL_DEV
// Dev-only endpoints of SystemSettingsController (HEIMDALL_DEV, Directory.Build.props): a release build does
// not contain them. Each is also gated at run time by HEIMDALL_ENABLE_DEV (BackendFeatureFlags.EnableDevFeatures).
using System.Text.Json;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Controllers.V1;

public partial class SystemSettingsController
{
    /// <summary>
    /// Dev-only endpoint to inject arbitrary system setting overrides.
    /// Strictly guarded behind EnableDevFeatures.
    /// </summary>
    [HttpPost("dev-override")]
    public async Task<IActionResult> DevOverrideSetting([FromBody] DevOverrideSettingDto dto)
    {
        if (!_featureFlags.EnableDevFeatures)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(
                Heimdall.Contracts.Errors.ErrorCode.AccessDenied,
                "Dev settings override is disabled in production mode. Set HEIMDALL_ENABLE_DEV=true to enable."));
        }

        if (string.IsNullOrWhiteSpace(dto.Key) || string.IsNullOrWhiteSpace(dto.Category))
        {
            return BadRequest(new { Message = "Key and Category are required." });
        }

        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var setting = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == dto.Key);
        if (setting == null)
        {
            setting = new SystemSetting
            {
                Key = dto.Key,
                Category = dto.Category,
                ValueJson = dto.ValueJson ?? "{}",
                UpdatedBy = "dev_override",
                UpdatedAt = DateTimeOffset.UtcNow
            };
            db.SystemSettings.Add(setting);
        }
        else
        {
            setting.Category = dto.Category;
            setting.ValueJson = dto.ValueJson ?? "{}";
            setting.UpdatedBy = "dev_override";
            setting.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync();
        if (_memoryCache != null)
        {
            Heimdall.Backend.Api.Security.DynamicSecurityGroupClaimsTransformer.InvalidateCache(_memoryCache);
        }

        return Ok(new { Success = true, Message = $"Dev override applied for key '{dto.Key}'.", Setting = setting });
    }

    /// <summary>
    /// Dev-only endpoint to reset settings to default baseline for testing.
    /// Strictly guarded behind EnableDevFeatures.
    /// </summary>
    [HttpPost("dev-reset-defaults")]
    public async Task<IActionResult> DevResetDefaults()
    {
        if (!_featureFlags.EnableDevFeatures)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(
                Heimdall.Contracts.Errors.ErrorCode.AccessDenied,
                "Dev reset defaults is disabled in production mode. Set HEIMDALL_ENABLE_DEV=true to enable."));
        }

        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var mfaSetting = await db.SystemSettings.FirstOrDefaultAsync(s => s.Key == "Auth.MfaPolicy");
        var defaultMfa = JsonSerializer.Serialize(MfaPolicyController.GetDefaultMfaPolicy());
        if (mfaSetting == null)
        {
            db.SystemSettings.Add(new SystemSetting
            {
                Key = "Auth.MfaPolicy",
                Category = "Auth",
                ValueJson = defaultMfa,
                UpdatedBy = "dev_reset",
                UpdatedAt = DateTimeOffset.UtcNow
            });
        }
        else
        {
            mfaSetting.ValueJson = defaultMfa;
            mfaSetting.UpdatedBy = "dev_reset";
            mfaSetting.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await db.SaveChangesAsync();
        return Ok(new { Success = true, Message = "Dev defaults reset successfully." });
    }
}
#endif
