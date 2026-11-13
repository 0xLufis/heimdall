namespace App.Backend.Api.Controllers.V1;

using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using App.Backend.Api.Security;
using App.Contracts.Configuration;
using App.Contracts.Security;
using App.Infrastructure.Repositories;
using App.Shared.Entities;
using App.Contracts.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Controller for inspecting diagnostic snapshots, verbose raw telemetry exports,
/// and development snapshot generation.
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
public class DiagnosticSnapshotController : ControllerBase
{
    /// <summary>Largest crash report body accepted (stack traces are truncated when stored).</summary>
    private const long MaxCrashReportBytes = 256 * 1024;
    /// <summary>Default and maximum page size of <c>GET crash-reports</c>.</summary>
    private const int DefaultCrashReportLimit = 50;
    private const int MaxCrashReportLimit = 200;

    private readonly IControllerRepository _repository;
    private readonly ILogger<DiagnosticSnapshotController> _logger;
    private readonly BackendFeatureFlags _featureFlags;
    private readonly IConfiguration? _configuration;
    private readonly IHostEnvironment? _environment;

    public DiagnosticSnapshotController(
        IControllerRepository repository,
        ILogger<DiagnosticSnapshotController> logger,
        BackendFeatureFlags? featureFlags = null,
        IConfiguration? configuration = null,
        IHostEnvironment? environment = null)
    {
        _repository = repository;
        _logger = logger;
        _featureFlags = featureFlags ?? new BackendFeatureFlags { EnableDevFeatures = true, EnableDebugFeatures = true };
        _configuration = configuration;
        _environment = environment;
    }

    /// <summary>Agent-to-backend HTTP calls carry <c>HEIMDALL_AGENT_KEY</c> in <see cref="AgentCredentials.HttpHeaderName"/> (same policy as MQTT).</summary>
    private bool IsAuthenticatedAgent(string? presentedKey)
        => AgentKeyPolicy.IsAccepted(
            _configuration?[AgentCredentials.KeyEnvironmentVariable],
            presentedKey,
            _environment?.IsDevelopmentOrTest() ?? false);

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

    /// <summary>
    /// Stores a post-mortem crash report an edge agent delivers after it restarts
    /// (<see cref="AgentCrashReport"/>, plus a Critical agent event for the matched client PC).
    /// Requires the agent key header; 401 otherwise.
    /// </summary>
    [HttpPost("crash-telemetry")]
    [AllowAnonymous]
    [RequestSizeLimit(MaxCrashReportBytes)]
    public async Task<IActionResult> IngestCrashTelemetry(
        [FromBody] App.Backend.Api.Dtos.CrashTelemetryReportDto report,
        [FromHeader(Name = AgentCredentials.HttpHeaderName)] string? agentKey)
    {
        if (!IsAuthenticatedAgent(agentKey))
        {
            _logger.LogWarning("Rejected crash telemetry for {MachineId} ({Hostname}): missing or invalid agent key.", report.MachineIdentifier, report.Hostname);
            return Unauthorized(new ApiError(ErrorCode.InvalidAgentKey, "A valid agent key is required."));
        }

        var stored = await _repository.AddCrashReportAsync(new AgentCrashReport
        {
            MachineIdentifier = report.MachineIdentifier,
            Hostname = report.Hostname,
            CrashedAtUtc = report.TimestampUtc,
            ExitCode = report.ExitCode,
            Reason = report.Reason,
            ExceptionType = report.ExceptionType,
            StackTrace = report.StackTrace,
            WorkingSetBytes = report.WorkingSetBytes,
            ThreadCount = report.ThreadCount,
            EnvironmentInfo = report.EnvironmentInfo
        });

        _logger.LogWarning(
            "Stored edge crash report {ReportId} for Machine {MachineId} ({Hostname}): ExitCode={ExitCode}, Reason={Reason}, Memory={MemoryMB}MB",
            stored.Id, report.MachineIdentifier, report.Hostname, report.ExitCode, report.Reason, report.WorkingSetBytes / (1024 * 1024));

        // The matched client PC is not echoed: the shared agent key would turn this into a lookup of other
        // organizations' client PC ids.
        return Ok(new
        {
            status = "Stored",
            id = stored.Id,
            receivedAtUtc = stored.ReceivedAtUtc
        });
    }

    /// <summary>
    /// Lists stored agent crash reports, newest first, for the caller's organisation
    /// (optionally one client PC or machine identifier).
    /// </summary>
    [HttpGet("crash-reports")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<ActionResult<List<AgentCrashReport>>> GetCrashReports(
        [FromQuery] Guid? clientPcId,
        [FromQuery] string? machineIdentifier,
        [FromQuery] int limit = DefaultCrashReportLimit)
    {
        int boundedLimit = Math.Clamp(limit, 1, MaxCrashReportLimit);
        return Ok(await _repository.GetCrashReportsAsync(clientPcId, machineIdentifier, boundedLimit));
    }

    /// <summary>
    /// Ingests real-time production recipe and configuration drift/change events from edge daemons.
    /// </summary>
    [HttpPost("recipe-changed")]
    [AllowAnonymous]
    public IActionResult IngestRecipeChangeEvent(
        [FromBody] App.Backend.Api.Dtos.RecipeChangedEventDto changeEvent,
        [FromHeader(Name = AgentCredentials.HttpHeaderName)] string? agentKey)
    {
        if (!IsAuthenticatedAgent(agentKey))
        {
            return Unauthorized(new ApiError(ErrorCode.InvalidAgentKey, "A valid agent key is required."));
        }

        _logger.LogInformation(
            "Production recipe change event recorded for Machine {MachineId}: File={FileName}, Type={ChangeType}, SHA256={Checksum}",
            changeEvent.MachineIdentifier, changeEvent.FileName, changeEvent.ChangeType, changeEvent.ChecksumSha256[..Math.Min(8, changeEvent.ChecksumSha256.Length)]);

        return Ok(new
        {
            status = "Logged",
            changeType = changeEvent.ChangeType,
            checksum = changeEvent.ChecksumSha256,
            recordedAtUtc = DateTimeOffset.UtcNow
        });
    }
}
