using Heimdall.Contracts.Caching;
using Heimdall.Backend.Api.Services;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Heimdall.Backend.Api.Security;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>
/// Controller for managing Client PCs / Industrial Controllers, hardware metadata,
/// diagnostics, and point-in-time system snapshots. The debug exports (snapshot download, raw telemetry dump)
/// exist in dev builds only (<c>ClientPcController.Dev.cs</c>).
/// </summary>
[ApiController]
[Route("api/v1/[controller]")]
[Authorize]
[PlatformModule(PlatformModuleId.Core)]
public partial class ClientPcController : ControllerBase
{
    private readonly IControllerRepository _repository;
    private readonly ILogger<ClientPcController> _logger;
    private readonly ICacheService? _cache;
    private readonly Heimdall.Contracts.Configuration.BackendFeatureFlags _featureFlags;

    /// <summary>
    /// Initializes a new instance of <see cref="ClientPcController"/>.
    /// </summary>
    /// <param name="repository">Controller and asset repository.</param>
    /// <param name="logger">Structured logger instance.</param>
    /// <param name="cache">Optional distributed or in-memory cache service.</param>
    /// <param name="featureFlags">Backend feature flags governing the debug exports (dev builds).</param>
    public ClientPcController(
        IControllerRepository repository,
        ILogger<ClientPcController> logger,
        ICacheService? cache = null,
        Heimdall.Contracts.Configuration.BackendFeatureFlags? featureFlags = null)
    {
        _repository = repository;
        _logger = logger;
        _cache = cache;
        _featureFlags = featureFlags ?? new Heimdall.Contracts.Configuration.BackendFeatureFlags { EnableDevFeatures = true, EnableDebugFeatures = true };
    }

    /// <summary>
    /// Retrieves all registered client PCs / industrial controllers with cached summary models.
    /// </summary>
    /// <returns>Collection of client PC summary DTOs.</returns>
    [HttpGet]
    public async Task<ActionResult<IEnumerable<Heimdall.Backend.Api.Dtos.ClientPcDto>>> GetClientPcs()
    {
        if (_cache != null)
        {
            // Client PCs are tenant-filtered: cache per tenant scope, never under one shared key.
            var cached = await _cache.GetAsync<List<Heimdall.Backend.Api.Dtos.ClientPcDto>>(
                await _cache.TenantKeyAsync(HttpContext, CacheKeyFactory.Inventory.Namespace, CacheKeyFactory.Inventory.ClientPcSummaries));
            if (cached != null)
            {
                return Ok(WithAgentClock(cached));
            }
        }

        // A deterministic order (host name, then id): several PCs can share a host name, and the dashboard must not
        // switch between them as the database returns rows in another order.
        var pcs = (await _repository.GetAllAsync())
            .OrderBy(c => c.Hostname == null)
            .ThenBy(c => c.Hostname, StringComparer.OrdinalIgnoreCase)
            .ThenBy(c => c.Id);
        var dtos = pcs.Select(c => new Heimdall.Backend.Api.Dtos.ClientPcDto
        {
            Id = c.Id,
            Name = c.Hostname ?? c.Name,
            DisplayName = c.Hostname ?? c.Name,
            // Null for a client PC without an organisation (visible to every organisation): never an invented name.
            OrganizationId = c.OrganizationId,
            Hostname = c.Hostname,
            MacAddress = c.MacAddress,
            MachineIdentifier = c.MachineIdentifier,
            PinnedObjectHandle = c.PinnedObjectHandle,
            LastSeen = c.LastOnline,
            Machines = c.ControlledMachines.Select(m => new Heimdall.Backend.Api.Dtos.MachineSummaryDto
            {
                Id = m.Id,
                CustomIdentifier = m.CustomIdentifier,
                PinnedObjectHandle = m.PinnedObjectHandle,
                Name = m.Name
            }).ToList(),
            ResponsibleTeams = c.ResponsibleTeams.Select(t => new Heimdall.Backend.Api.Dtos.TeamSummaryDto
            {
                Id = t.Id,
                Name = t.Name
            }).ToList(),
            InventoryItems = c.InventoryItems.Select(MapToInventoryItemDto).ToList(),
            FreeDiskSpace = c.FreeDiskSpace,
            SystemMetadata = c.SystemMetadata,
            ResourceAverages = c.ResourceAverages
        }).ToList();

        if (_cache != null)
        {
            // Own key: InventoryController caches the raw ClientPc entities under ClientPcs.
            await _cache.SetAsync(
                await _cache.TenantKeyAsync(HttpContext, CacheKeyFactory.Inventory.Namespace, CacheKeyFactory.Inventory.ClientPcSummaries),
                dtos, TimeSpan.FromMinutes(2));
        }

        return Ok(WithAgentClock(dtos));
    }

