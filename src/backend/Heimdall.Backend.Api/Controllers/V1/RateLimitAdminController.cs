using Heimdall.Backend.Api.Security.RateLimiting;
using Heimdall.Contracts.Security;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// The rate limits in force and who is being throttled: callers of the limited HTTP endpoints (scope = policy:
/// <c>anonymous</c>, <c>auth</c>, <c>reports</c>, <c>workstation-identity</c>) and reporters on the ingestion paths (scope = <c>mqtt</c>,
/// <c>crash-report</c>, <c>recipe-change</c>, <c>kiosk-ticket</c>, <c>machine-ticket</c>, <c>kiosk-station-miss</c>, <c>kiosk-identity</c>). A reporter stays listed
/// for 15 minutes after its last rejection.
/// </summary>
[ApiController]
[Route("api/v1/admin/rate-limits")]
[Authorize(Policy = AuthorizationPolicies.SystemAdministration)]
[PlatformModule(PlatformModuleId.Core)]
public class RateLimitAdminController : ControllerBase
{
    private readonly RateLimitMonitor _monitor;
    private readonly HeimdallRateLimitOptions _options;

    public RateLimitAdminController(RateLimitMonitor monitor, IOptions<HeimdallRateLimitOptions> options)
    {
        _monitor = monitor;
        _options = options.Value;
    }

    [HttpGet]
    public ActionResult Get()
    {
        static object Limit(RateLimitWindow window) => new { permitLimit = window.Effective().Permits, windowSeconds = (int)window.Effective().Window.TotalSeconds };
        var throttled = _monitor.Snapshot();
        return Ok(new
        {
            enabled = _options.Enabled,
            limits = new Dictionary<string, object>
            {
                [RateLimitPolicies.Anonymous] = Limit(_options.Anonymous),
                [RateLimitPolicies.Auth] = Limit(_options.Auth),
                [RateLimitPolicies.Reports] = Limit(_options.Reports),
                [RateLimitPolicies.WorkstationIdentity] = Limit(_options.WorkstationIdentity),
                [ReporterCategories.Mqtt] = Limit(_options.Reporters.Mqtt),
                [ReporterCategories.CrashReport] = Limit(_options.Reporters.CrashReport),
                [ReporterCategories.RecipeChange] = Limit(_options.Reporters.RecipeChange),
                [ReporterCategories.KioskTicket] = Limit(_options.Reporters.KioskTicket),
                [ReporterCategories.MachineTicket] = Limit(_options.Reporters.MachineTicket),
                [ReporterCategories.KioskStationMiss] = Limit(_options.Reporters.KioskStationMiss),
                [ReporterCategories.KioskIdentity] = Limit(_options.Reporters.KioskIdentity)
            },
            throttled = throttled.Select(r => new
            {
                scope = r.Scope,
                reporter = r.Reporter,
                rejected = r.Rejected,
                firstRejectedAt = r.FirstRejectedAt,
                lastRejectedAt = r.LastRejectedAt
            })
        });
    }
}
