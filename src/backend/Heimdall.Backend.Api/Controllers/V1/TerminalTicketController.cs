using Heimdall.Backend.Api.Security.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services;
using Heimdall.Backend.Api.Services.Pki;
using Heimdall.Contracts.Caching;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Contracts.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// Ticket creation for kiosk terminals, which have no user session. Only the BFF may call it
/// (<see cref="BffServiceKey"/>); the workstation is identified by its client certificate (validated
/// against the trust store and mapped to a controller) or, for token-authenticated kiosks, by the
/// client PC the BFF verified. Tickets can only be raised for stations bound to that workstation.
/// </summary>
[ApiController]
[Route("api/v1/terminal/tickets")]
[AllowAnonymous]
[RequireBffServiceKey]
[EnableRateLimiting(RateLimitPolicies.Reports)]
[PlatformModule(PlatformModuleId.Ticketing)]
public class TerminalTicketController : ControllerBase
{
    private static readonly string[] Priorities = { "Low", "Medium", "High", "Critical" };
    private const int MaxTitleLength = 255;
    private const int MaxTextLength = 4000;

    private readonly IMaintenanceTicketRepository _tickets;
    private readonly AppDbContext _db;
    private readonly PkiService _pki;
    private readonly IHubContext<MaintenanceHub, IMaintenanceClient> _hub;
    private readonly ICacheService _cache;
    private readonly ILogger<TerminalTicketController> _logger;

    public TerminalTicketController(IMaintenanceTicketRepository tickets, AppDbContext db, PkiService pki,
        IHubContext<MaintenanceHub, IMaintenanceClient> hub, ICacheService cache, ILogger<TerminalTicketController> logger)
    {
        _tickets = tickets;
        _db = db;
        _pki = pki;
        _hub = hub;
        _cache = cache;
        _logger = logger;
    }

    /// <summary>
    /// Raises a ticket for a station bound to the workstation. With an <c>Idempotency-Key</c> header (1 to 128 printable
    /// ASCII characters, else 400) a repeat of the same workstation within 10 minutes creates nothing and answers with the
    /// first request's ticket (<see cref="IdempotentCreation"/>): the kiosk keeps its key when the operator retries a
    /// dispatch whose answer timed out.
    /// </summary>
    [HttpPost]
    public async Task<ActionResult<MaintenanceTicket>> Create([FromBody] TerminalTicketRequestDto request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.StationId))
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "stationId is required."));
        if (!IdempotentCreation.TryRead(HttpContext?.Request, out var idempotencyKey)) return IdempotentCreation.InvalidKey(this);

        // 1. The workstation (client certificate, or the client PC the BFF verified).
        var (workstation, error) = await TerminalWorkstation.ResolveAsync(this, _db, _pki, request.CertificatePem, request.ClientPcId, cancellationToken);
        if (workstation == null) return error!;
        // A kiosk stuck in a submit loop is cut off per workstation (the BFF's address is every kiosk's).
        if (this.ReporterLimitExceeded(ReporterCategories.KioskTicket, workstation.Id.ToString("D")) is { } limited) return limited;

        if (idempotencyKey == null) return await CreateForWorkstationAsync(request, workstation, cancellationToken);
        return await IdempotentCreation.RunAsync(_cache, this, $"workstation:{workstation.Id:D}", idempotencyKey,
            async () =>
            {
                var result = await CreateForWorkstationAsync(request, workstation, cancellationToken);
                return (result.Result!, result.Result is ObjectResult { StatusCode: StatusCodes.Status201Created, Value: MaintenanceTicket created } ? created.Id : null);
            },
            async id => await _tickets.GetByIdAsync(id) is { } existing ? StatusCode(StatusCodes.Status201Created, existing) : null);
    }

    private async Task<ActionResult<MaintenanceTicket>> CreateForWorkstationAsync(TerminalTicketRequestDto request, ClientPc workstation, CancellationToken cancellationToken)
    {
        // 2. The station, bound to that workstation.
        var key = request.StationId.Trim();
        var station = await TerminalWorkstation.BoundStationAsync(_db, workstation.Id, key, cancellationToken);
        if (station == null)
        {
            _logger.LogWarning("Terminal {Workstation} tried to raise a ticket for station {Station}, which is not bound to it.", workstation.Hostname, key);
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied, "The station is not bound to this workstation."));
        }

        // 3. The ticket (no client-chosen ids, status, assignee or SLA).
        var priority = Priorities.FirstOrDefault(p => string.Equals(p, request.Priority?.Trim(), StringComparison.OrdinalIgnoreCase))
                       ?? (request.IsLineStop ? "Critical" : "High");
        var errorCode = Clip(request.ErrorCode, 64)
                        ?? request.ErrorNumber?.ToString(System.Globalization.CultureInfo.InvariantCulture)
                        ?? "ERR-GENERAL";
        var category = Clip(request.Category, 64) ?? "Mechanical";
        var stationName = station.DisplayName ?? station.Name;
        var ticket = new MaintenanceTicket
        {
            Title = Clip(request.Title, MaxTitleLength) ?? $"[{errorCode}] {category} issue reported from terminal",
            Description = Clip(request.Description, MaxTextLength) ?? $"Terminal issue report {errorCode} at {stationName}.",
            Status = "Open",
            Priority = priority,
            IsLineStop = request.IsLineStop,
            OriginatorType = "TerminalKiosk",
            IssueType = "Maintenance",
            MachineId = station.Id,
            ClientPcId = workstation.Id,
            OrganizationId = station.OrganizationId,
            AlarmCode = errorCode,
            // Resolved to the error definition version by the repository (ErrorCodeResolver).
            ReportedErrorNumber = request.ErrorNumber,
            ReportedCatalogRevision = request.CatalogVersion,
            ReportedErrorVersion = request.ErrorVersion,
            ExternalOperatorName = Clip(request.OperatorName, 255),
            Tags = string.Join(',', new[] { "TerminalKiosk", errorCode, category }),
            CreatedBy = $"terminal:{workstation.Hostname ?? workstation.Name}",
            CreatedAt = DateTimeOffset.UtcNow
        };
        var created = await _tickets.CreateAsync(ticket);
        await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Tickets.Namespace);
        await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Dashboard.Namespace);
        await MaintenanceHubGroups.ForOrganization(_hub.Clients, created.OrganizationId).TicketCreated(created);
        _logger.LogInformation("Terminal {Workstation} raised ticket {Ticket} for station {Station}.", workstation.Hostname, created.Id, station.Id);
        return StatusCode(StatusCodes.Status201Created, created);
    }

    private static string? Clip(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null : Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(value.Trim(), max);
}
