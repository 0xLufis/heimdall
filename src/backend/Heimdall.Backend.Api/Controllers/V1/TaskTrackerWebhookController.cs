using Heimdall.Backend.Api.Security.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Heimdall.Backend.Api.Services.TaskTracking;
using Heimdall.Shared.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// Inbound status webhooks of task trackers. No user session: the connection's shared secret authenticates the
/// call, as an HMAC-SHA256 signature of the body (<c>X-Hub-Signature-256</c> / <c>X-Hub-Signature</c>:
/// <c>sha256=&lt;hex&gt;</c>, as Jira Cloud and GitHub send it) or as the secret itself
/// (<c>X-Heimdall-Webhook-Token</c> or GitLab's <c>X-Gitlab-Token</c> header, or the <c>secret</c> query parameter for trackers that cannot set headers,
/// such as Jira Data Center). Fail closed in every environment: a connection without a secret, a disabled
/// connection or one without webhooks enabled refuses every delivery.
/// </summary>
[ApiController]
[Route("api/v1/integrations/task-trackers/webhooks")]
[PlatformModule(PlatformModuleId.Ticketing)]
public sealed class TaskTrackerWebhookController : ControllerBase
{
    /// <summary>Largest accepted delivery.</summary>
    public const int MaxBodyBytes = 1024 * 1024;

    private readonly AppDbContext _db;
    private readonly TicketTaskLinkService _links;
    private readonly ILogger<TaskTrackerWebhookController> _logger;

    public TaskTrackerWebhookController(AppDbContext db, TicketTaskLinkService links, ILogger<TaskTrackerWebhookController> logger)
    {
        _db = db;
        _links = links;
        _logger = logger;
    }

    [HttpPost("{connectionId:guid}")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Anonymous)]
    [RequestSizeLimit(MaxBodyBytes)]
    public async Task<IActionResult> Receive(Guid connectionId, [FromQuery(Name = "secret")] string? querySecret, CancellationToken cancellationToken)
    {
        var body = await ReadBodyAsync(cancellationToken);
        if (body == null) return StatusCode(StatusCodes.Status413PayloadTooLarge);

        var connection = await _db.TaskTrackerConnections.IgnoreQueryFilters().FirstOrDefaultAsync(c => c.Id == connectionId, cancellationToken);
        // Unknown, disabled and webhook-less connections answer alike, so a caller learns nothing about ids.
        if (connection == null || !connection.Enabled || !connection.WebhooksEnabled || string.IsNullOrEmpty(connection.WebhookSecret))
        {
            return Unauthorized(new { success = false, error = "Webhook not accepted." });
        }
        if (!Authenticate(connection.WebhookSecret, body, querySecret))
        {
            _logger.LogWarning("Task tracker webhook for {Connection} refused: missing or invalid secret / signature.", connection.Name);
            return Unauthorized(new { success = false, error = "Webhook not accepted." });
        }

        JsonDocument payload;
        try
        {
            payload = JsonDocument.Parse(body);
        }
        catch (JsonException)
        {
            return BadRequest(new { success = false, error = "The body is not JSON." });
        }

        using (payload)
        {
            IReadOnlyList<ExternalTaskSnapshot> snapshots;
            try
            {
                snapshots = _links.ProviderFor(connection.Provider).ParseWebhook(connection, payload.RootElement);
            }
            catch (TaskTrackerException ex)
            {
                return BadRequest(new { success = false, error = ex.Message });
            }
            connection.LastWebhookAt = DateTimeOffset.UtcNow;
            await _db.SaveChangesAsync(cancellationToken);
            int updated = snapshots.Count == 0 ? 0
                : await _links.ApplyFromConnectionAsync(connection, snapshots, $"{connection.Name} (webhook)", cancellationToken);
            return Ok(new { success = true, tasks = snapshots.Count, updatedLinks = updated });
        }
    }

    /// <summary>
    /// True when the delivery carries a valid HMAC-SHA256 signature of the body, or the secret itself (header or
    /// query). Comparisons are constant-time.
    /// </summary>
    [NonAction]
    public bool Authenticate(string secret, byte[] body, string? querySecret)
    {
        var signature = Request.Headers["X-Hub-Signature-256"].FirstOrDefault() ?? Request.Headers["X-Hub-Signature"].FirstOrDefault();
        if (!string.IsNullOrWhiteSpace(signature))
        {
            return VerifySignature(secret, body, signature);
        }
        var token = Request.Headers["X-Heimdall-Webhook-Token"].FirstOrDefault()
                    ?? Request.Headers["X-Gitlab-Token"].FirstOrDefault()
                    ?? querySecret;
        return !string.IsNullOrEmpty(token) && FixedTimeEquals(token, secret);
    }

    /// <summary>Checks <c>sha256=&lt;hex&gt;</c> against HMAC-SHA256(secret, body).</summary>
    public static bool VerifySignature(string secret, byte[] body, string signature)
    {
        var value = signature.Trim();
        if (!value.StartsWith("sha256=", StringComparison.OrdinalIgnoreCase)) return false;
        byte[] given;
        try
        {
            given = Convert.FromHexString(value["sha256=".Length..]);
        }
        catch (FormatException)
        {
            return false;
        }
        var expected = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), body);
        return CryptographicOperations.FixedTimeEquals(given, expected);
    }

    private static bool FixedTimeEquals(string a, string b)
        => CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(a), Encoding.UTF8.GetBytes(b));

    private async Task<byte[]?> ReadBodyAsync(CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int read;
        while ((read = await Request.Body.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaxBodyBytes) return null;
            await buffer.WriteAsync(chunk.AsMemory(0, read), cancellationToken);
        }
        return buffer.ToArray();
    }
}
