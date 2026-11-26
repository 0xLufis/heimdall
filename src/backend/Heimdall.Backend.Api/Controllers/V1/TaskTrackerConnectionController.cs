using System.Security.Cryptography;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services.TaskTracking;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// Connections to external task trackers (Jira Cloud / Data Center, generic REST trackers) of the caller's
/// organization. Tokens and webhook secrets are stored encrypted and never returned; the webhook secret is shown
/// once when it is generated (create) or rotated. Reading is open to maintenance roles (the link panel lists
/// connections); changes need functional-settings rights.
/// </summary>
[ApiController]
[Route("api/v1/integrations/task-trackers")]
[Authorize]
[PlatformModule(PlatformModuleId.Ticketing)]
public sealed class TaskTrackerConnectionController : ControllerBase
{
    private readonly AppDbContext _db;
    private readonly TicketTaskLinkService _links;
    private readonly OutboundAddressGuard _outbound;

    public TaskTrackerConnectionController(AppDbContext db, TicketTaskLinkService links, OutboundAddressGuard? outbound = null)
    {
        _db = db;
        _links = links;
        _outbound = outbound ?? new OutboundAddressGuard();
    }

    /// <summary>
    /// 400 when the connection points at an address the backend must not call (loopback, link-local, private networks
    /// the operator did not open; <see cref="OutboundAddressGuard"/>). The tracker client checks again at connect time,
    /// so a name that resolves elsewhere later is refused then.
    /// </summary>
    private async Task<string?> RefuseInternalTargetAsync(TaskTrackerConnection connection, CancellationToken cancellationToken)
    {
        foreach (var url in new[] { connection.BaseUrl, CredentialDestination(connection) })
        {
            if (await _outbound.CheckUrlAsync(url, cancellationToken) is { } refusal) return refusal;
        }
        return null;
    }

    [HttpGet]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<IReadOnlyList<TaskTrackerConnectionDto>>> List(CancellationToken cancellationToken)
    {
        var connections = await _db.TaskTrackerConnections.AsNoTracking().OrderBy(c => c.Name).ToListAsync(cancellationToken);
        var ids = connections.Select(c => (Guid?)c.Id).ToList();
        var counts = await _db.TicketTaskLinks.IgnoreQueryFilters().AsNoTracking()
            .Where(l => ids.Contains(l.ConnectionId))
            .GroupBy(l => l.ConnectionId!.Value)
            .Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(g => g.Key, g => g.Count, cancellationToken);
        return Ok(connections.Select(c => TaskTrackerConnectionDto.From(c, counts.GetValueOrDefault(c.Id))).ToList());
    }

