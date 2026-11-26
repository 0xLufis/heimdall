using Heimdall.Backend.Api.Security.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Claims;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

[ApiController]
[Route("api/v1/[controller]")]
[PlatformModule(PlatformModuleId.Core)]
public class CopiaController : ControllerBase
{
    /// <summary>Environment variable holding the HMAC secret Copia signs webhooks with.</summary>
    public const string WebhookSecretEnvironmentVariable = "COPIA_WEBHOOK_SECRET";

    private readonly ICopiaIntegrationService _copiaService;
    private readonly IHostEnvironment _environment;
    private readonly ILogger<CopiaController> _logger;

    public CopiaController(ICopiaIntegrationService copiaService, IHostEnvironment environment, ILogger<CopiaController> logger)
    {
        _copiaService = copiaService;
        _environment = environment;
        _logger = logger;
    }

    /// <summary>
    /// Lists all pending cloud sync items waiting for end-user personal API key authorization.
    /// </summary>
    [HttpGet("pending-syncs")]
    [Authorize(Policy = Heimdall.Contracts.Security.AuthorizationPolicies.EndpointConfigManagement)]
    public ActionResult<IEnumerable<PendingCloudSyncRecord>> GetPendingSyncs()
    {
        return Ok(_copiaService.GetPendingCloudSyncs());
    }

    /// <summary>
    /// Stage 1: Records an ADS change in the local Git repository using the 'heimdall-probe' service identity.
    /// Does not call Copia Cloud; queues a pending sync notification for an authorized engineer.
    /// </summary>
    [HttpPost("track-local")]
    [Authorize(Policy = Heimdall.Contracts.Security.AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<ActionResult<LocalPlcTrackingResult>> TrackLocalPlcChange(
        [FromBody] TrackLocalPlcRequest request,
        CancellationToken cancellationToken)
    {
        var result = await _copiaService.TrackLocalPlcChangeAsync(
            request.DeviceId,
            request.RepositoryPath,
            request.Branch ?? "main",
            request.ModifiedFiles ?? Array.Empty<string>(),
            request.CommitMessage,
            cancellationToken);

        return Ok(result);
    }

    /// <summary>
    /// Ingests a TwinCAT CurrentConfig.tnzip project archive from a PLC controller, extracts clean
    /// project structure, rebases onto the configured controller branch, records local commit,
    /// and generates a pending notification for the engineer to pull/push to Copia Cloud.
    /// </summary>
    [HttpPost("ingest-current-config")]
    [Authorize(Policy = Heimdall.Contracts.Security.AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<ActionResult<TwinCatExtractionResult>> IngestCurrentConfig(
        [FromForm] string deviceId,
        [FromForm] string? targetBranch,
        IFormFile file,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return BadRequest(new { error = "DeviceId is required." });
        }
        if (file == null || file.Length == 0)
        {
            return BadRequest(new { error = "A valid CurrentConfig.tnzip archive file must be uploaded." });
        }

        await using var stream = file.OpenReadStream();
        var result = await _copiaService.ExtractAndRebasePlcConfigAsync(deviceId, stream, targetBranch, cancellationToken);
        if (!result.Success)
        {
            return BadRequest(new { error = result.Error ?? "Failed to extract TwinCAT archive." });
        }

        return Ok(result);
    }

    /// <summary>
    /// Stage 2: Pulls/pushes the local Git repository into Copia Cloud using the user's personal API key.
    /// Enforces strict Copia EULA compliance by prohibiting user pooling or service accounts.
    /// </summary>
    [HttpPost("sync-cloud")]
    [Authorize(Policy = Heimdall.Contracts.Security.AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<ActionResult<CopiaCloudSyncResult>> SyncToCopiaCloud(
        [FromBody] SyncCloudRequest request,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.UserApiKey))
        {
            return BadRequest(new
            {
                error = "EULA Compliance Violation: A user-specific Copia API key must be provided. Automated service accounts or user pooling are prohibited by Copia licensing terms."
            });
        }

        // The licensed seat is the signed-in user's: the e-mail comes from the session only (security review r9 B-9).
        var userEmail = User.FindFirstValue(ClaimTypes.Email);
        if (string.IsNullOrWhiteSpace(userEmail))
        {
            return BadRequest(new { error = "A valid user email associated with a licensed Copia seat is required." });
        }

        var userName = User.Identity?.Name ?? userEmail;

        try
        {
            var result = await _copiaService.SyncLocalRepoToCopiaCloudAsync(
                request.SyncId,
                request.UserApiKey,
                userEmail,
                userName,
                cancellationToken);

            return Ok(result);
        }
        catch (InvalidOperationException ex)
        {
            return BadRequest(new { error = ex.Message });
        }
        catch (KeyNotFoundException ex)
        {
            return NotFound(new { error = ex.Message });
        }
    }

    /// <summary>
    /// Webhook receiver for Copia Cloud automated events (push, commit, PR).
    /// </summary>
    [HttpPost("webhook")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Anonymous)]
    public async Task<IActionResult> HandleWebhook(
        [FromHeader(Name = "X-Copia-Event")] string? eventType,
        [FromHeader(Name = "X-Copia-Signature-256")] string? signature,
        CancellationToken cancellationToken)
    {
        using var reader = new StreamReader(Request.Body);
        var jsonPayload = await reader.ReadToEndAsync(cancellationToken);
        var secret = Environment.GetEnvironmentVariable(WebhookSecretEnvironmentVariable);

        // Fail closed: without a secret only Development / Test accept unsigned webhooks.
        if (string.IsNullOrEmpty(secret))
        {
            if (!_environment.IsDevelopmentOrTest())
            {
                _logger.LogError("Copia webhook refused: {Variable} is not configured.", WebhookSecretEnvironmentVariable);
                return StatusCode(StatusCodes.Status503ServiceUnavailable, new { success = false, error = "Webhook secret is not configured." });
            }
            _logger.LogWarning("Copia webhook accepted without signature verification ({Variable} unset, {Environment}).",
                WebhookSecretEnvironmentVariable, _environment.EnvironmentName);
        }
        else if (string.IsNullOrEmpty(signature) || !_copiaService.VerifyWebhookSignature(jsonPayload, signature, secret))
        {
            _logger.LogWarning("Copia webhook refused: missing or invalid X-Copia-Signature-256.");
            return Unauthorized(new { success = false, error = "Missing or invalid webhook signature." });
        }

        var success = await _copiaService.ProcessWebhookAsync(
            eventType ?? "push",
            jsonPayload,
            signature,
            secret,
            cancellationToken);

        return success ? Ok(new { success = true }) : BadRequest(new { success = false });
    }
}

