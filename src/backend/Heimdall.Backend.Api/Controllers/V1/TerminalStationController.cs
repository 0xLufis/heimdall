using Heimdall.Backend.Api.Security.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.Pki;
using Heimdall.Contracts.Errors;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// Station view for kiosk terminals (no user session): only the BFF may call it (<see cref="BffServiceKey"/>),
/// and only for stations bound to the calling workstation, identified like
/// <see cref="TerminalTicketController"/> (client certificate or a BFF-verified client PC).
/// </summary>
[ApiController]
[Route("api/v1/terminal/stations")]
[AllowAnonymous]
[RequireBffServiceKey]
[EnableRateLimiting(RateLimitPolicies.Anonymous)]
[PlatformModule(PlatformModuleId.Core)]
public class TerminalStationController : ControllerBase
{
    /// <summary>Header carrying the workstation's client certificate (PEM, URL-encoded as reverse proxies forward it).</summary>
    public const string CertificateHeader = "X-Heimdall-Workstation-Certificate";
    /// <summary>Most recent tickets returned per station.</summary>
    public const int RecentTicketLimit = 20;

    /// <summary>Latest comments returned per ticket.</summary>
    public const int LatestCommentLimit = 3;

    private readonly AppDbContext _db;
    private readonly PkiService _pki;
    private readonly ICacheService? _cache;
    private readonly IConfiguration? _configuration;
    private readonly IStationFreshnessView? _freshnessView;
    private readonly ILogger<TerminalStationController>? _logger;

    public TerminalStationController(AppDbContext db, PkiService pki, ICacheService? cache = null, IConfiguration? configuration = null,
        IStationFreshnessView? freshnessView = null, ILogger<TerminalStationController>? logger = null)
    {
        _db = db;
        _pki = pki;
        _cache = cache;
        _configuration = configuration;
        _freshnessView = freshnessView;
        _logger = logger;
    }

