using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Security.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Caching;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Security;
using Heimdall.Contracts.Telemetry;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

[ApiController]
[Route("api/v1/[controller]")]
[Route("api/v1/tickets")]
[Authorize]
[PlatformModule(PlatformModuleId.Ticketing)]
public class MaintenanceTicketController : ControllerBase
{
    private readonly IMaintenanceTicketRepository _repository;
    private readonly IHubContext<MaintenanceHub, IMaintenanceClient> _hubContext;
    private readonly ICacheService _cache;
    private readonly IDbContextFactory<AppDbContext>? _dbContextFactory;
    private readonly Heimdall.Infrastructure.Services.Escalations.TicketEscalationService? _escalations;
    /// <summary>Status changes and escalations are announced through the notifier the Lua ticket writes use as well.</summary>
    private readonly ITicketChangeNotifier _changes;

    public MaintenanceTicketController(
        IMaintenanceTicketRepository repository,
        IHubContext<MaintenanceHub, IMaintenanceClient> hubContext,
        ICacheService cache,
        IDbContextFactory<AppDbContext>? dbContextFactory = null,
        Heimdall.Infrastructure.Services.Escalations.TicketEscalationService? escalations = null,
        ITicketChangeNotifier? changes = null)
    {
        _repository = repository;
        _hubContext = hubContext;
        _cache = cache;
        _dbContextFactory = dbContextFactory;
        _escalations = escalations;
        _changes = changes ?? new Heimdall.Backend.Api.Services.Tickets.TicketChangeBroadcaster(hubContext, cache);
    }

