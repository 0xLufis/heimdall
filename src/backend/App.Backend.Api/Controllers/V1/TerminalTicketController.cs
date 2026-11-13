using App.Backend.Api.Hubs;
using App.Backend.Api.Security;
using App.Backend.Api.Services;
using App.Backend.Api.Services.Pki;
using App.Contracts.Caching;
using App.Infrastructure.Repositories;
using App.Shared.Data;
using App.Shared.Entities;
using App.Contracts.Errors;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace App.Backend.Api.Controllers.V1;

/// <summary>Body of <c>POST api/v1/terminal/tickets</c>.</summary>
public sealed class TerminalTicketRequestDto
{
    /// <summary>Workstation certificate the trusted proxy verified (preferred): re-validated here against the trust store.</summary>
    public string? CertificatePem { get; set; }
    /// <summary>Workstation the BFF authenticated by its workstation token (used without a certificate).</summary>
    public Guid? ClientPcId { get; set; }
    /// <summary>Station id or custom identifier; must be bound to the workstation.</summary>
    public string StationId { get; set; } = string.Empty;
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Category { get; set; }
    public string? ErrorCode { get; set; }
    /// <summary>Low, Medium, High or Critical (default High; Critical for a line stop).</summary>
    public string? Priority { get; set; }
    public bool IsLineStop { get; set; }
    /// <summary>Operator name or badge typed at the kiosk (informational).</summary>
    public string? OperatorName { get; set; }
}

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

    [HttpPost]
    public async Task<ActionResult<MaintenanceTicket>> Create([FromBody] TerminalTicketRequestDto request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.StationId))
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "stationId is required."));

        // 1. The workstation.
        ClientPc? workstation;
        if (!string.IsNullOrWhiteSpace(request.CertificatePem))
        {
            if (request.CertificatePem.Length > 20_000) return BadRequest(new ApiError(ErrorCode.InvalidInput, "certificatePem is too large."));
            var identity = await _pki.ResolveWorkstationAsync(request.CertificatePem);
            if (!identity.Valid || identity.Computer == null)
                return Unauthorized(new ApiError(ErrorCode.CertificateInvalid, identity.Reason ?? identity.Status));
            workstation = await _db.ClientPcs.AsNoTracking().IgnoreQueryFilters().FirstOrDefaultAsync(p => p.Id == identity.Computer.ClientPcId, cancellationToken);
        }
        else if (request.ClientPcId is { } clientPcId)
        {
            workstation = await _db.ClientPcs.AsNoTracking().IgnoreQueryFilters().FirstOrDefaultAsync(p => p.Id == clientPcId, cancellationToken);
        }
        else
        {
            return BadRequest(new ApiError(ErrorCode.MissingRequiredField, "certificatePem or clientPcId is required."));
        }
        if (workstation == null) return Unauthorized(new ApiError(ErrorCode.ClientPcNotFound, "The workstation is not a registered controller."));

        // 2. The station, bound to that workstation.
        var stations = await _db.StationControllers.AsNoTracking().IgnoreQueryFilters()
            .Where(sc => sc.ClientPcId == workstation.Id)
            .Select(sc => sc.Machine!)
            .ToListAsync(cancellationToken);
        var key = request.StationId.Trim();
        var station = stations.FirstOrDefault(m => string.Equals(m.Id.ToString(), key, StringComparison.OrdinalIgnoreCase)
                                                   || string.Equals(m.CustomIdentifier, key, StringComparison.OrdinalIgnoreCase));
        if (station == null)
        {
            _logger.LogWarning("Terminal {Workstation} tried to raise a ticket for station {Station}, which is not bound to it.", workstation.Hostname, key);
            return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.AccessDenied, "The station is not bound to this workstation."));
        }

        // 3. The ticket (no client-chosen ids, status, assignee or SLA).
        var priority = Priorities.FirstOrDefault(p => string.Equals(p, request.Priority?.Trim(), StringComparison.OrdinalIgnoreCase))
                       ?? (request.IsLineStop ? "Critical" : "High");
        var errorCode = Clip(request.ErrorCode, 64) ?? "ERR-GENERAL";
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
        string.IsNullOrWhiteSpace(value) ? null : value.Trim().Length > max ? value.Trim()[..max] : value.Trim();
}