    /// <summary>
    /// The station (<paramref name="key"/>: id or custom identifier), its latest real telemetry and its tickets. The
    /// workstation is <c>?clientPcId=</c> (verified by the BFF) or its certificate in <see cref="CertificateHeader"/>. The
    /// tickets are those the workstation's organisation may see (the station's when the workstation has none): its own and
    /// organisation-less ones, as the ticket query filter shows them to that organisation's users. A station shared by
    /// several organisations carries tickets of each; a workstation with neither organisation sees only shared tickets.
    /// At most <see cref="RecentTicketLimit"/>: the open ones first (line stops first, then newest first), then the newest
    /// closed ones, so an old open ticket never drops out because newer closed ones exist.
    /// </summary>
    [HttpGet("{key}")]
    public async Task<ActionResult<TerminalStationDto>> Get(string key, [FromQuery] Guid? clientPcId,
        [FromHeader(Name = CertificateHeader)] string? certificate, CancellationToken cancellationToken)
    {
        var pem = string.IsNullOrWhiteSpace(certificate) ? null : Uri.UnescapeDataString(certificate);
        var (workstation, error) = await TerminalWorkstation.ResolveAsync(this, _db, _pki, pem, clientPcId, cancellationToken);
        if (workstation == null) return error is UnauthorizedObjectResult ? MissLimited() ?? error : error!;

        var station = await TerminalWorkstation.BoundStationAsync(_db, workstation.Id, key, cancellationToken);
        if (station == null)
            return MissLimited() ?? StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied, "The station is not bound to this workstation."));

        var organization = workstation.OrganizationId ?? station.OrganizationId;
        var visible = _db.MaintenanceTickets.AsNoTracking().IgnoreQueryFilters()
            .Where(t => t.MachineId == station.Id && (t.OrganizationId == null || t.OrganizationId == organization));
        // The closed statuses are Resolved and Closed, as for the analytics' open-ticket counts and the escalation runner.
        var open = await SummariesAsync(visible.Where(t => t.Status != "Resolved" && t.Status != "Closed")
            .OrderByDescending(t => t.IsLineStop).ThenByDescending(t => t.CreatedAt), RecentTicketLimit, cancellationToken);
        var closed = open.Count < RecentTicketLimit
            ? await SummariesAsync(visible.Where(t => t.Status == "Resolved" || t.Status == "Closed")
                .OrderByDescending(t => t.CreatedAt), RecentTicketLimit - open.Count, cancellationToken)
            : new List<TerminalTicketSummaryDto>();

        var lineName = station.LineGroupId is { } lineGroupId
            ? await _db.MachineGroups.AsNoTracking().IgnoreQueryFilters().Where(g => g.Id == lineGroupId).Select(g => g.Name).FirstOrDefaultAsync(cancellationToken)
            : null;

        return Ok(new TerminalStationDto
        {
            Id = station.Id,
            Name = station.DisplayName ?? station.Name,
            CustomIdentifier = station.CustomIdentifier,
            Status = station.Status,
            OperationalState = station.OperationalState,
            WorkstationId = workstation.Id,
            WorkstationHostname = workstation.Hostname,
            MachineType = string.IsNullOrWhiteSpace(station.MachineType) ? null : station.MachineType,
            GroupId = string.IsNullOrWhiteSpace(station.GroupId) ? null : station.GroupId,
            LineGroupId = station.LineGroupId,
            LineName = string.IsNullOrWhiteSpace(lineName) ? null : lineName,
            Telemetry = await TelemetryAsync(station.Id, cancellationToken),
            RecentTickets = open.Concat(closed).ToList()
        });
    }

    private static Task<List<TerminalTicketSummaryDto>> SummariesAsync(IQueryable<MaintenanceTicket> tickets, int limit, CancellationToken cancellationToken) =>
        tickets.Take(limit)
            .Select(t => new TerminalTicketSummaryDto
            {
                Id = t.Id,
                TicketNumber = t.TicketNumber,
                Title = t.Title,
                Status = t.Status,
                Priority = t.Priority,
                IsLineStop = t.IsLineStop,
                AlarmCode = t.AlarmCode,
                AssignedTo = t.AssignedTo,
                CreatedAt = t.CreatedAt,
                Description = t.Description,
                IssueType = t.IssueType,
                CreatedBy = t.CreatedBy,
                ExternalOperatorName = t.ExternalOperatorName,
                QrScannedAt = t.QrScannedAt,
                StartedAt = t.StartedAt,
                ResolvedAt = t.ResolvedAt,
                LatestComments = t.Comments
                    .OrderByDescending(c => c.CreatedAt)
                    .Take(LatestCommentLimit)
                    .Select(c => new TerminalTicketCommentDto { Author = c.Author, Content = c.Content, CreatedAt = c.CreatedAt })
                    .ToList(),
                IsOpen = t.Status != "Resolved" && t.Status != "Closed"
            })
            .ToListAsync(cancellationToken);

    /// <summary>
    /// The station's telemetry snapshot (null without one) with the live state the analytics station endpoints give it:
    /// <see cref="StationFreshnessPolicy.Evaluate"/> over the same arrivals (the shared freshness view), the agent
    /// connections of the station's controllers and the configured freshness options.
    /// </summary>
    private async Task<TerminalStationTelemetryDto?> TelemetryAsync(Guid stationId, CancellationToken cancellationToken)
    {
        if (_cache == null) return null;
        StationTelemetrySnapshot? snapshot;
        try
        {
            snapshot = await _cache.GetAsync<StationTelemetrySnapshot>(StationTelemetryStore.Key(stationId));
        }
        catch (Exception ex)
        {
            // No snapshot readable: the kiosk shows "no data", never a guess.
            _logger?.LogWarning(ex, "Reading the telemetry snapshot of station {Station} failed", stationId);
            return null;
        }
        if (snapshot == null) return null;

        var arrivals = _freshnessView != null
            ? await _freshnessView.GetAsync(stationId, cancellationToken)
            : StationFreshnessTracker.Shared.Get(stationId);
        var controllers = (await _db.ClientPcs.AsNoTracking().IgnoreQueryFilters()
                .Where(c => c.StationControllers.Any(sc => sc.MachineId == stationId))
                .Select(c => c.SystemMetadata)
                .ToListAsync(cancellationToken))
            .Select(ControllerConnection.FromSystemMetadata)
            .ToList();
        var verdict = StationFreshnessPolicy.Evaluate(snapshot, arrivals, controllers, DateTimeOffset.UtcNow,
            StationFreshnessOptions.FromConfiguration(_configuration));

        return new TerminalStationTelemetryDto
        {
            State = verdict.LiveState,
            LastDataAt = verdict.LastDataAt,
            CycleTimeMs = snapshot.CycleTimeMs,
            SpindleRpm = snapshot.SpindleRpm,
            TemperatureC = snapshot.TemperatureC,
            VibrationMmS = snapshot.VibrationMmS,
            PowerKw = snapshot.PowerKw,
            TotalPartsProduced = snapshot.TotalPartsProduced,
            ScrapParts = snapshot.ScrapParts,
            Oee = snapshot.EffectiveOee
        };
    }
    /// <summary>
    /// Counts a refused lookup (401 unknown workstation / invalid certificate, 403 station not bound) against the
    /// client address the BFF forwarded (<see cref="RateLimitingSetup.KioskMissLimitExceeded"/>). The HTTP limit of this
    /// endpoint is per claimed workstation, so without this one address could try station keys and workstation ids
    /// without bound by changing the workstation it claims.
    /// </summary>
    private ObjectResult? MissLimited() => this.KioskMissLimitExceeded();
}

