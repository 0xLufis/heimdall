using App.Backend.Api.Security.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using App.Backend.Api.Dtos;
using App.Backend.Api.Security;
using App.Backend.Api.Services.Pki;
using App.Contracts.Errors;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace App.Backend.Api.Controllers.V1;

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
public class TerminalStationController : ControllerBase
{
    /// <summary>Header carrying the workstation's client certificate (PEM, URL-encoded as reverse proxies forward it).</summary>
    public const string CertificateHeader = "X-Heimdall-Workstation-Certificate";
    /// <summary>Most recent tickets returned per station.</summary>
    public const int RecentTicketLimit = 20;

    private readonly AppDbContext _db;
    private readonly PkiService _pki;

    public TerminalStationController(AppDbContext db, PkiService pki)
    {
        _db = db;
        _pki = pki;
    }

    /// <summary>
    /// The station (<paramref name="key"/>: id or custom identifier) and its most recent tickets. The workstation is
    /// <c>?clientPcId=</c> (verified by the BFF) or its certificate in <see cref="CertificateHeader"/>. The tickets are
    /// those the workstation's organisation may see (the station's when the workstation has none): its own and
    /// organisation-less ones, as the ticket query filter shows them to that organisation's users. A station shared by
    /// several organisations carries tickets of each; a workstation with neither organisation sees only shared tickets.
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
        var tickets = await _db.MaintenanceTickets.AsNoTracking().IgnoreQueryFilters()
            .Where(t => t.MachineId == station.Id && (t.OrganizationId == null || t.OrganizationId == organization))
            .OrderByDescending(t => t.CreatedAt)
            .Take(RecentTicketLimit)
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
                CreatedAt = t.CreatedAt
            })
            .ToListAsync(cancellationToken);

        return Ok(new TerminalStationDto
        {
            Id = station.Id,
            Name = station.DisplayName ?? station.Name,
            CustomIdentifier = station.CustomIdentifier,
            Status = station.Status,
            OperationalState = station.OperationalState,
            WorkstationId = workstation.Id,
            WorkstationHostname = workstation.Hostname,
            RecentTickets = tickets
        });
    }
    /// <summary>
    /// Counts a refused lookup (401 unknown workstation / invalid certificate, 403 station not bound) against the
    /// client address the BFF forwarded and returns the 429 to answer with once that address is over
    /// <see cref="ReporterRateLimits.KioskStationMiss"/>; null otherwise. The HTTP limit of this endpoint is per
    /// claimed workstation, so without this one address could try station keys and workstation ids without bound by
    /// changing the workstation it claims. Not counted when no trusted proxy forwarded a client address
    /// (<see cref="RateLimitCaller.TryForwardedClientAddress"/>): the BFF's address would stand for every kiosk.
    /// </summary>
    private ObjectResult? MissLimited()
    {
        var options = HttpContext?.RequestServices?.GetService<IOptions<HeimdallRateLimitOptions>>()?.Value;
        if (options == null || !RateLimitCaller.TryForwardedClientAddress(HttpContext!, options, out var address)) return null;
        return this.ReporterLimitExceeded(ReporterCategories.KioskStationMiss, address);
    }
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
