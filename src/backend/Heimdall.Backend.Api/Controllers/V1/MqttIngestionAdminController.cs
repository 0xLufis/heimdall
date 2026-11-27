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
    private readonly IMqttBrokerService? _broker;
    private readonly IMqttDeviceAuthenticator? _deviceAuthenticator;

    public MqttIngestionAdminController(IMqttIngestionService ingestion, Heimdall.Backend.Api.Security.RateLimiting.RateLimitMonitor? rateLimits = null,
        IMqttBrokerService? broker = null, IMqttDeviceAuthenticator? deviceAuthenticator = null)
    {
        _ingestion = ingestion;
        _rateLimits = rateLimits;
        _broker = broker;
        _deviceAuthenticator = deviceAuthenticator;
    }

    /// <summary>Ingestion state, plus the broker's device authentication (fleet migration from the shared agent key to device certificates).</summary>
    [HttpGet]
    public async Task<ActionResult> Get(CancellationToken cancellationToken)
    {
        var stats = _ingestion.GetIngestionStats();
        var auth = _broker?.IsRunning == true ? _broker.DeviceAuthenticationStatus : null;
        MqttDevicePinCounts? pins = null;
        if (auth != null && _deviceAuthenticator != null)
        {
            try { pins = await _deviceAuthenticator.CountAsync(cancellationToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { pins = null; }
        }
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
            // Null with an external broker. sharedKeyDevicesRecent: client PCs online in the last recentDays days that never
            // connected with a device certificate; switch to CertificateOnly once it is 0.
            deviceAuthentication = auth == null ? null : new
            {
                mode = auth.Mode.ToString(),
                tlsListening = auth.TlsListening,
                tlsPort = auth.TlsPort,
                certificateSessions = auth.CertificateSessions,
                sharedKeySessions = auth.SharedKeySessions,
                sharedKeyDevicesSinceStart = auth.SharedKeyDevicesSinceStart,
                pinnedDevices = pins?.PinnedDevices,
                sharedKeyDevicesRecent = pins?.UnpinnedRecentDevices,
                recentDays = pins?.RecentDays,
                refusedConnections = auth.RefusedConnections,
                failedTlsHandshakes = auth.FailedTlsHandshakes,
            },
        });
    }
}
