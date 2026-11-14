namespace App.Backend.Api.Controllers.V1;

using System;
using System.Linq;
using App.Backend.Api.Dtos;
using System.Threading.Tasks;
using App.Backend.Api.Security;
using App.Contracts.Security;
using App.Infrastructure.Security;
using App.Shared.Data;
using App.Shared.Entities;
using App.Contracts.Errors;
using App.Contracts.Sanitization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

/// <summary>
/// Queues signed commands for one agent. Every command is signed by the backend over its envelope
/// (type, target machine identifier, payload, issue time, expiry, nonce; <see cref="CommandEnvelope"/>).
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
public class AgentCommandController : ControllerBase
{
    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly ILogger<AgentCommandController> _logger;
    private readonly ICommandSigner _commandSigner;
    private readonly IAuthorizationService? _authorization;

    public AgentCommandController(
        IDbContextFactory<AppDbContext> dbContextFactory,
        ILogger<AgentCommandController> logger,
        ICommandSigner commandSigner,
        IAuthorizationService? authorization = null)
    {
        _dbContextFactory = dbContextFactory;
        _logger = logger;
        _commandSigner = commandSigner;
        _authorization = authorization;
    }

    /// <summary>503 answer when this environment has no signing key (agents would reject the command).</summary>
    private ObjectResult SigningUnavailable() => StatusCode(StatusCodes.Status503ServiceUnavailable,
        new ApiError(ErrorCode.SignatureVerificationFailed, "Command signing is unavailable: HEIMDALL_MASTER_PRIVATE_KEY is not configured."));

    [HttpPost("{clientPcId}/update-config")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<IActionResult> UpdateConfig(Guid clientPcId, [FromBody] AgentConfigUpdateDto? update)
    {
        if (update == null || update.Config == null)
        {
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "Configuration payload is required."));
        }

        var result = await QueueAsync(clientPcId, "UPDATE_CONFIG", System.Text.Json.JsonSerializer.Serialize(update.Config));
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

        // Anti-Stuxnet path sanitization: disallow traversal, null bytes, and dangerous extensions
        if (!PathSanitizer.TrySanitizePath(filePath, out var safePath, out var errorCode, disallowExecutables: true))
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
        App.Contracts.Plugins.PluginControlOperations.Start, App.Contracts.Plugins.PluginControlOperations.Stop,
        App.Contracts.Plugins.PluginControlOperations.Restart, App.Contracts.Plugins.PluginControlOperations.Rollback,
        App.Contracts.Plugins.PluginControlOperations.Configure, App.Contracts.Plugins.PluginControlOperations.Action
    };

    /// <summary>
    /// Queues a signed <c>PLUGIN_CONTROL</c> command: start / stop / restart a service plugin, roll a plugin back,
    /// change its settings (<c>enabled</c>, <c>configuration</c>) or invoke an action (e.g. the kiosk browser's
    /// <c>reload</c> / <c>navigate</c>). The agent validates the configuration against the plugin's schema.
    /// </summary>
    [HttpPost("{clientPcId}/plugin-control")]
    [Authorize(Policy = AuthorizationPolicies.EndpointConfigManagement)]
    public async Task<IActionResult> PluginControl(Guid clientPcId, [FromBody] App.Contracts.Plugins.PluginControlRequest? request)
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
        if (operation == App.Contracts.Plugins.PluginControlOperations.Action && string.IsNullOrWhiteSpace(request.ActionName))
        {
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "actionName is required for operation 'action'."));
        }

        var normalized = request with { PluginId = StringSanitizer.ToSafeToken(request.PluginId), Operation = operation };
        var payload = System.Text.Json.JsonSerializer.Serialize(normalized, new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        var result = await QueueAsync(clientPcId, "PLUGIN_CONTROL", payload);
        if (result is OkObjectResult)
        {
            _logger.LogInformation("Authorized user queued PLUGIN_CONTROL {Operation} for plugin {PluginId} on agent {ClientPcId}",
                operation, normalized.PluginId, clientPcId);
        }
        return result;
    }

    /// <summary>
    /// Signs and queues a command for <paramref name="clientPcId"/>: 503 without a signing key, 404 when
    /// the client PC does not exist or belongs to another organization than the caller's (platform
    /// administrators: any), 409 when it never reported a machine identifier to bind the envelope to.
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
            CreatedAt = DateTimeOffset.UtcNow
        }, clientPc.MachineIdentifier);

        dbContext.QueuedAgentCommands.Add(command);
        await dbContext.SaveChangesAsync();
        return Ok(new { Message = "Command queued successfully" });
    }
}

