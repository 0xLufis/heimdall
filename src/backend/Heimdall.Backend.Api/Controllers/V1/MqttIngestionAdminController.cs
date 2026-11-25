using Heimdall.Backend.Api.Services.Mqtt;
using Heimdall.Contracts.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// State of the MQTT ingestion pipeline: broker connection, parallelism and backlog. Use it to see
/// whether ingestion keeps up (queue delay near zero) or skips samples (coalesced / dropped grow).
/// </summary>
[ApiController]
[Route("api/v1/admin/mqtt-ingestion")]
[Authorize(Policy = AuthorizationPolicies.SystemAdministration)]
[PlatformModule(PlatformModuleId.Core)]
public class MqttIngestionAdminController : ControllerBase
{
    private readonly IMqttIngestionService _ingestion;
    private readonly Heimdall.Backend.Api.Security.RateLimiting.RateLimitMonitor? _rateLimits;

    public MqttIngestionAdminController(IMqttIngestionService ingestion, Heimdall.Backend.Api.Security.RateLimiting.RateLimitMonitor? rateLimits = null)
    {
        _ingestion = ingestion;
        _rateLimits = rateLimits;
    }

    [HttpGet]
    public ActionResult Get()
    {
        var stats = _ingestion.GetIngestionStats();
        return Ok(new
        {
            connected = _ingestion.IsConnected,
            started = stats != null,
            parallelism = stats?.Parallelism,
            devices = stats?.Lanes,
            received = stats?.Received,
            processed = stats?.Processed,
            failed = stats?.Failed,
            coalesced = stats?.Coalesced,
            dropped = stats?.Dropped,
            overflowed = stats?.Overflowed,
            // Messages of devices over their rate limit, dropped before the queue (who: GET api/v1/admin/rate-limits).
            rateLimited = _rateLimits?.Total(Heimdall.Backend.Api.Security.RateLimiting.ReporterCategories.Mqtt) ?? 0,
            pending = stats?.Pending,
            pendingBytes = stats?.PendingBytes,
            lastQueueDelayMs = stats?.LastQueueDelay.TotalMilliseconds,
            maxQueueDelayMs = stats?.MaxQueueDelay.TotalMilliseconds,
        });
    }
}