    [HttpGet("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TaskTrackerConnectionDto>> Get(Guid id, CancellationToken cancellationToken)
    {
        var connection = await _db.TaskTrackerConnections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (connection == null) return ConnectionNotFound();
        var count = await _db.TicketTaskLinks.IgnoreQueryFilters().CountAsync(l => l.ConnectionId == id, cancellationToken);
        return Ok(TaskTrackerConnectionDto.From(connection, count));
    }

    /// <summary>Creates a connection; the answer carries the generated webhook secret once (<c>webhookSecret</c>).</summary>
    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.FunctionalSettingsManagement)]
    public async Task<ActionResult<object>> Create([FromBody] UpsertTaskTrackerConnectionRequest request, CancellationToken cancellationToken)
    {
        var scope = TenantScopeMiddleware.RequestScope(HttpContext);
        if (scope == TenantScopeMiddleware.NoOrganizationSentinel)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied,
                "Task tracker connections belong to an organization; select one first.", null));
        }
        // A platform administrator is unscoped (scope null): the connection still needs an owning organization,
        // otherwise no ticket could ever use it (links require the ticket's organization): the one named in the
        // request, else the session's active organization. Never a client header: the browser calls this directly.
        var organizationId = scope
            ?? (string.IsNullOrWhiteSpace(request.OrganizationId) ? null : request.OrganizationId.Trim())
            ?? TenantScopeMiddleware.SessionOrganization(User);
        if (organizationId == null)
        {
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField,
                "organizationId is required: task tracker connections belong to an organization.", null));
        }
        var connection = new TaskTrackerConnection
        {
            OrganizationId = organizationId,
            Provider = (request.Provider ?? TaskTrackerProviders.Jira).Trim().ToLowerInvariant(),
            CreatedBy = User.DisplayNameOrId(),
            WebhookSecret = NewSecret()
        };
        var error = Apply(connection, request, creating: true) ?? await RefuseInternalTargetAsync(connection, cancellationToken);
        if (error != null) return BadRequest(new ApiError(ErrorCode.InvalidInput, error, null));
        _db.TaskTrackerConnections.Add(connection);
        await _db.SaveChangesAsync(cancellationToken);
        return CreatedAtAction(nameof(Get), new { id = connection.Id }, new
        {
            connection = TaskTrackerConnectionDto.From(connection),
            webhookSecret = connection.WebhookSecret
        });
    }

    /// <summary>Edits a connection; a null token keeps the stored one, an empty string removes it.</summary>
    [HttpPut("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.FunctionalSettingsManagement)]
    public async Task<ActionResult<TaskTrackerConnectionDto>> Update(Guid id, [FromBody] UpsertTaskTrackerConnectionRequest request, CancellationToken cancellationToken)
    {
        var connection = await _db.TaskTrackerConnections.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (connection == null) return ConnectionNotFound();
        if (request.Provider != null && !string.Equals(request.Provider.Trim(), connection.Provider, StringComparison.OrdinalIgnoreCase))
        {
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "The provider of a connection cannot be changed; create a new connection.", null));
        }
        // The stored token is sent to wherever the connection points: repointing it must not carry the token along.
        var hadToken = !string.IsNullOrEmpty(connection.ApiToken);
        var destinationBefore = CredentialDestination(connection);
        var error = Apply(connection, request, creating: false) ?? await RefuseInternalTargetAsync(connection, cancellationToken);
        if (error != null) return BadRequest(new ApiError(ErrorCode.InvalidInput, error, null));
        if (hadToken && request.ApiToken == null
            && !string.Equals(destinationBefore, CredentialDestination(connection), StringComparison.OrdinalIgnoreCase))
        {
            // Nothing is saved: the changes above stay on the tracked entity of this request only.
            return BadRequest(new ApiError(ErrorCode.InvalidInput,
                "The connection would send its stored API token to another host: enter the API token again (apiToken), or send an empty one to remove it.", null));
        }
        // New settings or credentials: poll again soon and forget the old failure streak.
        connection.NextPollAt = null;
        connection.ConsecutiveFailures = 0;
        connection.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(TaskTrackerConnectionDto.From(connection));
    }

    /// <summary>Generates a new webhook secret (the old one stops working at once) and returns it once.</summary>
    [HttpPost("{id:guid}/webhook-secret")]
    [Authorize(Policy = AuthorizationPolicies.FunctionalSettingsManagement)]
    public async Task<ActionResult<TaskTrackerWebhookSecretDto>> RotateWebhookSecret(Guid id, CancellationToken cancellationToken)
    {
        var connection = await _db.TaskTrackerConnections.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (connection == null) return ConnectionNotFound();
        connection.WebhookSecret = NewSecret();
        connection.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
        return Ok(new TaskTrackerWebhookSecretDto(connection.Id, TaskTrackerConnectionDto.From(connection).WebhookPath, connection.WebhookSecret));
    }

    /// <summary>Checks the connection (credentials, or reading one task when <paramref name="key"/> is given).</summary>
    [HttpPost("{id:guid}/test")]
    [Authorize(Policy = AuthorizationPolicies.FunctionalSettingsManagement)]
    public async Task<ActionResult<TaskTrackerConnectionTestDto>> Test(Guid id, [FromQuery] string? key, CancellationToken cancellationToken)
    {
        var connection = await _db.TaskTrackerConnections.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (connection == null) return ConnectionNotFound();
        try
        {
            var provider = _links.ProviderFor(connection.Provider);
            if (!string.IsNullOrWhiteSpace(key))
            {
                var parsed = provider.ParseKey(connection, key) ?? key.Trim();
                var task = await provider.GetTaskAsync(connection, parsed, cancellationToken);
                // Only the key, a bounded and sanitised status and its category come back: the test must not turn the
                // backend into a reader of whatever JSON a URL answers (review r9 A-3).
                var status = TestStatus(task?.Status);
                return Ok(task == null
                    ? new TaskTrackerConnectionTestDto(false, $"{TestStatus(parsed)} was not found.", null)
                    : new TaskTrackerConnectionTestDto(true, $"Read {TestStatus(task.Key)}: {status ?? "no status"} ({task.StatusCategory}).",
                        new ExternalTaskSnapshotDto(TestStatus(task.Key) ?? string.Empty, null, null, status, task.StatusCategory, null, task.Url)));
            }
            return Ok(new TaskTrackerConnectionTestDto(true, await provider.TestAsync(connection, cancellationToken), null));
        }
        catch (TaskTrackerException ex)
        {
            return Ok(new TaskTrackerConnectionTestDto(false, ex.Message, null));
        }
        catch (TaskLinkException ex)
        {
            return Ok(new TaskTrackerConnectionTestDto(false, ex.Message, null));
        }
    }

    /// <summary>At most 64 printable characters of an upstream value (control characters dropped); null when empty.</summary>
    public static string? TestStatus(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var printable = new string(value.Where(c => !char.IsControl(c)).Take(64).ToArray()).Trim();
        return printable.Length == 0 ? null : printable;
    }

    /// <summary>Deletes a connection; 409 while tickets still link tasks through it (unlink them or disable the connection).</summary>
    [HttpDelete("{id:guid}")]
    [Authorize(Policy = AuthorizationPolicies.FunctionalSettingsManagement)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var connection = await _db.TaskTrackerConnections.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (connection == null) return ConnectionNotFound();
        var links = await _db.TicketTaskLinks.IgnoreQueryFilters().CountAsync(l => l.ConnectionId == id, cancellationToken);
        if (links > 0)
        {
            return Conflict(new ApiError(ErrorCode.InvalidInput,
                $"{links} ticket link(s) use this connection; unlink them or disable the connection instead.", null));
        }
        _db.TaskTrackerConnections.Remove(connection);
        await _db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// Where the connection's API token is sent: scheme, host and port of the base URL (Jira) or of the status URL
    /// (generic trackers, whose template may be absolute). Null when the connection has no usable URL.
    /// </summary>
    public static string? CredentialDestination(TaskTrackerConnection connection)
    {
        string? url = connection.BaseUrl;
        if (connection.Provider == TaskTrackerProviders.Generic)
        {
            try
            {
                var template = GenericTrackerSettings.Parse(connection.SettingsJson).StatusUrlTemplate;
                if (!string.IsNullOrWhiteSpace(template))
                {
                    url = template.Replace("{baseUrl}", connection.BaseUrl ?? string.Empty, StringComparison.Ordinal)
                        .Replace("{key}", "1", StringComparison.Ordinal);
                }
            }
            catch (TaskTrackerException)
            {
                // Unreadable settings: fall back to the base URL.
            }
        }
        return Uri.TryCreate(url?.Trim(), UriKind.Absolute, out var uri) ? uri.GetLeftPart(UriPartial.Authority) : null;
    }

    /// <summary>Copies the request onto the connection; returns an error message or null.</summary>
    public static string? Apply(TaskTrackerConnection connection, UpsertTaskTrackerConnectionRequest request, bool creating)
    {
        if (!TaskTrackerProviders.External.Contains(connection.Provider))
        {
            return $"provider must be one of: {string.Join(", ", TaskTrackerProviders.External)} (the built-in board needs no connection).";
        }
        if (request.Name != null || creating)
        {
            var name = request.Name?.Trim();
            if (string.IsNullOrEmpty(name) || name.Length > 128) return "name is required (at most 128 characters).";
            connection.Name = name;
        }
        if (request.Enabled != null) connection.Enabled = request.Enabled.Value;
        if (request.BaseUrl != null || creating)
        {
            if (!TaskTrackerHttp.TryNormalizeBaseUrl(request.BaseUrl, out var baseUrl))
            {
                // Generic trackers may use absolute URL templates only.
                if (connection.Provider == TaskTrackerProviders.Jira || !string.IsNullOrWhiteSpace(request.BaseUrl))
                {
                    return "baseUrl must be an absolute http(s) URL without query or credentials.";
                }
                baseUrl = string.Empty;
            }
            connection.BaseUrl = baseUrl.Length == 0 ? null : baseUrl;
        }
        if (connection.Provider == TaskTrackerProviders.Jira)
        {
            if (request.Deployment != null || creating)
            {
                var deployment = (request.Deployment ?? JiraDeployments.Cloud).Trim().ToLowerInvariant();
                if (deployment is not (JiraDeployments.Cloud or JiraDeployments.DataCenter)) return "deployment must be cloud or datacenter.";
                connection.Deployment = deployment;
            }
        }
        if (request.Username != null) connection.Username = string.IsNullOrWhiteSpace(request.Username) ? null : request.Username.Trim();
        if (request.ApiToken != null) connection.ApiToken = request.ApiToken.Length == 0 ? null : request.ApiToken.Trim();
        if (request.DefaultProjectKey != null) connection.DefaultProjectKey = string.IsNullOrWhiteSpace(request.DefaultProjectKey) ? null : request.DefaultProjectKey.Trim().ToUpperInvariant();
        if (request.DefaultIssueType != null) connection.DefaultIssueType = string.IsNullOrWhiteSpace(request.DefaultIssueType) ? null : request.DefaultIssueType.Trim();
        if (request.SettingsJson != null)
        {
            connection.SettingsJson = string.IsNullOrWhiteSpace(request.SettingsJson) ? null : request.SettingsJson;
        }
        if (connection.Provider == TaskTrackerProviders.Generic)
        {
            try
            {
                var settings = GenericTrackerSettings.Parse(connection.SettingsJson);
                if (string.IsNullOrWhiteSpace(settings.StatusUrlTemplate) || !settings.StatusUrlTemplate.Contains("{key}", StringComparison.Ordinal))
                {
                    return "settingsJson.statusUrlTemplate is required and must contain {key}.";
                }
                if (settings.StatusUrlTemplate.Contains("{baseUrl}", StringComparison.Ordinal) && string.IsNullOrEmpty(connection.BaseUrl))
                {
                    return "statusUrlTemplate uses {baseUrl}: set baseUrl.";
                }
            }
            catch (TaskTrackerException ex)
            {
                return ex.Message;
            }
        }
        if (connection.Provider == TaskTrackerProviders.Jira && connection.Deployment == JiraDeployments.Cloud
            && !string.IsNullOrEmpty(connection.ApiToken) && string.IsNullOrEmpty(connection.Username))
        {
            return "Jira Cloud needs the account e-mail (username) with the API token.";
        }
        if (request.AutoCloseTickets != null) connection.AutoCloseTickets = request.AutoCloseTickets.Value;
        if (request.PollIntervalSeconds != null)
        {
            if (request.PollIntervalSeconds < 60 || request.PollIntervalSeconds > 86400) return "pollIntervalSeconds must be between 60 and 86400.";
            connection.PollIntervalSeconds = request.PollIntervalSeconds.Value;
        }
        if (request.WebhooksEnabled != null) connection.WebhooksEnabled = request.WebhooksEnabled.Value;
        return null;
    }

    /// <summary>A 256-bit random secret (URL-safe base64).</summary>
    public static string NewSecret()
        => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private NotFoundObjectResult ConnectionNotFound() => NotFound(new ApiError(ErrorCode.EntityNotFound, "Task tracker connection was not found.", null));
}
