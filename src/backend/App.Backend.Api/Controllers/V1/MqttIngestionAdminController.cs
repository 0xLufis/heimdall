using App.Backend.Api.Services.Mqtt;
using App.Contracts.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace App.Backend.Api.Controllers.V1;

/// <summary>
/// State of the MQTT ingestion pipeline: broker connection, parallelism and backlog. Use it to see
/// whether ingestion keeps up (queue delay near zero) or skips samples (coalesced / dropped grow).
/// </summary>
[ApiController]
[Route("api/v1/admin/mqtt-ingestion")]
[Authorize(Policy = AuthorizationPolicies.SystemAdministration)]
public class MqttIngestionAdminController : ControllerBase
{
    private readonly IMqttIngestionService _ingestion;

    public MqttIngestionAdminController(IMqttIngestionService ingestion) => _ingestion = ingestion;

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
            pending = stats?.Pending,
            pendingBytes = stats?.PendingBytes,
            lastQueueDelayMs = stats?.LastQueueDelay.TotalMilliseconds,
            maxQueueDelayMs = stats?.MaxQueueDelay.TotalMilliseconds,
        });
    }
}
