#if HEIMDALL_DEV
// Dev-only endpoint of DiagnosticSnapshotController (HEIMDALL_DEV, Directory.Build.props): a release build
// does not contain it. Also gated at run time by HEIMDALL_ENABLE_DEV (BackendFeatureFlags.EnableDevFeatures).
namespace App.Backend.Api.Controllers.V1;

using System;
using System.Threading.Tasks;
using App.Contracts.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

public partial class DiagnosticSnapshotController
{
    /// <summary>
    /// Dev-only snapshot seed endpoint for automated testing.
    /// Strictly guarded behind EnableDevFeatures.
    /// </summary>
    [HttpPost("dev-seed")]
    [Authorize(Policy = "EndpointConfigManagement")]
    public async Task<IActionResult> DevSeedSnapshot([FromQuery] Guid clientPcId)
    {
        if (!_featureFlags.EnableDevFeatures)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(
                ErrorCode.AccessDenied,
                "Dev snapshot generation is disabled in production mode. Set HEIMDALL_ENABLE_DEV=true to enable."));
        }

        var snapshot = await _repository.CreateDiagnosticSnapshotAsync(
            clientPcId,
            userId: User?.Identity?.Name ?? "dev-user",
            userName: "Dev Seeder",
            orgId: "dev-org");

        return Ok(snapshot);
    }
}
#endif
