using System.Globalization;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Caching;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;


/// <summary>
/// Controller providing aggregated plant overview telemetry, device counts,
/// active node uptime metrics, and recent security events for the command dashboard.
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
[PlatformModule(PlatformModuleId.Core)]
public class DashboardController : ControllerBase
{
    private readonly IControllerRepository _controllerRepository;
    private readonly IAssetRepository _assetRepository;
    private readonly IMaintenanceTicketRepository _ticketRepository;
    private readonly ICacheService _cache;
    private readonly ILogger<DashboardController> _logger;

    /// <summary>
    /// Initializes a new instance of <see cref="DashboardController"/>.
    /// </summary>
    /// <param name="controllerRepository">Repository for querying client PC controllers.</param>
    /// <param name="assetRepository">Repository for querying assets and authorized users.</param>
    /// <param name="ticketRepository">Repository for maintenance tickets and security audit events.</param>
    /// <param name="cache">Cache service for caching high-frequency dashboard telemetry.</param>
    /// <param name="logger">Structured logger instance.</param>
    public DashboardController(
        IControllerRepository controllerRepository,
        IAssetRepository assetRepository,
        IMaintenanceTicketRepository ticketRepository,
        ICacheService cache,
        ILogger<DashboardController> logger)
    {
        _controllerRepository = controllerRepository;
        _assetRepository = assetRepository;
        _ticketRepository = ticketRepository;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// Retrieves aggregated dashboard summary metrics, including client uptime percentage,
    /// active device counts, recent nodes, and security events. Cached for 30 seconds.
    /// </summary>
    /// <returns>Dashboard summary metrics DTO.</returns>
    [HttpGet]
    public async Task<ActionResult<DashboardDto>> GetDashboardData()
    {
        // Clients, tickets and agent events are tenant-filtered: one entry per tenant scope.
        var cacheKey = await _cache.TenantKeyAsync(HttpContext, CacheKeyFactory.Dashboard.Namespace, CacheKeyFactory.Dashboard.Metrics);
        var data = await _cache.GetOrSetAsync(cacheKey, async () =>
        {
            int totalUsers = await _assetRepository.GetAuthUsersCountAsync();
            int totalClients = await _controllerRepository.GetCountAsync();
            int activeClients = await _controllerRepository.GetActiveCountAsync(TimeSpan.FromMinutes(5));
            int pendingAlerts = await _ticketRepository.GetPendingAlertsCountAsync(TimeSpan.FromDays(1));

            double avgUptime = totalClients > 0 ? (double)activeClients / totalClients * 100 : 0;

            var recentClientsRaw = await _controllerRepository.GetRecentClientsAsync(5);
            var recentClients = recentClientsRaw.Select(c => new RecentClientDto
            {
                Id = c.Id,
                Hostname = c.Hostname ?? c.Name,
                Os = "Unknown",
                LastSeen = c.LastOnline.HasValue ? GetRelativeTime(c.LastOnline.Value) : "Never"
            }).ToList();

            var securityEventsRaw = await _ticketRepository.GetRecentAgentEventsAsync(10);
            var securityEvents = securityEventsRaw.Select(e => new AgentEventDto
            {
                Title = e.Source,
                Description = e.Message,
                Time = GetRelativeTime(new DateTimeOffset(e.Timestamp, TimeSpan.Zero)),
                Severity = e.Level.ToLower() switch
                {
                    "critical" => "high",
                    "error" => "high",
                    "warn" or "warning" => "medium",
                    _ => "low"
                }
            }).ToList();

            return new DashboardDto
            {
                Stats = new DashboardStatsDto
                {
                    TotalUsers = totalUsers.ToString(CultureInfo.InvariantCulture),
                    ActiveClients = activeClients.ToString(CultureInfo.InvariantCulture),
                    PendingAlerts = pendingAlerts.ToString(CultureInfo.InvariantCulture),
                    AvgUptime = $"{avgUptime:F0}%"
                },
                RecentClients = recentClients,
                SecurityEvents = securityEvents
            };
        }, TimeSpan.FromSeconds(30));

        return Ok(data);
    }

    private static string GetRelativeTime(DateTime dateTime)
    {
        var span = DateTime.UtcNow - dateTime.ToUniversalTime();
        if (span.TotalMinutes < 1) return "Just now";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m ago";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours}h ago";
        return $"{(int)span.TotalDays}d ago";
    }

    private static string GetRelativeTime(DateTimeOffset dateTimeOffset)
    {
        var span = DateTimeOffset.UtcNow - dateTimeOffset.ToUniversalTime();
        if (span.TotalMinutes < 1) return "Just now";
        if (span.TotalMinutes < 60) return $"{(int)span.TotalMinutes}m ago";
        if (span.TotalHours < 24) return $"{(int)span.TotalHours}h ago";
        return $"{(int)span.TotalDays}d ago";
    }
}