    /// <summary>Sets each PC's current clock offset (kept in memory, never cached with the list).</summary>
    private static List<Heimdall.Backend.Api.Dtos.ClientPcDto> WithAgentClock(List<Heimdall.Backend.Api.Dtos.ClientPcDto> dtos)
    {
        foreach (var dto in dtos) dto.AgentClockOffsetSeconds = AgentClock.OffsetSeconds(dto.MachineIdentifier);
        return dtos;
    }

    private static Heimdall.Backend.Api.Dtos.InventoryItemDto MapToInventoryItemDto(BaseInventoryItem item)
    {
        return new Heimdall.Backend.Api.Dtos.InventoryItemDto
        {
            Id = item.Id,
            Name = item.Name,
            DisplayName = item.DisplayName,
            ItemType = item.GetType().Name,
            Metadata = item.Metadata,
            Children = item.Children.Select(MapToInventoryItemDto).ToList()
        };
    }

    /// <summary>
    /// Retrieves a specific client PC entity by its unique identifier.
    /// </summary>
    /// <param name="id">Unique identifier of the client PC.</param>
    [HttpGet("{id}")]
    public async Task<ActionResult<ClientPc>> GetClientPc(Guid id)
    {
        var pc = await _repository.GetByIdAsync(id);
        if (pc == null)
        {
            return NotFound();
        }
        return Ok(pc);
    }

    /// <summary>Most events one <see cref="GetAgentEvents"/> call returns.</summary>
    public const int MaxAgentEvents = 500;

    /// <summary>
    /// The client PC's stored agent events, newest first, optionally of one <paramref name="source"/> (e.g.
    /// <c>AgentLifecycle</c>, <c>AgentCrash</c>, <c>DiagnosticSnapshot</c>); <paramref name="take"/> 1-500 (default 50),
    /// <paramref name="before"/> pages backwards. Same access as the client PC itself (tenant-scoped; 404 outside it).
    /// </summary>
    [HttpGet("{id:guid}/agent-events")]
    public async Task<ActionResult<List<Heimdall.Backend.Api.Dtos.StoredAgentEventDto>>> GetAgentEvents(Guid id, [FromServices] Heimdall.Shared.Data.AppDbContext db,
        [FromQuery] string? source = null, [FromQuery] int take = 50, [FromQuery] DateTime? before = null, CancellationToken cancellationToken = default)
    {
        if (!await db.ClientPcs.AnyAsync(p => p.Id == id, cancellationToken)) return NotFound();
        take = Math.Clamp(take, 1, MaxAgentEvents);
        var query = db.AgentEvents.Where(e => e.ClientPcId == id);
        if (!string.IsNullOrWhiteSpace(source)) query = query.Where(e => e.Source == source.Trim());
        if (before is { } cursor) query = query.Where(e => e.Timestamp < cursor.ToUniversalTime());
        var events = await query.AsNoTracking().OrderByDescending(e => e.Timestamp).Take(take).ToListAsync(cancellationToken);
        return events.Select(Heimdall.Backend.Api.Dtos.StoredAgentEventDto.From).ToList();
    }

