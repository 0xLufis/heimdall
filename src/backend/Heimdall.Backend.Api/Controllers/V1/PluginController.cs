namespace Heimdall.Backend.Api.Controllers.V1;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Security.Claims;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.Plugins;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Security;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Plugins;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

/// <summary>
/// Agent plugins. Every endpoint requires the EndpointConfigManagement policy. Installing goes
/// through <c>POST signed</c>: the user signs the package with their user certificate, the server
/// verifies and countersigns with its computer certificate, agents verify both before installing.
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Authorize(Policy = AuthorizationPolicies.PluginManagement)]
[PlatformModule(PlatformModuleId.Core)]
public partial class PluginController : ControllerBase
{
    private readonly IPluginService _pluginService;
    private readonly IConfiguration? _configuration;
    private readonly IWebHostEnvironment? _environment;

    public PluginController(IPluginService pluginService, IConfiguration? configuration = null, IWebHostEnvironment? environment = null)
    {
        _pluginService = pluginService;
        _configuration = configuration;
        _environment = environment;
    }

    [HttpGet]
    public async Task<IActionResult> ListPlugins()
    {
        var plugins = await _pluginService.ListPluginsAsync();
        return Ok(plugins);
    }

    [HttpGet("{id}")]
    public async Task<IActionResult> GetPlugin(string id)
    {
        var bundle = await _pluginService.GetPluginBundleAsync(id);
        if (bundle == null)
        {
            return NotFound(new ApiError(ErrorCode.PluginNotFound, $"Plugin with ID '{id}' was not found."));
        }
        return Ok(bundle.Manifest);
    }

    [HttpGet("{id}/bundle")]
    public async Task<IActionResult> GetPluginBundle(string id)
    {
        var bundle = await _pluginService.GetPluginBundleAsync(id);
        if (bundle == null)
        {
            return NotFound(new ApiError(ErrorCode.PluginNotFound, $"Plugin with ID '{id}' was not found."));
        }
        return Ok(bundle);
    }

    [HttpGet("public-key")]
    public IActionResult GetMasterPublicKey()
    {
        string pem = _pluginService.GetMasterPublicKeyPem();
        return Ok(new { PublicKeyPem = pem });
    }

    /// <summary>A package to look at before it is registered: the package file (Base64).</summary>
    public record InspectPluginDto(string PackageBase64);

