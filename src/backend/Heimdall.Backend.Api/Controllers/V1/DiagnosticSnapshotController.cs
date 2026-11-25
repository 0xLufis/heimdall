namespace Heimdall.Backend.Api.Controllers.V1;

using Heimdall.Backend.Api.Security.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using System;
using System.Threading.Tasks;
using System.Collections.Generic;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Entities;
using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>
/// Controller for diagnostic snapshots and crash reports. The raw dump (debug) and the snapshot seed (dev) exist
/// in dev builds only (<c>DiagnosticSnapshotController.Dev.cs</c>).
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
[PlatformModule(PlatformModuleId.Telemetry)]
public partial class DiagnosticSnapshotController : ControllerBase
{
    /// <summary>Largest crash report body accepted (stack traces are truncated when stored).</summary>
    private const long MaxCrashReportBytes = 256 * 1024;
    /// <summary>Default and maximum page size of <c>GET crash-reports</c>.</summary>
    private const int DefaultCrashReportLimit = 50;
    private const int MaxCrashReportLimit = 200;

    /// <summary>
    /// Why the agents' report endpoints stay available with the telemetry module off: an agent cannot know the
    /// installation's modules, and its outboxes keep a refused report and retry it (in order) forever, so a 503 would
    /// stall them. What they store stays readable once the module is enabled again.
    /// </summary>
    private const string AgentOutboxReason = "agent outboxes retry a refused report forever; agents cannot know the modules";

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
    /// Stores a post-mortem crash report an edge agent delivers after it restarts (<see cref="AgentCrashReport"/>,
    /// plus a Critical agent event) for the client PC whose machine identifier it names. Requires the agent key
    /// header (401). A report without a machine identifier is refused with 400 (the agent sets it aside); one whose
    /// identifier matches no client PC with 404, storing nothing: the agent keeps it and sends it again, so a crash
    /// before the agent's first report is stored once that report has registered the client PC.
    /// </summary>
    [HttpPost("crash-telemetry")]
    [AllowAnonymous]
    [PlatformModule(PlatformModuleId.Core, AgentOutboxReason)]
    [EnableRateLimiting(RateLimitPolicies.Reports)]
    [RequestSizeLimit(MaxCrashReportBytes)]
    public async Task<IActionResult> IngestCrashTelemetry(
        [FromBody] Heimdall.Contracts.Diagnostics.CrashTelemetryReportDto report,
        [FromHeader(Name = AgentCredentials.HttpHeaderName)] string? agentKey)
    {
        if (!IsAuthenticatedAgent(agentKey))
        {
            _logger.LogWarning("Rejected crash telemetry for {MachineId} ({Hostname}): missing or invalid agent key.", report.MachineIdentifier, report.Hostname);
            return Unauthorized(new ApiError(ErrorCode.InvalidAgentKey, "A valid agent key is required."));
        }
        if (string.IsNullOrWhiteSpace(report.MachineIdentifier))
        {
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "machineIdentifier is required: a crash report is stored for the client PC it names."));
        }
        // A crash-looping agent must not fill the crash report table: per machine identifier.
        if (this.ReporterLimitExceeded(ReporterCategories.CrashReport, report.MachineIdentifier) is { } limited) return limited;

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
        if (stored == null)
        {
            // Nothing stored: an organisation-less row would be visible to every tenant, and anyone holding the
            // shared agent key could write it.
            _logger.LogWarning("Refused crash telemetry for {MachineId} ({Hostname}): no client PC has this machine identifier.",
                report.MachineIdentifier, report.Hostname);
            return NotFound(new ApiError(ErrorCode.ClientPcNotFound,
                "No client PC has this machine identifier; the crash report was not stored. The agent sends it again after its first report has registered the client PC."));
        }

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
    [PlatformModule(PlatformModuleId.Core, AgentOutboxReason)]
    [EnableRateLimiting(RateLimitPolicies.Reports)]
    public IActionResult IngestRecipeChangeEvent(
        [FromBody] Heimdall.Contracts.Diagnostics.RecipeChangedEventDto changeEvent,
        [FromHeader(Name = AgentCredentials.HttpHeaderName)] string? agentKey)
    {
        if (!IsAuthenticatedAgent(agentKey))
        {
            return Unauthorized(new ApiError(ErrorCode.InvalidAgentKey, "A valid agent key is required."));
        }
        if (this.ReporterLimitExceeded(ReporterCategories.RecipeChange, changeEvent.MachineIdentifier) is { } limited) return limited;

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
