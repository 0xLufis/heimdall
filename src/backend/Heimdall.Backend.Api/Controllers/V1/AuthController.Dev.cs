#if HEIMDALL_DEV
// Dev-only endpoints of AuthController (HEIMDALL_DEV, Directory.Build.props): a release build does not
// contain them. Each is also gated at run time by HEIMDALL_ENABLE_DEV (BackendFeatureFlags.EnableDevFeatures).
using Heimdall.Backend.Api.Dtos;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Heimdall.Backend.Api.Controllers.V1;

public partial class AuthController
{
    /// <summary>
    /// Dev-only mock authentication endpoint for integration testing and local development.
    /// Strictly guarded behind EnableDevFeatures.
    /// </summary>
    [HttpPost("dev-login")]
    public IActionResult DevLogin([FromBody] DevLoginRequest? request)
    {
        if (!_featureFlags.EnableDevFeatures)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(
                Heimdall.Contracts.Errors.ErrorCode.AccessDenied,
                "Dev login bypass is disabled in production mode. Set HEIMDALL_ENABLE_DEV=true to enable."));
        }

        var username = request?.Username ?? "admin@factory.corp";
        var role = request?.Role ?? "system_admin";

        return Ok(new
        {
            Success = true,
            Message = "Dev authentication bypass granted.",
            User = username,
            Role = role,
            Token = $"dev_mock_token_{Guid.NewGuid():N}"
        });
    }

    /// <summary>
    /// Dev-only user impersonation endpoint for frontend testing.
    /// Strictly guarded behind EnableDevFeatures.
    /// </summary>
    [HttpPost("dev-impersonate")]
    public IActionResult DevImpersonate([FromBody] DevLoginRequest request)
    {
        if (!_featureFlags.EnableDevFeatures)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(
                Heimdall.Contracts.Errors.ErrorCode.AccessDenied,
                "Dev role impersonation is disabled in production mode. Set HEIMDALL_ENABLE_DEV=true to enable."));
        }

        return Ok(new
        {
            Success = true,
            Message = $"Impersonating {request.Username} with role {request.Role}.",
            ActiveUser = request.Username,
            ActiveRole = request.Role
        });
    }
}
#endif