    /// <summary>
    /// Reads a package without registering or countersigning it: the manifest, its problems, the effective
    /// capabilities and the OS confinement it declares (level, network, paths, what that implies). A reviewer
    /// checks this before uploading the package for the server's countersignature (<c>POST signed</c>); the
    /// registration response repeats it.
    /// </summary>
    [HttpPost("inspect")]
    [RequestSizeLimit(20 * 1024 * 1024)]
    public IActionResult InspectPlugin([FromBody] InspectPluginDto dto)
    {
        if (dto == null || string.IsNullOrWhiteSpace(dto.PackageBase64))
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "PackageBase64 is required."));
        PluginPackageFile package;
        try
        {
            package = PluginSignatures.ParsePackage(Convert.FromBase64String(dto.PackageBase64));
        }
        catch (Exception ex) when (ex is FormatException or System.Text.Json.JsonException)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "PackageBase64 is not a plugin package: " + ex.Message));
        }
        var manifest = package.Manifest ?? new PluginManifest();
        return Ok(new
        {
            Manifest = PluginManifestRules.Normalize(manifest),
            Problems = PluginManifestRules.Validate(manifest),
            Capabilities = PluginManifestRules.EffectiveCapabilities(manifest),
            Confinement = PluginConfinementSummary.Of(manifest),
            Files = package.Files?.Keys.OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList() ?? new List<string>()
        });
    }

    /// <summary>Signed upload: the package file (Base64) and the installing user's detached signature envelope.</summary>
    public record RegisterSignedPluginDto(string PackageBase64, PluginSignatureEnvelope Signature);

    /// <summary>
    /// Installs a plugin signed by the calling user (see scripts/sign-plugin.sh, scripts/Sign-HeimdallPlugin.ps1).
    /// 403 when the signature, its certificate chain or the certificate-to-user mapping does not hold.
    /// </summary>
    [HttpPost("signed")]
    [RequestSizeLimit(20 * 1024 * 1024)]
    public async Task<IActionResult> RegisterSignedPlugin([FromBody] RegisterSignedPluginDto dto)
    {
        if (dto == null || string.IsNullOrWhiteSpace(dto.PackageBase64) || dto.Signature == null)
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "PackageBase64 and Signature are required."));

        byte[] package;
        try { package = Convert.FromBase64String(dto.PackageBase64); }
        catch (FormatException) { return BadRequest(new ApiError(ErrorCode.InvalidInput, "PackageBase64 is not valid Base64.")); }

        var userId = User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (string.IsNullOrEmpty(userId)) return Forbid();

        try
        {
            var bundle = await _pluginService.RegisterSignedPluginAsync(package, dto.Signature, userId);
            return CreatedAtAction(nameof(GetPlugin), new { id = bundle.Manifest.PluginId }, new
            {
                bundle.Manifest,
                // What the manifest's confinement level and capabilities mean on an agent (see POST inspect).
                Confinement = PluginConfinementSummary.Of(bundle.Manifest),
                UserSigner = bundle.UserSignature?.CertificateChainPem.Length > 0 ? "verified" : null,
                bundle.ServerSignature
            });
        }
        catch (PluginSignatureException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.PluginSignatureInvalid, ex.Message));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, ex.Message));
        }
        catch (SigningKeyUnavailableException ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ApiError(ErrorCode.SignatureVerificationFailed, ex.Message));
        }
        catch (System.Security.Cryptography.CryptographicException ex)
        {
            // The server's countersigning certificate could not be issued or loaded; nothing was stored.
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ApiError(ErrorCode.SignatureVerificationFailed,
                "Countersigning is unavailable: the server signing certificate could not be loaded. " + ex.Message));
        }
    }

    [HttpPost("{id}/push/agent/{clientPcId:guid}")]
    public async Task<IActionResult> PushToAgent(string id, Guid clientPcId)
    {
        Guid? commandId;
        try
        {
            commandId = await _pluginService.PushPluginToAgentAsync(id, clientPcId, AgentCommandSummaries.Actor(User));
        }
        catch (SigningKeyUnavailableException ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ApiError(ErrorCode.SignatureVerificationFailed, ex.Message));
        }
        if (commandId == null)
        {
            return NotFound(new ApiError(ErrorCode.ClientPcNotFound, $"Failed to push plugin '{id}': Plugin or target Agent not found."));
        }
        // CommandId: the queued INSTALL_PLUGIN command, as listed by GET api/v1/AgentCommand/{clientPcId}.
        return Ok(new { Message = $"Plugin '{id}' queued for deployment to agent {clientPcId}.", CommandId = commandId.Value });
    }

    [HttpPost("{id}/push/machine/{machineId:guid}")]
    public async Task<IActionResult> PushToMachine(string id, Guid machineId)
    {
        IReadOnlyList<Guid> commandIds;
        try
        {
            commandIds = await _pluginService.PushPluginToMachineAsync(id, machineId, AgentCommandSummaries.Actor(User));
        }
        catch (SigningKeyUnavailableException ex)
        {
            return StatusCode(StatusCodes.Status503ServiceUnavailable, new ApiError(ErrorCode.SignatureVerificationFailed, ex.Message));
        }
        if (commandIds.Count == 0)
        {
            return NotFound(new ApiError(ErrorCode.MachineNotFound, $"Failed to push plugin '{id}': Plugin or target Machine not found."));
        }
        // CommandIds: one queued INSTALL_PLUGIN command per client PC of the machine that could be targeted.
        return Ok(new { Message = $"Plugin '{id}' queued for deployment to machine {machineId}.", CommandIds = commandIds });
    }

    [HttpDelete("{id}")]
    public async Task<IActionResult> DeletePlugin(string id)
    {
        bool removed = await _pluginService.DeletePluginAsync(id);
        if (!removed)
        {
            return NotFound(new ApiError(ErrorCode.PluginNotFound, $"Plugin with ID '{id}' was not found."));
        }
        return NoContent();
    }
}
