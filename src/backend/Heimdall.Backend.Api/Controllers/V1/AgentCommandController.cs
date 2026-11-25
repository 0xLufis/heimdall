namespace Heimdall.Backend.Api.Controllers.V1;

using System;
using System.Linq;
using Heimdall.Backend.Api.Dtos;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Sanitization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Heimdall.Contracts.Configuration;

/// <summary>
/// Queues signed commands for one agent. Every command is signed by the backend over its envelope
/// (type, target machine identifier, payload, issue time, expiry, nonce; <see cref="CommandEnvelope"/>).
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[PlatformModule(PlatformModuleId.Core)]
public class AgentCommandController : ControllerBase
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ILogger<AgentCommandController> _logger;
    private readonly ICommandSigner _commandSigner;
    private readonly IAuthorizationService? _authorization;
    private readonly Heimdall.Backend.Api.Services.Pki.PkiService? _pki;

    /// <param name="dbContextFactory">Database.</param>
    /// <param name="logger">Logger.</param>
    /// <param name="commandSigner">Signs every queued command.</param>
    /// <param name="authorization">Tenant scope and system administration checks.</param>
    /// <param name="pki">The backend's trust bundle, which endpoint managers may send as <c>TrustedCaCertificatesPem</c>; without it they may not.</param>
    public AgentCommandController(
        IDbContextFactory<AppDbContext> dbContextFactory,
        ILogger<AgentCommandController> logger,
        ICommandSigner commandSigner,
        IAuthorizationService? authorization = null,
        Heimdall.Backend.Api.Services.Pki.PkiService? pki = null)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger;
        _commandSigner = commandSigner;
        _authorization = authorization;
        _pki = pki;
    }

    private async Task<bool> IsSystemAdministratorAsync() =>
        _authorization != null
            ? (await _authorization.AuthorizeAsync(User, AuthorizationPolicies.SystemAdministration)).Succeeded
            : User != null && HeimdallRoles.PlatformAdministration.Any(User.IsInRole);

    /// <summary>503 answer when this environment has no signing key (agents would reject the command).</summary>
    private ObjectResult SigningUnavailable() => StatusCode(StatusCodes.Status503ServiceUnavailable,
        new ApiError(ErrorCode.SignatureVerificationFailed, "Command signing is unavailable: HEIMDALL_MASTER_PRIVATE_KEY is not configured."));

    /// <summary>
    /// Queues a signed <c>UPDATE_CONFIG</c>: the agent merges the properties the configuration object names. An endpoint
    /// manager changes operational settings only (<see cref="AgentConfigUpdatePolicy.OperationalKeys"/>, and the trust
    /// bundle when it is exactly the backend's own); trust and transport anchors (server key, trusted CAs, backend URL,
    /// MQTT / TLS and authentication, plugin policy, directories, extension API, encryption) and unknown keys need
    /// system administration (403 naming them). 400 for a configuration that is not a JSON object.
    /// </summary>
    [HttpPost("{clientPcId}/update-config")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<IActionResult> UpdateConfig(Guid clientPcId, [FromBody] AgentConfigUpdateDto? update)
    {
        if (update == null || update.Config == null)
        {
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "Configuration payload is required."));
        }

        var payload = System.Text.Json.JsonSerializer.Serialize(update.Config);
        System.Text.Json.Nodes.JsonObject? config;
        try { config = System.Text.Json.Nodes.JsonNode.Parse(payload) as System.Text.Json.Nodes.JsonObject; }
        catch (System.Text.Json.JsonException) { config = null; }
        catch (ArgumentException) { config = null; } // duplicate property names
        if (config == null)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "The configuration must be a JSON object of agent settings."));
        }

        var trustBundle = _pki == null ? null : await _pki.GetTrustBundlePemAsync();
        var restricted = AgentConfigUpdatePolicy.RestrictedKeys(config, trustBundle);
        if (restricted.Count > 0 && !await IsSystemAdministratorAsync())
        {
            _logger.LogWarning("UPDATE_CONFIG for agent {ClientPcId} refused: {Keys} need system administration", clientPcId, string.Join(", ", restricted));
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                $"Only system administrators change these agent settings remotely (trust and transport anchors or unknown settings): {string.Join(", ", restricted)}."));
        }

        var result = await QueueAsync(clientPcId, "UPDATE_CONFIG", payload);
        if (result is OkObjectResult)
        {
            _logger.LogInformation("Authorized user queued UPDATE_CONFIG for agent {ClientPcId}", clientPcId);
        }
        return result;
    }

    [HttpPost("{clientPcId}/file-check")]
    [Authorize(Policy = AuthorizationPolicies.RemoteExecution)]
    public async Task<IActionResult> FileCheck(Guid clientPcId, [FromBody] string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "File path is required."));
        }

        // Anti-Stuxnet path checks: no traversal, null bytes, control characters or dangerous extensions. Syntax only: the
        // path is the agent's, which canonicalises it with its own platform's rules (a Windows path resolved on the Linux
        // backend became "/app/C:\..."); it is queued as given, trimmed.
        if (!PathSanitizer.TryValidatePathSyntax(filePath, out var safePath, out var errorCode, disallowExecutables: true))
        {
            _logger.LogWarning("FILE_CHECK command rejected by controller: path '{RawPath}' failed sanitization ({Code})", filePath, errorCode);
            return BadRequest(new ApiError(errorCode, $"File path failed security validation: {errorCode}"));
        }

        var result = await QueueAsync(clientPcId, "FILE_CHECK", safePath);
        if (result is OkObjectResult)
        {
            _logger.LogInformation("Authorized user queued FILE_CHECK for agent {ClientPcId} on path {Path}", clientPcId, safePath);
        }
        return result;
    }

    private static readonly string[] PluginControlOperationNames =
    {
        Heimdall.Contracts.Plugins.PluginControlOperations.Start, Heimdall.Contracts.Plugins.PluginControlOperations.Stop,
        Heimdall.Contracts.Plugins.PluginControlOperations.Restart, Heimdall.Contracts.Plugins.PluginControlOperations.Rollback,
        Heimdall.Contracts.Plugins.PluginControlOperations.Configure, Heimdall.Contracts.Plugins.PluginControlOperations.Action
    };

    /// <summary>
    /// Queues a signed <c>PLUGIN_CONTROL</c> command: start / stop / restart a service plugin, roll a plugin back,
    /// change its settings (<c>enabled</c>, <c>configuration</c>) or invoke an action (e.g. the kiosk browser's
    /// <c>reload</c> / <c>navigate</c>). The agent validates the configuration against the plugin's schema.
    /// </summary>
    [HttpPost("{clientPcId}/plugin-control")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<IActionResult> PluginControl(Guid clientPcId, [FromBody] Heimdall.Contracts.Plugins.PluginControlRequest? request)
    {
        if (request == null || string.IsNullOrWhiteSpace(request.PluginId) || string.IsNullOrWhiteSpace(request.Operation))
        {
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "pluginId and operation are required."));
        }
        string operation = request.Operation.Trim().ToLowerInvariant();
        if (!PluginControlOperationNames.Contains(operation))
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, $"operation must be one of {string.Join(", ", PluginControlOperationNames)}."));
        }
        if (operation == Heimdall.Contracts.Plugins.PluginControlOperations.Action && string.IsNullOrWhiteSpace(request.ActionName))
        {
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "actionName is required for operation 'action'."));
        }

        // The agent names directories after the id, and refuses anything that is not a plugin id: say so here.
        if (Heimdall.Contracts.Plugins.PluginIds.Canonicalize(request.PluginId) is not { } pluginId)
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput,
                Heimdall.Contracts.Plugins.PluginIds.Problem(request.PluginId.Trim().ToLowerInvariant()) ?? "pluginId is not a plugin id."));
        }

        var normalized = request with { PluginId = pluginId, Operation = operation };
        var payload = System.Text.Json.JsonSerializer.Serialize(normalized, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var result = await QueueAsync(clientPcId, "PLUGIN_CONTROL", payload);
        if (result is OkObjectResult)
        {
            _logger.LogInformation("Authorized user queued PLUGIN_CONTROL {Operation} for plugin {PluginId} on agent {ClientPcId}",
                operation, normalized.PluginId, clientPcId);
        }
        return result;
    }

    /// <summary>Most commands one <see cref="List"/> call returns.</summary>
    public const int MaxListedCommands = 200;

    /// <summary>
    /// The client PC's queued and past commands, newest first, without payloads and signatures (they can
    /// carry secrets). <paramref name="status"/>: <c>queued</c> (waiting for the agent's next report),
    /// <c>delivered</c> (handed to the agent), <c>failed</c> (expired before the agent fetched it),
    /// <c>completed</c> (always empty today: agents do not acknowledge commands) or <c>all</c> (default);
    /// <paramref name="limit"/> 1-<see cref="MaxListedCommands"/> (default 50). Same policy as queuing a
    /// configuration command; 404 when the client PC does not exist or belongs to another organization.
    /// </summary>
    [HttpGet("{clientPcId:guid}")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<IActionResult> List(Guid clientPcId, [FromQuery] string? status = null, [FromQuery] int limit = 50)
    {
        var wanted = string.IsNullOrWhiteSpace(status) ? "all" : status.Trim().ToLowerInvariant();
        if (wanted is not ("all" or AgentCommandSummaries.Queued or AgentCommandSummaries.Delivered or AgentCommandSummaries.Completed or AgentCommandSummaries.Failed))
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "status must be one of queued, delivered, completed, failed, all."));
        }

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync();
        var clientPc = await dbContext.ClientPcs.AsNoTracking().IgnoreQueryFilters()
            .Where(p => p.Id == clientPcId).Select(p => new { p.OrganizationId }).FirstOrDefaultAsync();
        var scope = _authorization == null ? null : await TenantScopeMiddleware.ResolveScopeAsync(User, _authorization);
        if (clientPc == null || (scope != null && clientPc.OrganizationId != scope))
        {
            return NotFound(new ApiError(ErrorCode.ClientPcNotFound, $"Client PC {clientPcId} was not found."));
        }

        var now = DateTimeOffset.UtcNow;
        // Commands carry the organization the PC had when they were queued: after a PC changed hands the new
        // organization does not see the previous one's commands.
        var query = dbContext.QueuedAgentCommands.AsNoTracking().IgnoreQueryFilters()
            .Where(c => c.ClientPcId == clientPcId && (scope == null || c.OrganizationId == null || c.OrganizationId == scope));
        query = wanted switch
        {
            AgentCommandSummaries.Queued => query.Where(c => !c.IsProcessed && (c.ExpiresAt == null || c.ExpiresAt > now)),
            AgentCommandSummaries.Delivered => query.Where(c => c.IsProcessed && (c.Result == null || (c.Result != QueuedAgentCommand.ExpiredResult
                && !c.Result.StartsWith(QueuedAgentCommand.FailedResultPrefix) && !c.Result.StartsWith(QueuedAgentCommand.CompletedResultPrefix)))),
            AgentCommandSummaries.Failed => query.Where(c => c.IsProcessed
                ? c.Result == QueuedAgentCommand.ExpiredResult || c.Result!.StartsWith(QueuedAgentCommand.FailedResultPrefix)
                : c.ExpiresAt != null && c.ExpiresAt <= now),
            AgentCommandSummaries.Completed => query.Where(c => c.IsProcessed && c.Result!.StartsWith(QueuedAgentCommand.CompletedResultPrefix)),
            _ => query
        };

        // Projected: never the whole payload (an INSTALL_PLUGIN carries a plugin bundle), only its first characters for
        // the summary, cut in SQL.
        var rows = await query.OrderByDescending(c => c.CreatedAt).ThenByDescending(c => c.Id)
            .Take(Math.Clamp(limit, 1, MaxListedCommands))
            .Select(c => new
            {
                c.Id,
                c.Type,
                c.CreatedAt,
                c.CreatedBy,
                c.IsProcessed,
                c.ExpiresAt,
                c.DeliveredAt,
                c.Result,
                PayloadHead = c.Payload.Length > AgentCommandSummaries.SummaryPayloadLength
                    ? c.Payload.Substring(0, AgentCommandSummaries.SummaryPayloadLength) : c.Payload,
                PayloadTruncated = c.Payload.Length > AgentCommandSummaries.SummaryPayloadLength
            })
            .ToListAsync();
        return Ok(new AgentCommandListDto
        {
            Items = rows.Select(c => AgentCommandSummaries.ToListItem(new AgentCommandSummaries.ListRow(c.Id, c.Type, c.CreatedAt, c.CreatedBy,
                c.IsProcessed, c.ExpiresAt, c.DeliveredAt, c.Result, c.PayloadHead, c.PayloadTruncated), now)).ToList()
        });
    }

    /// <summary>
    /// Signs and queues a command for <paramref name="clientPcId"/>: 503 without a signing key, 404 when
    /// the client PC does not exist or belongs to another organization than the caller's (platform
    /// administrators: any), 403 for a PC without an organisation unless the caller has <c>SystemAdministration</c>
    /// (<see cref="OrganizationlessClientPcControl"/>), 409 when it never reported a machine identifier to bind the envelope to.
    /// </summary>
    private async Task<IActionResult> QueueAsync(Guid clientPcId, string type, string payload)
    {
        if (!_commandSigner.CanSign) return SigningUnavailable();

        await using var dbContext = await _dbContextFactory.CreateDbContextAsync();
        var clientPc = await dbContext.ClientPcs.AsNoTracking().FirstOrDefaultAsync(p => p.Id == clientPcId);
        var scope = _authorization == null ? null : await TenantScopeMiddleware.ResolveScopeAsync(User, _authorization);
        if (clientPc == null || (scope != null && clientPc.OrganizationId != scope))
        {
            return NotFound(new ApiError(ErrorCode.ClientPcNotFound, $"Client PC {clientPcId} was not found."));
        }
        if (!await OrganizationlessClientPcControl.MayControlAsync(User, _authorization, clientPc.OrganizationId))
        {
            _logger.LogWarning("Refused {Type} for client PC {ClientPcId} without an organisation: {User} is not a system administrator",
                type, clientPcId, User?.Identity?.Name ?? "unknown");
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied, OrganizationlessClientPcControl.RefusalMessage));
        }
        if (string.IsNullOrWhiteSpace(clientPc.MachineIdentifier))
        {
            return Conflict(new ApiError(ErrorCode.InvalidInput,
                "The client PC has not reported a machine identifier yet; the command cannot be bound to it."));
        }

        // Signed by the backend: a client-supplied signature is not accepted.
        var command = _commandSigner.Sign(new QueuedAgentCommand
        {
            ClientPcId = clientPcId,
            OrganizationId = clientPc.OrganizationId,
            Type = type,
            Payload = payload,
            CreatedBy = AgentCommandSummaries.Actor(User),
            CreatedAt = DateTimeOffset.UtcNow
        }, clientPc.MachineIdentifier);

        dbContext.QueuedAgentCommands.Add(command);
        await dbContext.SaveChangesAsync();
        return Ok(new { Message = "Command queued successfully" });
    }
}

