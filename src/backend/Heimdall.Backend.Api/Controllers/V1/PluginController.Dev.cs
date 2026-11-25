#if HEIMDALL_DEV
// Dev-only endpoint of PluginController (HEIMDALL_DEV, Directory.Build.props): unsigned (server-signed only)
// plugin registration. A release build does not contain it; plugins are uploaded user-signed
// (POST /api/v1/plugin/signed). Also gated at run time (HEIMDALL_ENABLE_DEV or the Development environment).
namespace Heimdall.Backend.Api.Controllers.V1;

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Plugins;
using Heimdall.Infrastructure.Security;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Hosting;

public partial class PluginController
{
    public record RegisterPluginDto(PluginManifest Manifest, Dictionary<string, string> Files, bool Sign = true);

    /// <summary>Unsigned (server-signed only) registration is a development convenience.</summary>
    private bool DevPluginUploadAllowed =>
        string.Equals(_configuration?["HEIMDALL_ENABLE_DEV"] ?? Environment.GetEnvironmentVariable("HEIMDALL_ENABLE_DEV"), "true", StringComparison.OrdinalIgnoreCase) ||
        _environment?.IsDevelopment() == true;

    /// <summary>
    /// Development only (HEIMDALL_ENABLE_DEV=true or Development): registers a plugin without a user
    /// signature. Agents outside dev mode reject such plugins.
    /// </summary>
    [HttpPost]
    public async Task<IActionResult> RegisterPlugin([FromBody] RegisterPluginDto dto)
    {
        if (!DevPluginUploadAllowed)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.PluginSignatureInvalid,
                "Unsigned plugin registration is disabled outside dev mode. Upload a user-signed package to POST /api/v1/plugin/signed."));
        }
        if (dto == null || dto.Manifest == null || dto.Files == null || dto.Files.Count == 0)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "Plugin manifest and file bundle are required."));
        }

        try
        {
            var registered = await _pluginService.RegisterAndSignPluginAsync(dto.Manifest, dto.Files, dto.Sign);
            return CreatedAtAction(nameof(GetPlugin), new { id = registered.PluginId }, registered);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, ex.Message));
        }
        catch (SigningKeyUnavailableException ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ApiError(ErrorCode.SignatureVerificationFailed, ex.Message));
        }
    }
}
#endif
