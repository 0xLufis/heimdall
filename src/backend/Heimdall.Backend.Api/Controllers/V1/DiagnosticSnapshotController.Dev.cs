#if HEIMDALL_DEV
// Dev and debug endpoints of DiagnosticSnapshotController (HEIMDALL_DEV, Directory.Build.props; debug features
// share the dev features' build flag): a release build does not contain them. Also gated at run time by
// HEIMDALL_ENABLE_DEV (the seed) and HEIMDALL_ENABLE_DEBUG (the raw dump).
namespace Heimdall.Backend.Api.Controllers.V1;

using System;
using System.Threading.Tasks;
using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

public partial class DiagnosticSnapshotController
{
    /// <summary>
    /// Gets raw verbose diagnostic dump of a snapshot.
    /// Strictly guarded behind EnableDebugFeatures.
    /// </summary>
    [HttpGet("{id}/raw-dump")]
    public async Task<IActionResult> GetRawDump(Guid id)
    {
        if (!_featureFlags.EnableDebugFeatures)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(
                ErrorCode.AccessDenied,
                "Diagnostic raw dumps are disabled in production mode. Set HEIMDALL_ENABLE_DEBUG=true to enable."));
        }

        var snapshot = await _repository.GetSnapshotByIdAsync(id);
        if (snapshot == null)
        {
            return NotFound(new { message = $"Snapshot '{id}' not found." });
        }

        return Ok(new
        {
            snapshot.Id,
            snapshot.ClientPcId,
            snapshot.Hostname,
            snapshot.CapturedAtUtc,
            snapshot.PayloadHashSha256,
            RawPayload = snapshot.SnapshotPayloadJson
        });
    }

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