/// <summary>Workstation identification shared by the kiosk endpoints.</summary>
internal static class TerminalWorkstation
{
    public const int MaxCertificateLength = 20_000;

    /// <summary>The workstation from a client certificate, else from a BFF-verified client PC id; otherwise the refusal.</summary>
    public static async Task<(ClientPc? Workstation, ActionResult? Error)> ResolveAsync(ControllerBase controller, AppDbContext db, PkiService pki,
        string? certificatePem, Guid? clientPcId, CancellationToken cancellationToken)
    {
        Guid? id;
        if (!string.IsNullOrWhiteSpace(certificatePem))
        {
            if (certificatePem.Length > MaxCertificateLength)
                return (null, controller.BadRequest(new ApiError(ErrorCode.InvalidInput, "The certificate is too large.")));
            var identity = await pki.ResolveWorkstationAsync(certificatePem);
            if (!identity.Valid || identity.Computer == null)
                return (null, controller.Unauthorized(new ApiError(ErrorCode.CertificateInvalid, identity.Reason ?? identity.Status)));
            id = identity.Computer.ClientPcId;
        }
        else if (clientPcId is { } pcId)
        {
            id = pcId;
        }
        else
        {
            return (null, controller.BadRequest(new ApiError(ErrorCode.MissingRequiredField, "certificatePem or clientPcId is required.")));
        }

        var workstation = await db.ClientPcs.AsNoTracking().IgnoreQueryFilters().FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        return workstation == null
            ? (null, controller.Unauthorized(new ApiError(ErrorCode.ClientPcNotFound, "The workstation is not a registered controller.")))
            : (workstation, null);
    }

    /// <summary>The station bound to the workstation whose id or custom identifier is <paramref name="key"/>.</summary>
    public static async Task<Machine?> BoundStationAsync(AppDbContext db, Guid workstationId, string? key, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(key)) return null;
        var stations = await db.StationControllers.AsNoTracking().IgnoreQueryFilters()
            .Where(sc => sc.ClientPcId == workstationId)
            .Select(sc => sc.Machine!)
            .ToListAsync(cancellationToken);
        key = key.Trim();
        return stations.FirstOrDefault(m => string.Equals(m.Id.ToString(), key, StringComparison.OrdinalIgnoreCase)
                                            || string.Equals(m.CustomIdentifier, key, StringComparison.OrdinalIgnoreCase));
    }
}
