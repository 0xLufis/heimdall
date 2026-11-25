#if HEIMDALL_DEV
// Debug endpoints of ClientPcController, compiled only into dev builds (HEIMDALL_DEV, Directory.Build.props; debug
// features share the dev features' build flag): a release build does not contain them. Also gated at run time by
// HEIMDALL_ENABLE_DEBUG (BackendFeatureFlags.EnableDebugFeatures).
namespace Heimdall.Backend.Api.Controllers.V1;

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

public partial class ClientPcController
{
    /// <summary>
    /// Exports and downloads a full JSON diagnostic snapshot payload for offline analysis.
    /// Guarded behind EnableDebugFeatures.
    /// </summary>
    /// <param name="id">Client PC identifier.</param>
    /// <param name="snapshotId">Diagnostic snapshot identifier.</param>
    [HttpGet("{id}/snapshots/{snapshotId}/download")]
    public async Task<IActionResult> DownloadDiagnosticSnapshot(Guid id, Guid snapshotId)
    {
        if (!_featureFlags.EnableDebugFeatures)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(
                Heimdall.Contracts.Errors.ErrorCode.AccessDenied,
                "Verbose diagnostic snapshot exports and dumps are disabled in production. Set HEIMDALL_ENABLE_DEBUG=true to enable."));
        }

        var snapshot = await _repository.GetSnapshotByIdAsync(snapshotId);
        if (snapshot == null || snapshot.ClientPcId != id)
        {
            return NotFound(new { message = $"Snapshot '{snapshotId}' was not found for this node." });
        }

        byte[] payloadBytes = System.Text.Encoding.UTF8.GetBytes(snapshot.SnapshotPayloadJson);
        string filename = $"diagnostic_snapshot_{snapshot.Hostname}_{snapshot.CapturedAtUtc:yyyyMMdd_HHmmss}.json";

        return File(payloadBytes, "application/json", filename);
    }

    /// <summary>
    /// Verbose raw telemetry and diagnostic dump export for industrial controllers.
    /// Strictly guarded behind EnableDebugFeatures.
    /// </summary>
    [HttpGet("{id}/telemetry/raw-dump")]
    public async Task<IActionResult> GetRawTelemetryDump(Guid id)
    {
        if (!_featureFlags.EnableDebugFeatures)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(
                Heimdall.Contracts.Errors.ErrorCode.AccessDenied,
                "Raw telemetry debug dumps are disabled in production. Set HEIMDALL_ENABLE_DEBUG=true to enable."));
        }

        var pc = await _repository.GetByIdAsync(id);
        if (pc == null) return NotFound();

        return Ok(new
        {
            pc.Id,
            pc.Hostname,
            pc.MacAddress,
            pc.LastOnline,
            ResourceAverages = pc.ResourceAverages,
            FreeDiskSpace = pc.FreeDiskSpace,
            SystemMetadata = pc.SystemMetadata,
            InventoryCount = pc.InventoryItems.Count,
            ControlledMachinesCount = pc.ControlledMachines.Count
        });
    }
}
#endif