    /// <summary>
    /// The caller's tickets. With <c>limit</c> or <c>cursor</c>: one <see cref="Heimdall.Backend.Api.Dtos.TicketPageDto"/>
    /// (<c>status</c>, <c>priority</c>, <c>group</c>, <c>stationId</c>, <c>q</c>, <c>sort</c>, <c>dir</c>; keyset cursor;
    /// <c>countsByStatus</c> over the filter without the status), filtered and counted in the database.
    /// Without them: the whole list (optionally by status and <c>stationId</c>, the station's tickets only), as before.
    /// The tenant filter applies either way: a station id does not reach another organisation's tickets.
    /// </summary>
    [HttpGet]
    public async Task<ActionResult<IEnumerable<MaintenanceTicket>>> GetTickets(
        [FromQuery] string? status,
        [FromQuery] Heimdall.Backend.Api.Dtos.TicketListQuery? paging = null,
        [FromServices] Heimdall.Backend.Api.Services.Tickets.ITicketListService? lists = null,
        CancellationToken cancellationToken = default)
    {
        if (paging is { } page && (page.Limit != null || !string.IsNullOrWhiteSpace(page.Cursor)) && lists != null)
        {
            try
            {
                return Ok(await lists.GetPageAsync(status, page, cancellationToken));
            }
            catch (Heimdall.Backend.Api.Services.Tickets.TicketListQueryException ex)
            {
                return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, ex.Message));
            }
        }

        // Tickets are tenant-filtered: one cache entry per tenant scope.
        var cacheKey = await _cache.TenantKeyAsync(HttpContext, CacheKeyFactory.Tickets.Namespace, CacheKeyFactory.Tickets.List(status));
        var result = await _cache.GetOrSetAsync(cacheKey, async () =>
        {
            if (!string.IsNullOrEmpty(status))
            {
                return await _repository.GetByStatusAsync(status);
            }
            return await _repository.GetAllAsync();
        }, TimeSpan.FromMinutes(2));

        // Narrowed after the tenant's cached list: a station kiosk polls every few seconds and needs its station only.
        var tickets = paging?.StationId is { } stationId ? result.Where(t => t.MachineId == stationId).ToList() : result.ToList();
        // Blocking task counts (the closure gate's open blocking links, unfiltered like the gate), so the kanban and
        // list refuse a close before the 409. Fresh on every call, links change without touching the cached list: one
        // grouped query for the whole list. The cached instances are shared; every one is overwritten.
        await _repository.FillBlockingTaskCountsAsync(tickets, cancellationToken);
        return Ok(tickets);
    }

    [HttpGet("{id}")]
    public async Task<ActionResult<MaintenanceTicket>> GetTicket(Guid id, CancellationToken cancellationToken = default)
    {
        var ticket = await _repository.GetByIdAsync(id);
        if (ticket == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));
        await _repository.FillBlockingTaskCountsAsync(new[] { ticket }, cancellationToken);
        return Ok(ticket);
    }


    /// <summary>
    /// A machine (edge agent, PLC gateway, fleet simulator) or the BFF raises a ticket for a fault condition;
    /// no user session, but a device signature, the agent key (<c>X-Heimdall-Agent-Key</c>) or the BFF service key is
    /// required. A signed call's device is its certificate's; with the agent key the caller names its device in
    /// <c>X-Heimdall-Machine-Identifier</c> (refused when that device is pinned to its certificate). Either way the
    /// station must be bound to that device (station controller); the BFF checked the session's visibility of the
    /// station itself. The answer carries only the ticket id and number.
    /// </summary>
    [HttpPost("machine-raised")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.Reports)]
    [Heimdall.Backend.Api.Security.RequireAgentOrBffServiceKey]
    public async Task<ActionResult<MachineRaisedTicketReceiptDto>> CreateMachineRaisedTicket(
        [FromBody] MachineRaisedTicketRequestDto request,
        [FromServices] IMachineRaisedTicketService machineRaisedService)
    {
        var machineCaller = Heimdall.Backend.Api.Security.MachineCallerKeys.Of(HttpContext);
        if (machineCaller == Heimdall.Backend.Api.Security.MachineCallerDecision.Device)
        {
            var refusal = await RefuseUnboundStationAsync(request.MachineId, Heimdall.Backend.Api.Security.MachineCallerKeys.DeviceOf(HttpContext));
            if (refusal != null) return refusal;
        }
        else if (machineCaller == Heimdall.Backend.Api.Security.MachineCallerDecision.Agent)
        {
            var claimed = HttpContext.Request.Headers[AgentCredentials.MachineIdentifierHeaderName].FirstOrDefault()?.Trim();
            if (HttpContext.RequestServices.GetService<Heimdall.Backend.Api.Security.AgentRequestAuthenticator>() is { } agents
                && (await agents.SharedKeyCallerAsync(Heimdall.Backend.Api.Security.AgentCredential.SharedKey, claimed, HttpContext.RequestAborted)).Refusal is ActionResult pinned)
                return pinned;
            var refusal = await RefuseUnboundStationAsync(request.MachineId, claimed);
            if (refusal != null) return refusal;
        }
        // A PLC or gateway that raises tickets in a loop is cut off per station, whoever relays it.
        if (this.ReporterLimitExceeded(ReporterCategories.MachineTicket, request.MachineId.ToString("D")) is { } limited) return limited;

        try
        {
            var response = await machineRaisedService.CreateMachineRaisedTicketAsync(request);
            await InvalidateTicketCachesAsync();
            var ticket = await _repository.GetByIdAsync(response.TicketId);
            if (ticket != null)
            {
                await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, ticket.OrganizationId).TicketCreated(ticket);
            }
            var receipt = new MachineRaisedTicketReceiptDto
            {
                TicketId = response.TicketId,
                TicketNumber = response.TicketNumber,
                ErrorResolution = response.ErrorResolution,
                ErrorDefinitionId = response.ErrorDefinitionId,
                ErrorDefinitionVersion = response.ErrorDefinitionVersion,
                ErrorCatalogRevision = response.ErrorCatalogRevision
            };
            return CreatedAtAction(nameof(GetTicket), new { id = response.TicketId }, receipt);
        }
        catch (KeyNotFoundException)
        {
            return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, "Unknown station."));
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or DbUpdateException)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, "The machine ticket could not be created."));
        }
    }

    /// <summary>
    /// An agent (signed or with the agent key) may raise tickets only for a station bound to its own device: 400 without
    /// a device (<c>X-Heimdall-Machine-Identifier</c> with the agent key), 403 when no station controller links that
    /// device to the station.
    /// </summary>
    private async Task<ActionResult?> RefuseUnboundStationAsync(Guid stationId, string? machineIdentifier)
    {
        if (string.IsNullOrEmpty(machineIdentifier))
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput,
                $"{AgentCredentials.MachineIdentifierHeaderName} is required with the agent key."));
        }
        if (_dbContextFactory == null) return StatusCode(StatusCodes.Status503ServiceUnavailable);

        await using var db = await _dbContextFactory.CreateDbContextAsync();
        var bound = await db.StationControllers.AsNoTracking()
            .AnyAsync(sc => sc.MachineId == stationId && sc.ClientPc != null && sc.ClientPc.MachineIdentifier == machineIdentifier);
        if (bound) return null;
        return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.AccessDenied,
            "The station is not bound to the calling device."));
    }

    /// <summary>
    /// Creates a ticket. With an <c>Idempotency-Key</c> header (1 to 128 printable ASCII characters, else 400) a repeat
    /// of the same caller (user and organisation) within 10 minutes creates nothing and answers with the first request's
    /// ticket (<see cref="IdempotentCreation"/>); the kiosk sends one per dispatch, so a retry after a timeout cannot
    /// raise a second line stop.
    /// </summary>
    [HttpPost]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<MaintenanceTicket>> CreateTicket([FromBody] CreateTicketRequest request)
    {
        if (!IdempotentCreation.TryRead(HttpContext?.Request, out var idempotencyKey)) return IdempotentCreation.InvalidKey(this);
        // Only the reporter's fields reach the entity: status Open or InProgress, nothing of the history, timing,
        // KPI, reservation or id (they used to bind straight onto the entity).
        var status = TicketStatuses.Canonical(request.Status) ?? (string.IsNullOrWhiteSpace(request.Status) ? TicketStatuses.Open : null);
        if (status is not (TicketStatuses.Open or TicketStatuses.InProgress))
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput,
                "A new ticket is Open or InProgress; other statuses are reached through the status endpoints."));
        }
        var ticket = NewTicketFrom(request, status);
        if (idempotencyKey == null) return await CreateTicketCoreAsync(ticket);

        var caller = $"user:{User?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? User.DisplayNameOrId()}" +
                     $"|org:{Heimdall.Backend.Api.Security.TenantScopeMiddleware.RequestScope(HttpContext) ?? "-"}";
        return await IdempotentCreation.RunAsync(_cache, this, caller, idempotencyKey,
            async () =>
            {
                var result = await CreateTicketCoreAsync(ticket);
                return (result.Result!, result.Result is CreatedAtActionResult { Value: MaintenanceTicket created } ? created.Id : null);
            },
            async id => await _repository.GetByIdAsync(id) is { } existing
                ? CreatedAtAction(nameof(GetTicket), new { id = existing.Id }, existing)
                : null);
    }

    private async Task<ActionResult<MaintenanceTicket>> CreateTicketCoreAsync(MaintenanceTicket ticket)
    {
        // A tenant caller's ticket belongs to its organization, whatever the body says; only platform
        // administrators (unscoped) choose another one. A user without an organisation creates nothing, as on every
        // other create path (TenantWriteScope.OwnerForNewRow): its ticket would be a shared row that every tenant
        // sees and none may change.
        var scope = Heimdall.Backend.Api.Security.TenantScopeMiddleware.RequestScope(HttpContext);
        if (scope == Heimdall.Backend.Api.Security.TenantScopeMiddleware.NoOrganizationSentinel)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.AccessDenied,
                "Your account has no organisation; tickets cannot be created for it."));
        }
        if (scope != null)
        {
            ticket.OrganizationId = scope;
        }
        else if (_dbContextFactory != null && ticket.MachineId != null)
        {
            // Unscoped (platform administrator, the development kiosk): the ticket belongs to its station's
            // organisation, so the assignee check below and the number are that organisation's. The repository
            // applies the same rule (and refuses a body organisation that is not the station's).
            await using var db = await _dbContextFactory.CreateDbContextAsync();
            try
            {
                ticket.OrganizationId = await Heimdall.Infrastructure.Repositories.MaintenanceTicketRepository
                    .OrganizationForStationAsync(db, ticket.MachineId, ticket.OrganizationId);
            }
            catch (ArgumentException ex)
            {
                return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, ex.Message));
            }
        }

        // The reporter is the caller, never the body.
        ticket.CreatedBy = User.DisplayNameOrId();
        // The creation time is the server's: the SLA due date and the escalation matrix count from it, so a body
        // value would let any ticket user start those clocks in the past (instant escalation, breached SLA) or
        // in the future (never escalated). Only platform administrators (imports and migrations acting for
        // someone else) may back-date a ticket, and nobody may date one in the future.
        ticket.CreatedAt = CreatedAtOr(ticket.CreatedAt);
        // Likewise who escalated a ticket that arrives escalated (a "System:..." name would be recorded as a rule).
        if (ticket.IsEscalated)
        {
            ticket.EscalatedBy = ActorOr(ticket.EscalatedBy);
            ticket.EscalatedAt = DateTimeOffset.UtcNow;
        }
        // A ticket opened as InProgress is worked on from its creation: reaction time 0 (the repository sets
        // StartedAt to the creation time).
        if (ticket.Status == TicketStatuses.InProgress) ticket.ReactionTimeMinutes = 0;

        // The assignee must be an existing user of the ticket's organisation: an unknown name is refused, never
        // created as an account (users are created through user administration only).
        if (!string.IsNullOrWhiteSpace(ticket.AssignedTo) && !await MayBeAssignedAsync(ticket.AssignedTo, ticket.OrganizationId))
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput,
                $"assignedTo '{ticket.AssignedTo}' is not a known user of the ticket's organisation."));
        }

        // The telemetry snapshot is what the caller captured, or nothing: a ticket without one has no snapshot (it
        // used to get a made-up "PLC RUN at nominal values" one whenever it named a station or client PC).
        if (string.IsNullOrWhiteSpace(ticket.TelemetrySnapshot)) ticket.TelemetrySnapshot = null;

        // Automatic escalation trigger for robot collision or critical threshold. The repository puts the escalated
        // ticket on the escalation-matrix level whose target is the dedicated engineer (source "Rule" in the history).
        var textToScan = $"{ticket.Title} {ticket.Description} {ticket.Tags}".ToLowerInvariant();
        if (textToScan.Contains("robot collision") || textToScan.Contains("collision") || textToScan.Contains("crash"))
        {
            ticket.IsEscalated = true;
            ticket.EscalationReason = string.IsNullOrWhiteSpace(ticket.EscalationReason)
                ? "Automatic Trigger: Robot collision detected on cell"
                : ticket.EscalationReason;
            ticket.EscalationTarget = "DedicatedEngineer";
            ticket.EscalationHandoverState = EscalationHandoverState.HandOff;
            ticket.EscalatedAt = DateTimeOffset.UtcNow;
            ticket.EscalatedBy = "System:AutoCollisionRule";
        }

        MaintenanceTicket created;
        try
        {
            created = await _repository.CreateAsync(ticket);
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, ex.Message));
        }
        await InvalidateTicketCachesAsync();
        await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, created.OrganizationId).TicketCreated(created);
        return CreatedAtAction(nameof(GetTicket), new { id = created.Id }, created);
    }

    /// <summary>
    /// The new ticket a create body describes: its fields only, in <paramref name="status"/>. The line-stop duration
    /// is kept when the reporter states one (above 0); otherwise the server measures it when the ticket resolves.
    /// </summary>
    private static MaintenanceTicket NewTicketFrom(CreateTicketRequest request, string status) => new()
    {
        Title = request.Title,
        Description = request.Description,
        Status = status,
        Priority = string.IsNullOrWhiteSpace(request.Priority) ? "Medium" : request.Priority,
        IsLineStop = request.IsLineStop,
        LineStopDurationMinutes = request.IsLineStop && request.LineStopDurationMinutes > 0 ? request.LineStopDurationMinutes : null,
        ResponsibleDepartment = request.ResponsibleDepartment,
        OriginatorType = string.IsNullOrWhiteSpace(request.OriginatorType) ? "ManualUser" : request.OriginatorType,
        IssueType = string.IsNullOrWhiteSpace(request.IssueType) ? "Maintenance" : request.IssueType,
        ExternalOperatorId = request.ExternalOperatorId,
        ExternalOperatorName = request.ExternalOperatorName,
        Tags = request.Tags,
        AssignedTo = request.AssignedTo,
        IsEscalated = request.IsEscalated,
        EscalationReason = request.IsEscalated ? request.EscalationReason : null,
        EscalationTarget = request.IsEscalated ? request.EscalationTarget : null,
        EscalationHandoverState = request.IsEscalated ? request.EscalationHandoverState : EscalationHandoverState.None,
        EscalatedBy = request.IsEscalated ? request.EscalatedBy : null,
        MachineId = request.MachineId,
        ClientPcId = request.ClientPcId,
        EquipmentId = request.EquipmentId ?? request.AssetId,
        TargetComponentId = request.TargetComponentId,
        TargetComponentBmk = request.TargetComponentBmk,
        AlarmCode = request.AlarmCode,
        PlcErrorId = request.PlcErrorId,
        ReportedErrorNumber = request.ReportedErrorNumber,
        ReportedErrorName = request.ReportedErrorName,
        ReportedCatalogRevision = request.ReportedCatalogRevision,
        ReportedErrorVersion = request.ReportedErrorVersion,
        ControllerSource = request.ControllerSource,
        TelemetrySnapshot = request.TelemetrySnapshot,
        TelemetryProbesJson = request.TelemetryProbesJson,
        AffectedComponentIdsJson = request.AffectedComponentIdsJson,
        OrganizationId = request.OrganizationId,
        CreatedAt = request.CreatedAt ?? default
    };

    /// <summary>
    /// <see cref="TicketAssignees.MayBeAssignedAsync"/>, the rule Lua's <c>tickets.create</c> applies as well (review r9 A-7,
    /// r10 A3-6). False when no database factory is available.
    /// </summary>
    private async Task<bool> MayBeAssignedAsync(string user, string? organizationId)
    {
        if (_dbContextFactory == null) return false;
        await using var db = await _dbContextFactory.CreateDbContextAsync();
        return await TicketAssignees.MayBeAssignedAsync(db, user, organizationId);
    }

    /// <summary>
    /// The assignee rule of create and update for reserve and QR pick-up: a technician who would become the new
    /// assignee must be a known user of the ticket's organisation (400). Unknown and closed tickets are left to the
    /// repository (404, 409).
    /// </summary>
    private async Task<IActionResult?> RefusedTechnicianAsync(Guid id, string? technician)
    {
        if (string.IsNullOrWhiteSpace(technician)) return null;
        var current = await _repository.GetByIdAsync(id);
        if (current == null || Heimdall.Infrastructure.Repositories.TicketClosureGate.IsClosed(current.Status)
            || string.Equals(technician, current.AssignedTo, StringComparison.Ordinal)
            || await MayBeAssignedAsync(technician, current.OrganizationId))
        {
            return null;
        }
        return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput,
            $"technician '{technician}' is not a known user of the ticket's organisation."));
    }

    [HttpPut("{id}")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> UpdateTicket(Guid id, [FromBody] UpdateTicketRequest request)
    {
        if (request.Id is { } bodyId && bodyId != id) return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, "Route ID does not match ticket ID."));
        var current = await _repository.GetByIdAsync(id);
        if (current == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));
        // A new assignee must exist, as on create (an unchanged one is kept as stored).
        if (!string.IsNullOrWhiteSpace(request.AssignedTo) && !string.Equals(request.AssignedTo, current.AssignedTo, StringComparison.Ordinal)
            && !await MayBeAssignedAsync(request.AssignedTo, current.OrganizationId))
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput,
                $"assignedTo '{request.AssignedTo}' is not a known user of the ticket's organisation."));
        }
        var ticket = new MaintenanceTicket
        {
            Id = id,
            Title = request.Title,
            Description = request.Description,
            Priority = string.IsNullOrWhiteSpace(request.Priority) ? current.Priority : request.Priority,
            PendingReason = request.PendingReason,
            PendingDetails = request.PendingDetails,
            IsLineStop = request.IsLineStop,
            LineStopDurationMinutes = request.LineStopDurationMinutes,
            ResponsibleDepartment = request.ResponsibleDepartment,
            OriginatorType = string.IsNullOrWhiteSpace(request.OriginatorType) ? current.OriginatorType : request.OriginatorType,
            IssueType = string.IsNullOrWhiteSpace(request.IssueType) ? current.IssueType : request.IssueType,
            ExternalOperatorId = request.ExternalOperatorId,
            ExternalOperatorName = request.ExternalOperatorName,
            Tags = request.Tags,
            AssignedTo = request.AssignedTo,
            MachineId = request.MachineId,
            ClientPcId = request.ClientPcId,
            EquipmentId = request.EquipmentId ?? request.AssetId
        };
        MaintenanceTicket? updated;
        try
        {
            updated = await _repository.UpdateAsync(ticket, User.DisplayNameOrId());
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, ex.Message));
        }
        catch (TicketClosureBlockedException ex)
        {
            return ClosureBlocked(ex);
        }
        if (updated == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));

        await InvalidateTicketCachesAsync();
        await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, updated.OrganizationId).TicketUpdated(updated);
        return NoContent();
    }

    [HttpPatch("{id}/status")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> UpdateStatus(Guid id, [FromBody] string status)
    {
        MaintenanceTicket? updated;
        try
        {
            // A REST caller is a person: starting, resuming or taking over the work acknowledges the escalation.
            updated = await _repository.UpdateStatusAsync(id, status, User.DisplayNameOrId(), byPerson: true);
        }
        catch (TicketClosureBlockedException ex)
        {
            return ClosureBlocked(ex);
        }
        catch (Heimdall.Infrastructure.Services.ClosingNotes.ClosingNoteRequiredException ex)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.ClosingNoteRequired, ex.Message));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, ex.Message));
        }
        if (updated == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));

        await _changes.StatusChangedAsync(updated, updated.Status);
        return NoContent();
    }

    /// <summary>
    /// Resolves the ticket with a structured closing note: <c>issue</c> and <c>immediateAction</c> required (else
    /// <c>400</c> <c>ClosingNoteRequired</c>), <c>rootCause</c>, <c>longTermAction</c> and the technician's free text
    /// optional. The note is stored with source <c>Manual</c> and the caller as author; the status change is recorded in
    /// the change history. A Resolved ticket gets the new note; a Closed one answers <c>409</c> <c>TicketAlreadyClosed</c>.
    /// </summary>
    [HttpPost("{id}/resolve")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> ResolveTicket(Guid id, [FromBody] ResolveTicketRequest request)
    {
        var note = new Heimdall.Infrastructure.Services.ClosingNotes.ClosingNoteFields(request.Issue, request.ImmediateAction, request.RootCause, request.LongTermAction);
        MaintenanceTicket? updated;
        try
        {
            updated = await _repository.ResolveAsync(id, note, request.FreeText, User.DisplayNameOrId() ?? "unknown");
        }
        catch (Heimdall.Infrastructure.Services.ClosingNotes.ClosingNoteRequiredException ex)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.ClosingNoteRequired, ex.Message));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, ex.Message));
        }
        catch (TicketAlreadyClosedException ex)
        {
            return AlreadyClosed(ex);
        }
        if (updated == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));

        await _changes.StatusChangedAsync(updated, updated.Status);
        return Ok(updated);
    }

    /// <summary>
    /// Fills or amends the closing note, on any status (also Closed: root cause and long-term action are often known
    /// later). Null parts stay, empty ones are cleared (not <c>issue</c> or <c>immediateAction</c>, <c>400</c>); each
    /// change is recorded in the change history. <c>409</c> <c>ClosingNoteRequired</c> when the ticket has no closing note.
    /// </summary>
    [HttpPatch("{id}/closing-note")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> UpdateClosingNote(Guid id, [FromBody] UpdateClosingNoteRequest request)
    {
        var note = new Heimdall.Infrastructure.Services.ClosingNotes.ClosingNoteFields(request.Issue, request.ImmediateAction, request.RootCause, request.LongTermAction);
        MaintenanceTicket? updated;
        try
        {
            updated = await _repository.AmendClosingNoteAsync(id, note, request.FreeText, User.DisplayNameOrId() ?? "unknown");
        }
        catch (Heimdall.Infrastructure.Services.ClosingNotes.ClosingNoteRequiredException ex)
        {
            return StatusCode(StatusCodes.Status409Conflict, new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.ClosingNoteRequired, ex.Message));
        }
        catch (ArgumentException ex)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, ex.Message));
        }
        if (updated == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));

        await _changes.UpdatedAsync(updated);
        return Ok(updated);
    }

    /// <summary>
    /// Whether a closing-note structurer is configured (<see cref="Heimdall.Infrastructure.Services.ClosingNotes.IClosingNoteStructurer"/>);
    /// the web app offers no conversion while it is not. Any signed-in user of the ticketing module.
    /// </summary>
    [HttpGet("closing-note-structurer")]
    public ActionResult<ClosingNoteStructurerStatusDto> GetClosingNoteStructurer(
        [FromServices] Heimdall.Infrastructure.Services.ClosingNotes.IClosingNoteStructurer structurer) =>
        Ok(new ClosingNoteStructurerStatusDto(structurer.IsAvailable, structurer.IsAvailable ? structurer.ConverterId : null));

    /// <summary>
    /// Escalates a maintenance ticket orthogonally without altering its status.
    /// A ticket can be escalated in any status.
    /// </summary>
    [HttpPost("{id}/escalate")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> EscalateTicket(Guid id, [FromBody] EscalateTicketRequest request)
    {
        // With a level (escalation matrix): that level, its target unless a free-text target overrides it. Without:
        // one level up, as before (the repository maps the legacy target keywords onto levels).
        var updated = request.Level is { } level && _escalations != null
            ? await _escalations.EscalateAsync(id, level, request.Reason, ActorOr(request.EscalatedBy),
                request.HandoverState == EscalationHandoverState.None ? null : request.HandoverState,
                Heimdall.Infrastructure.Services.Escalations.TicketEscalationService.LegacyTargetOverride(request.Target), request.Target)
            : await _repository.EscalateAsync(id, request.Reason, ActorOr(request.EscalatedBy), request.HandoverState, request.Target);
        if (updated == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));

        await _changes.UpdatedAsync(updated);
        return Ok(updated);
    }

    /// <summary>
    /// The caller acknowledges the ticket's current escalation level ("I have seen this"): who, when and the level are
    /// stored and recorded in the change history. Idempotent (200 with the unchanged ticket when the level is
    /// acknowledged already); 409 <c>TicketAlreadyClosed</c> on a closed ticket, 409 <c>TicketNotEscalated</c> without
    /// an active escalation. Acknowledging stops neither the SLA clock nor the escalation to a higher level, which
    /// makes the ticket unacknowledged again.
    /// </summary>
    [HttpPost("{id}/escalation/acknowledge")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> AcknowledgeEscalation(Guid id)
    {
        var result = await _repository.AcknowledgeEscalationAsync(id, User.DisplayNameOrId() ?? "unknown");
        switch (result.Outcome)
        {
            case Heimdall.Infrastructure.Services.Escalations.EscalationAcknowledgementOutcome.NotFound:
                return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));
            case Heimdall.Infrastructure.Services.Escalations.EscalationAcknowledgementOutcome.TicketClosed:
                return StatusCode(StatusCodes.Status409Conflict, new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketAlreadyClosed,
                    "The ticket is closed; its escalation cannot be acknowledged."));
            case Heimdall.Infrastructure.Services.Escalations.EscalationAcknowledgementOutcome.NotEscalated:
                return StatusCode(StatusCodes.Status409Conflict, new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotEscalated));
            case Heimdall.Infrastructure.Services.Escalations.EscalationAcknowledgementOutcome.Acknowledged:
                await _changes.UpdatedAsync(result.Ticket!);
                break;
        }
        return Ok(result.Ticket);
    }

    [HttpPost("{id}/reserve")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> ReserveTicket(Guid id, [FromBody] ReserveTicketRequest request)
    {
        if (await RefusedTechnicianAsync(id, request.Technician) is { } refused) return refused;
        MaintenanceTicket? updated;
        try
        {
            // Reserving is picking up the work: the caller (not the named technician) acknowledges the escalation.
            updated = await _repository.ReserveAsync(id, request.Technician, User.DisplayNameOrId());
        }
        catch (TicketAlreadyClosedException ex)
        {
            return AlreadyClosed(ex);
        }
        if (updated == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));

        await InvalidateTicketCachesAsync();
        await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, updated.OrganizationId).TicketUpdated(updated);
        return Ok(updated);
    }

    [HttpPost("{id}/qr-pickup")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> QrPickupTicket(Guid id, [FromBody] QrPickupRequest request)
    {
        if (await RefusedTechnicianAsync(id, request.Technician) is { } refused) return refused;
        MaintenanceTicket? updated;
        try
        {
            updated = await _repository.QrPickupAsync(id, request.Technician, User.DisplayNameOrId());
        }
        catch (TicketAlreadyClosedException ex)
        {
            return AlreadyClosed(ex);
        }
        if (updated == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));

        await InvalidateTicketCachesAsync();
        await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, updated.OrganizationId).StatusChanged(id, "InProgress");
        await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, updated.OrganizationId).TicketUpdated(updated);
        return Ok(updated);
    }

    [HttpGet("department/{department}")]
    public async Task<ActionResult<IEnumerable<MaintenanceTicket>>> GetTicketsByDepartment(string department)
    {
        var tickets = await _repository.GetByDepartmentAsync(department);
        return Ok(tickets);
    }

    [HttpGet("stoppage-stats")]
    public async Task<ActionResult<StoppageStatsResponse>> GetStoppageStats()
    {
        var allTickets = await _repository.GetAllAsync();
        var oneWeekAgo = DateTimeOffset.UtcNow.AddDays(-7);
        var weeklyLineStopTickets = allTickets
            .Where(t => t.IsLineStop && t.CreatedAt >= oneWeekAgo)
            .ToList();

        var totalStoppageMinutes = weeklyLineStopTickets.Sum(t => t.LineStopDurationMinutes ?? 0);

        var departmentBreakdown = weeklyLineStopTickets
            .GroupBy(t => string.IsNullOrWhiteSpace(t.ResponsibleDepartment) ? "Unassigned" : t.ResponsibleDepartment)
            .Select(g => new StoppageDepartmentSummary(
                Department: g.Key,
                StoppageMinutes: g.Sum(t => t.LineStopDurationMinutes ?? 0),
                IncidentCount: g.Count()
            ))
            .OrderByDescending(d => d.StoppageMinutes)
            .ToList();

        var topWorstMachines = weeklyLineStopTickets
            .GroupBy(t => t.Machine?.Name ?? t.MachineId?.ToString() ?? "Unknown Machine")
            .Select(g => new
            {
                MachineName = g.Key,
                TotalStoppageMinutes = g.Sum(t => t.LineStopDurationMinutes ?? 0),
                IncidentCount = g.Count()
            })
            .OrderByDescending(m => m.TotalStoppageMinutes)
            .Take(5)
            .ToList<object>();

        return Ok(new StoppageStatsResponse(
            TotalStoppageMinutesThisWeek: totalStoppageMinutes,
            TotalLineStopIncidents: weeklyLineStopTickets.Count,
            DepartmentBreakdown: departmentBreakdown,
            TopWorstMachines: topWorstMachines
        ));
    }

    /// <summary>
    /// Closes an escalation independently of the ticket lifecycle.
    /// </summary>
    [HttpPost("{id}/de-escalate")]
    [HttpPost("{id}/deescalate")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> DeescalateTicket(Guid id, [FromBody] DeescalateTicketRequest request)
    {
        var updated = await _repository.DeescalateAsync(id, ActorOr(request.ResolvedBy), request.ResolutionNotes);
        if (updated == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));

        await InvalidateTicketCachesAsync();
        await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, updated.OrganizationId).TicketUpdated(updated);
        return Ok(updated);
    }

    /// <summary>
    /// Automatically closes ticket when machine PLC or watchdog condition clears. With blocking linked tasks still
    /// open (closure gate) the ticket is resolved instead and closes once the tasks are done. The author of the history
    /// entry and the comment is the authenticated caller; the controller or machine named in the body is recorded in
    /// the text only ("reported by ..."), so a body cannot write the history in a device's name (review r9 A-8).
    /// </summary>
    [HttpPost("{id}/auto-close")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> AutoCloseTicket(Guid id, [FromBody] AutoCloseTicketRequest request)
    {
        var device = request.ControllerId ?? request.MachineId;
        var actor = User.DisplayNameOrId() ?? device ?? "unknown";
        var reason = request.ClearedReason ?? "Machine condition cleared automatically";
        var updated = await _repository.AutoCloseAsync(id, actor, reason, request.ResolutionNotes, device);
        if (updated == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));

        await InvalidateTicketCachesAsync();
        await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, updated.OrganizationId).StatusChanged(id, updated.Status);
        await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, updated.OrganizationId).TicketUpdated(updated);
        return Ok(updated);
    }

    /// <summary>
    /// Retracts ticket from operator kiosk terminal. 409 while blocking linked tasks are open.
    /// </summary>
    [HttpPost("{id}/retract")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> RetractTicket(Guid id, [FromBody] RetractTicketRequest request)
    {
        var retractedBy = string.IsNullOrWhiteSpace(request.RetractedBy) ? User.DisplayNameOrId() ?? "Kiosk Operator" : request.RetractedBy;
        var reason = string.IsNullOrWhiteSpace(request.Reason) ? "Retracted from terminal kiosk" : request.Reason;
        MaintenanceTicket? updated;
        try
        {
            updated = await _repository.RetractAsync(id, retractedBy, reason, User.DisplayNameOrId());
        }
        catch (TicketClosureBlockedException ex)
        {
            return ClosureBlocked(ex);
        }
        if (updated == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));

        await InvalidateTicketCachesAsync();
        await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, updated.OrganizationId).StatusChanged(id, "Closed");
        await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, updated.OrganizationId).TicketUpdated(updated);
        return Ok(updated);
    }


    /// <summary>
    /// Closes a ticket despite open blocking linked tasks: platform administrators only, with a mandatory reason that
    /// is recorded (with the open tasks) in the change history and a comment. Everyone else gets the 409 of the gate.
    /// </summary>
    [HttpPost("{id}/force-close")]
    [Authorize(Policy = AuthorizationPolicies.PlantWideAccess)]
    public async Task<IActionResult> ForceCloseTicket(Guid id, [FromBody] Heimdall.Backend.Api.Dtos.ForceCloseTicketRequest request)
    {
        var reason = request.Reason?.Trim() ?? string.Empty;
        if (reason.Length < 5 || reason.Length > 1000)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput,
                "reason is required (5 to 1000 characters): it is recorded in the ticket history."));
        }
        var updated = await _repository.ForceCloseAsync(id, User.DisplayNameOrId() ?? "Administrator", reason);
        if (updated == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));

        await InvalidateTicketCachesAsync();
        await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, updated.OrganizationId).StatusChanged(id, updated.Status);
        await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, updated.OrganizationId).TicketUpdated(updated);
        return Ok(updated);
    }

    /// <summary>409 of the closure gate: the message and the open blocking tasks.</summary>
    /// <summary>409 <c>TicketAlreadyClosed</c>: reserve, QR pick-up and pending do not act on a Closed ticket.</summary>
    private ObjectResult AlreadyClosed(TicketAlreadyClosedException ex)
        => StatusCode(StatusCodes.Status409Conflict, new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketAlreadyClosed, ex.Message, null));

    private ObjectResult ClosureBlocked(TicketClosureBlockedException ex)
        => StatusCode(StatusCodes.Status409Conflict, Heimdall.Backend.Api.Dtos.TicketClosureBlockedError.From(ex));

    /// <summary>
    /// Transitions ticket into Pending status with a specific sub-reason (Parts, ExternalOk, Action).
    /// </summary>
    [HttpPatch("{id}/pending")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<IActionResult> SetPending(Guid id, [FromBody] SetPendingRequest request)
    {
        MaintenanceTicket? updated;
        try
        {
            updated = await _repository.SetPendingAsync(id, request.PendingReason, request.PendingDetails);
        }
        catch (TicketAlreadyClosedException ex)
        {
            return AlreadyClosed(ex);
        }
        if (updated == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));

        await InvalidateTicketCachesAsync();
        await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, updated.OrganizationId).StatusChanged(id, "Pending");
        await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, updated.OrganizationId).TicketUpdated(updated);
        return Ok(updated);
    }

    /// <summary>
    /// Hard-deletes a ticket with its comments, history and attachments. Plant-wide administrators only, like
    /// force-close: everyone else closes or retracts, which keeps the record (review r9 A-4).
    /// </summary>
    [HttpDelete("{id}")]
    [Authorize(Policy = AuthorizationPolicies.PlantWideAccess)]
    public async Task<IActionResult> DeleteTicket(Guid id, [FromServices] Heimdall.Backend.Api.Services.Files.IFileStorageService? files = null)
    {
        // Read the owner before deleting so the event goes to that tenant's group only.
        var existing = await _repository.GetByIdAsync(id);
        var success = await _repository.DeleteAsync(id);
        if (!success) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));
        if (files != null) await files.DeleteAllAsync(StoredFileKinds.TicketAttachment, id);

        await InvalidateTicketCachesAsync();
        await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, existing?.OrganizationId).TicketDeleted(id);
        return NoContent();
    }

    /// <summary>Comments of a ticket, oldest first. 404 when the ticket is unknown or outside the caller's organization.</summary>
    [HttpGet("{id}/comments")]
    public async Task<ActionResult<IReadOnlyList<Heimdall.Backend.Api.Dtos.TicketCommentDto>>> GetComments(Guid id)
    {
        var comments = await _repository.GetCommentsAsync(id);
        if (comments == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));
        return Ok(comments.Select(Heimdall.Backend.Api.Dtos.TicketCommentDto.From).ToList());
    }

    /// <summary>Adds a comment as the signed-in caller (the author is not client-chosen).</summary>
    [HttpPost("{id}/comments")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<Heimdall.Backend.Api.Dtos.TicketCommentDto>> AddComment(Guid id, [FromBody] Heimdall.Backend.Api.Dtos.CreateTicketCommentDto dto)
    {
        var content = dto.Content?.Trim() ?? string.Empty;
        if (content.Length == 0 || content.Length > Heimdall.Backend.Api.Dtos.CreateTicketCommentDto.MaxContentLength)
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput,
                $"content is required (at most {Heimdall.Backend.Api.Dtos.CreateTicketCommentDto.MaxContentLength} characters)."));
        }
        var comment = await _repository.AddCommentAsync(id, User.DisplayNameOrId() ?? "unknown", content);
        if (comment == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));

        await InvalidateTicketCachesAsync();
        var ticket = await _repository.GetByIdAsync(id);
        if (ticket != null)
        {
            await MaintenanceHubGroups.ForOrganization(_hubContext.Clients, ticket.OrganizationId).TicketUpdated(ticket);
        }
        return StatusCode(StatusCodes.Status201Created, Heimdall.Backend.Api.Dtos.TicketCommentDto.From(comment));
    }

    /// <summary>Machine service log entries linked to the ticket, newest first.</summary>
    [HttpGet("{id}/service-logs")]
    public async Task<ActionResult<IReadOnlyList<Heimdall.Backend.Api.Dtos.MachineServiceLogDto>>> GetServiceLogs(Guid id)
    {
        var logs = await _repository.GetServiceLogsAsync(id);
        if (logs == null) return NotFound(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.TicketNotFound));
        return Ok(logs.Select(Heimdall.Backend.Api.Dtos.MachineServiceLogDto.From).ToList());
    }

    /// <summary>
    /// Who an escalation is recorded for: the authenticated caller. Only platform administrators (integrations and
    /// imports acting for someone else) may name another actor in the body; for everyone else a body value is
    /// ignored, so the escalation history cannot be written in another person's (or the system's) name.
    /// </summary>
    /// <summary>
    /// When a new ticket was created: the server's time (default, which the repository fills in). A platform
    /// administrator's earlier time is kept, like the actor of <see cref="ActorOr"/>; a later one is not.
    /// </summary>
    private DateTimeOffset CreatedAtOr(DateTimeOffset requested)
    {
        var mayBackdate = User != null && HeimdallRoles.PlatformAdministration.Any(User.IsInRole);
        return mayBackdate && requested != default && requested <= DateTimeOffset.UtcNow ? requested : default;
    }

    private string ActorOr(string? requested)
    {
        var caller = User.DisplayNameOrId();
        var mayNameAnother = User != null && HeimdallRoles.PlatformAdministration.Any(User.IsInRole);
        if (string.IsNullOrWhiteSpace(caller) || (mayNameAnother && !string.IsNullOrWhiteSpace(requested)))
        {
            return string.IsNullOrWhiteSpace(requested) ? caller ?? "unknown" : requested;
        }
        return caller;
    }

    /// <summary>Drops every tenant's ticket lists and dashboard aggregates (namespace generations, all instances).</summary>
    private async Task InvalidateTicketCachesAsync()
    {
        await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Tickets.Namespace);
        await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Dashboard.Namespace);
    }
}