    /// <summary>
    /// Registers a new client PC in the system. 409 when the machine identifier (trimmed) or the MAC address is
    /// already registered, in any organisation: agent reports are matched and commands signed by the identifier,
    /// so a second PC with it could capture the device's reports and commands. 400 when <c>ipAddress</c> is not an IP
    /// address or <c>hostname</c> neither a host name nor an IP address (the remote-desktop gateway relays to them).
    /// </summary>
    /// <param name="pc">Client PC registration entity.</param>
    [HttpPost]
    [Authorize(Policy = "EndpointConfigManagement")]
    public async Task<ActionResult<ClientPc>> CreateClientPc(ClientPc pc)
    {
        // The body binds to the entity: copy only descriptive fields. Tenant, identity bindings (certificate
        // thumbprint), queued commands, events and other navigation graphs are never taken from the client,
        // and a tenant caller's PC belongs to its organization.
        var scope = Heimdall.Backend.Api.Security.TenantScopeMiddleware.RequestScope(HttpContext);
        var machineIdentifier = string.IsNullOrWhiteSpace(pc.MachineIdentifier) ? null : pc.MachineIdentifier.Trim();
        if (!string.IsNullOrWhiteSpace(pc.IpAddress) && !Heimdall.Contracts.Sanitization.IpAddressLiteral.IsValid(pc.IpAddress))
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, "ipAddress must be an IPv4 or IPv6 address."));
        }
        if (!string.IsNullOrWhiteSpace(pc.Hostname) && !ClientPcAddresses.IsHostOrAddress(pc.Hostname))
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, "hostname must be a host name or an IP address."));
        }
        if (machineIdentifier != null && await _repository.MachineIdentifierInUseAsync(machineIdentifier))
        {
            return Conflict(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.DuplicateEntity,
                "A client PC with this machine identifier is already registered."));
        }
        var sanitized = new ClientPc
        {
            Id = Guid.NewGuid(),
            Name = pc.Name,
            MacAddress = pc.MacAddress,
            IpAddress = Heimdall.Contracts.Sanitization.IpAddressLiteral.Normalize(pc.IpAddress),
            MachineIdentifier = machineIdentifier,
            Hostname = string.IsNullOrWhiteSpace(pc.Hostname) ? null : pc.Hostname.Trim(),
            PinnedObjectHandle = pc.PinnedObjectHandle,
            OrganizationId = scope == null ? pc.OrganizationId
                : scope == Heimdall.Backend.Api.Security.TenantScopeMiddleware.NoOrganizationSentinel ? null : scope,
            MonitoringConfig = pc.MonitoringConfig,
            AlertingLimits = pc.AlertingLimits,
            VlanId = pc.VlanId,
            VlanName = pc.VlanName,
            Subnet = pc.Subnet,
            AdOuPath = pc.AdOuPath
        };
        // An organisation user's registration is a claim, not proof (security review r9 B-4): when the device reports for
        // the first time it is adopted without an organisation until a system administrator confirms the claim.
        if (scope != null && sanitized.OrganizationId != null)
        {
            sanitized.SystemMetadata = Heimdall.Contracts.Inventory.ComponentLinkResolver.WithOrganizationClaim(null, sanitized.OrganizationId, DateTimeOffset.UtcNow);
        }
        ClientPc createdPc;
        try
        {
            createdPc = await _repository.CreateAsync(sanitized);
        }
        catch (DbUpdateException)
        {
            // Lost a race against another registration (unique machine identifier / MAC address index).
            return Conflict(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.DuplicateEntity,
                "A client PC with this machine identifier or MAC address is already registered."));
        }
        return CreatedAtAction(nameof(GetClientPc), new { id = createdPc.Id }, createdPc);
    }

    /// <summary>
    /// Updates configuration, network hostname, and machine assignments for a client PC. 404 outside the caller's
    /// organisation; 403 for a tenant caller and a shared (organisation-less) PC, which only platform administrators change.
    /// The host name of a PC with a reporting agent comes from the agent (the remote-desktop gateway relays to it): changing
    /// it needs <c>SystemAdministration</c> (403); for an agentless PC it must be a host name or an IP address (400). The
    /// same for its MAC address: the agent reports it, and reports are matched by it (a device that reports a MAC address
    /// an identified PC holds is refused), so another value would only turn a device's reports away until the agent's
    /// next report sets it back. An agentless PC's MAC address stays editable (registering a PC by its MAC address before
    /// its agent reports is how it lands in an organisation). 409 for a MAC address another PC holds.
    /// </summary>
    /// <param name="id">Unique identifier of the client PC to update.</param>
    /// <param name="update">Updated controller attributes.</param>
    /// <param name="authorization">Checks <c>SystemAdministration</c> for a host name or MAC address change of an agent's PC.</param>
    [HttpPut("{id}")]
    [Authorize(Policy = "EndpointConfigManagement")]
    public async Task<IActionResult> UpdateClientPc(Guid id, [FromBody] Heimdall.Backend.Api.Dtos.ClientPcUpdateDto update,
        [FromServices] IAuthorizationService? authorization = null)
    {
        if (!string.IsNullOrEmpty(update.Hostname) || !string.IsNullOrEmpty(update.MacAddress))
        {
            var existing = await _repository.GetByIdAsync(id);
            if (existing == null) return NotFound();
            if (!string.IsNullOrEmpty(update.Hostname))
            {
                if (!string.Equals(existing.Hostname, update.Hostname.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    if (ClientPcAddresses.IsAgentReported(existing) && !await IsSystemAdministratorAsync(authorization))
                    {
                        return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.AccessDenied,
                            "The host name of a client PC with a reporting agent comes from its agent; only system administrators change it."));
                    }
                    if (!ClientPcAddresses.IsHostOrAddress(update.Hostname))
                    {
                        return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, "hostname must be a host name or an IP address."));
                    }
                }
                update.Hostname = update.Hostname.Trim();
            }
            if (!string.IsNullOrEmpty(update.MacAddress))
            {
                if (string.Equals(existing.MacAddress?.Trim(), update.MacAddress.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    // Unchanged: the stored spelling stays (reports are matched by the MAC address as stored).
                    update.MacAddress = null;
                }
                else if (ClientPcAddresses.IsAgentReported(existing) && !await IsSystemAdministratorAsync(authorization))
                {
                    return StatusCode(StatusCodes.Status403Forbidden, new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.AccessDenied,
                        "The MAC address of a client PC with a reporting agent comes from its agent; only system administrators change it."));
                }
            }
        }

        ClientPc? pc;
        try
        {
            pc = await _repository.UpdateAsync(
                id,
                update.Name,
                update.Hostname,
                update.MacAddress,
                update.PinnedObjectHandle,
                update.ControlledMachineIds
            );
        }
        catch (DbUpdateException)
        {
            // The unique MAC address index: another PC holds it (as on registration).
            return Conflict(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.DuplicateEntity,
                "A client PC with this MAC address is already registered."));
        }

        if (pc == null) return NotFound();
        return NoContent();
    }

    /// <summary>
    /// Assigns a client PC without an organisation to <c>organizationId</c>, or moves it from its organisation to another
    /// (<c>SystemAdministration</c> only; audited as <c>ClientPcOrganizationAssigned</c> / <c>ClientPcOrganizationMoved</c>).
    /// Its stations, attached inventory and agent-reported hardware, and its history move with it
    /// (<see cref="ClientPcOrganizationMover"/>). 400 without an organisation or for an unknown one (a PC is never moved
    /// back to "no organisation"), 404 for an unknown PC, 409 (<c>CrossOrganizationReference</c>, the references in
    /// <c>details</c>) when the move would leave rows of one organisation referencing another's.
    /// </summary>
    /// <param name="id">Unique identifier of the client PC.</param>
    /// <param name="request">The target organisation.</param>
    /// <param name="db">Database context (the move reads and writes across organisations).</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    [HttpPut("{id:guid}/organization")]
    [Authorize(Policy = Heimdall.Contracts.Security.AuthorizationPolicies.SystemAdministration)]
    public async Task<ActionResult<Heimdall.Backend.Api.Dtos.ClientPcOrganizationDto>> AssignOrganization(Guid id,
        [FromBody] Heimdall.Backend.Api.Dtos.ClientPcOrganizationRequestDto request, [FromServices] Heimdall.Shared.Data.AppDbContext db,
        CancellationToken cancellationToken = default)
    {
        var target = request.OrganizationId?.Trim();
        if (string.IsNullOrEmpty(target))
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.MissingRequiredField,
                "organizationId is required: a client PC is assigned to an organisation, never back to none."));
        }
        if (!await db.AuthOrganizations.AsNoTracking().AnyAsync(o => o.Id == target, cancellationToken))
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, $"Organization '{target}' does not exist."));
        }

        var actorId = User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? User.Identity?.Name ?? "unknown";
        var outcome = await ClientPcOrganizationMover.MoveAsync(db, id, target, actorId, User.Identity?.Name, cancellationToken);
        if (outcome == null) return NotFound();
        if (outcome.Conflicts.Count > 0)
        {
            return Conflict(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.CrossOrganizationReference,
                "The client PC cannot move: rows of another organisation reference it or its stations. Resolve them first.",
                string.Join(" ", outcome.Conflicts)));
        }
        if (!outcome.Unchanged)
        {
            _logger.LogInformation("Client PC {ClientPcId} moved from organisation {From} to {To} by {Actor} ({Stations} stations, {Items} inventory rows)",
                id, outcome.PreviousOrganizationId ?? "(none)", target, actorId, outcome.StationIds?.Count ?? 0, outcome.InventoryItemCount);
            await InvalidateClientPcCacheAsync();
        }
        return Ok(new Heimdall.Backend.Api.Dtos.ClientPcOrganizationDto
        {
            ClientPcId = id,
            PreviousOrganizationId = outcome.PreviousOrganizationId,
            OrganizationId = target,
            Changed = !outcome.Unchanged,
            MovedStationIds = outcome.StationIds?.ToList() ?? [],
            MovedInventoryItems = outcome.InventoryItemCount
        });
    }

    private async Task<bool> IsSystemAdministratorAsync(IAuthorizationService? authorization) =>
        authorization != null
            ? (await authorization.AuthorizeAsync(User, Heimdall.Contracts.Security.AuthorizationPolicies.SystemAdministration)).Succeeded
            : User != null && Heimdall.Contracts.Security.HeimdallRoles.PlatformAdministration.Any(User.IsInRole);

    /// <summary>
    /// Remote access links of one controller, resolved from the controller's own data
    /// (<c>system_metadata.RemoteAccess</c>). <c>vnc</c> is null when no endpoint is linked. The dashboard and the BFF's
    /// remote-desktop gateway open sessions from this answer (as the caller), so a PC without an organisation answers
    /// 403 unless the caller has <c>SystemAdministration</c> (<see cref="Heimdall.Backend.Api.Security.OrganizationlessClientPcControl"/>).
    /// </summary>
    /// <param name="id">Unique identifier of the client PC.</param>
    /// <param name="authorization">Checks <c>SystemAdministration</c> for a PC without an organisation.</param>
    [HttpGet("{id}/remote-access")]
    public async Task<ActionResult<Heimdall.Contracts.Inventory.ControllerRemoteAccessDto>> GetRemoteAccess(Guid id,
        [FromServices] IAuthorizationService? authorization = null)
    {
        var pc = await _repository.GetByIdAsync(id);
        if (pc == null) return NotFound();
        if (!await Heimdall.Backend.Api.Security.OrganizationlessClientPcControl.MayControlAsync(User, authorization, pc.OrganizationId))
        {
            return OrganizationlessRefusal();
        }
        return Ok(ToRemoteAccessDto(pc));
    }

    private ObjectResult OrganizationlessRefusal() => StatusCode(StatusCodes.Status403Forbidden,
        new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.AccessDenied, Heimdall.Backend.Api.Security.OrganizationlessClientPcControl.RefusalMessage, null));

    /// <summary>
    /// Links a VNC (noVNC / websockify) endpoint to a controller. Same organisation rule as <see cref="UpdateClientPc"/>
    /// (403 for a tenant caller and a shared controller).
    /// </summary>
    /// <param name="id">Unique identifier of the client PC.</param>
    /// <param name="endpoint">Endpoint to link; an omitted host means the host serving the web UI.</param>
    [HttpPut("{id}/remote-access/vnc")]
    [Authorize(Policy = "EndpointConfigManagement")]
    public async Task<ActionResult<Heimdall.Contracts.Inventory.ControllerRemoteAccessDto>> SetVncEndpoint(
        Guid id, [FromBody] Heimdall.Contracts.Inventory.RemoteAccessEndpointDto endpoint)
    {
        if (!Heimdall.Contracts.Inventory.ComponentLinkResolver.TryNormalize(endpoint, out var normalized, out var error))
        {
            return BadRequest(new Heimdall.Contracts.Errors.ApiError(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, error ?? "Invalid VNC endpoint."));
        }

        var pc = await _repository.SetVncEndpointAsync(id, normalized);
        if (pc == null) return NotFound();
        await InvalidateClientPcCacheAsync();
        return Ok(ToRemoteAccessDto(pc));
    }

    /// <summary>
    /// Removes the VNC endpoint linked to a controller. Same organisation rule as <see cref="UpdateClientPc"/>.
    /// </summary>
    /// <param name="id">Unique identifier of the client PC.</param>
    [HttpDelete("{id}/remote-access/vnc")]
    [Authorize(Policy = "EndpointConfigManagement")]
    public async Task<IActionResult> ClearVncEndpoint(Guid id)
    {
        var pc = await _repository.SetVncEndpointAsync(id, null);
        if (pc == null) return NotFound();
        await InvalidateClientPcCacheAsync();
        return NoContent();
    }

    private static Heimdall.Contracts.Inventory.ControllerRemoteAccessDto ToRemoteAccessDto(ClientPc pc) => new()
    {
        ControllerId = pc.Id,
        Hostname = pc.Hostname,
        IpAddress = pc.IpAddress,
        Vnc = Heimdall.Contracts.Inventory.ComponentLinkResolver.ResolveVnc(pc.SystemMetadata)
    };

    private async Task InvalidateClientPcCacheAsync()
    {
        if (_cache == null) return;
        try
        {
            // Drop the caller's and the platform-wide entry everywhere, and every other scope's
            // local copy; remaining remote copies expire with the two-minute TTL.
            await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Inventory.Namespace);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to evict the client PC cache after a remote access change");
        }
    }

    /// <summary>
    /// Deletes a client PC record and its associations. Same organisation rule as <see cref="UpdateClientPc"/>.
    /// </summary>
    /// <param name="id">Unique identifier of the client PC to delete.</param>
    [HttpDelete("{id}")]
    [Authorize(Policy = "EndpointConfigManagement")]
    public async Task<IActionResult> DeleteClientPc(Guid id)
    {
        var deleted = await _repository.DeleteAsync(id);
        if (!deleted) return NotFound();
        return NoContent();
    }

    /// <summary>
    /// Captures a point-in-time diagnostic snapshot of an industrial controller's state (and queues
    /// <c>TRIGGER_DIAGNOSTIC_SNAPSHOT</c> for its agent): 403 for a PC without an organisation unless the caller has
    /// <c>SystemAdministration</c>.
    /// </summary>
    /// <param name="id">Unique identifier of the target client PC.</param>
    /// <param name="authorization">Checks <c>SystemAdministration</c> for a PC without an organisation.</param>
    [HttpPost("{id}/snapshot")]
    [Authorize(Policy = "EndpointConfigManagement")]
    public async Task<ActionResult<Heimdall.Backend.Api.Dtos.DiagnosticSnapshotDetailDto>> CaptureDiagnosticSnapshot(Guid id,
        [FromServices] IAuthorizationService? authorization = null)
    {
        if (await _repository.GetByIdAsync(id) is { } target
            && !await Heimdall.Backend.Api.Security.OrganizationlessClientPcControl.MayControlAsync(User, authorization, target.OrganizationId))
        {
            return OrganizationlessRefusal();
        }
        try
        {
            string userId = User.Identity?.Name ?? "system";
            string? userName = User.FindFirst("name")?.Value ?? User.Identity?.Name ?? "System Engineer";
            // The organization comes from the authenticated session, never from a client-supplied header
            // (a direct caller could stamp the snapshot with another tenant's organization).
            string? orgId = User.FindFirst(Heimdall.Backend.Api.Security.TenantScopeMiddleware.OrgClaimType)?.Value;

            var snapshot = await _repository.CreateDiagnosticSnapshotAsync(id, userId, userName, orgId);

            _logger.LogInformation("Captured diagnostic snapshot '{SnapshotId}' for ClientPc '{ClientPcId}' ({Hostname})",
                snapshot.Id, id, snapshot.Hostname);

            return Ok(Heimdall.Backend.Api.Dtos.DiagnosticSnapshotDetailDto.From(snapshot));
        }
        catch (KeyNotFoundException)
        {
            return NotFound(new { message = $"Client PC '{id}' was not found." });
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to capture diagnostic snapshot for ClientPc '{ClientPcId}'", id);
            return StatusCode(500, new { message = "Failed to capture diagnostic snapshot." });
        }
    }

    /// <summary>
    /// Retrieves all historical diagnostic snapshot summaries captured for a client PC.
    /// </summary>
    /// <param name="id">Unique identifier of the target client PC.</param>
    [HttpGet("{id}/snapshots")]
    public async Task<ActionResult<IEnumerable<Heimdall.Backend.Api.Dtos.DiagnosticSnapshotSummaryDto>>> GetDiagnosticSnapshots(Guid id)
    {
        var snapshots = await _repository.GetSnapshotsByClientPcIdAsync(id);
        return Ok(snapshots.Select(Heimdall.Backend.Api.Dtos.DiagnosticSnapshotSummaryDto.From).ToList());
    }

    /// <summary>
    /// Retrieves a detailed diagnostic snapshot by snapshot ID for a client PC.
    /// </summary>
    /// <param name="id">Client PC identifier.</param>
    /// <param name="snapshotId">Diagnostic snapshot identifier.</param>
    [HttpGet("{id}/snapshots/{snapshotId}")]
    public async Task<ActionResult<Heimdall.Backend.Api.Dtos.DiagnosticSnapshotDetailDto>> GetDiagnosticSnapshot(Guid id, Guid snapshotId)
    {
        var snapshot = await _repository.GetSnapshotByIdAsync(snapshotId);
        if (snapshot == null || snapshot.ClientPcId != id)
        {
            return NotFound(new { message = $"Snapshot '{snapshotId}' was not found for this node." });
        }

        return Ok(Heimdall.Backend.Api.Dtos.DiagnosticSnapshotDetailDto.From(snapshot));
    }
}
