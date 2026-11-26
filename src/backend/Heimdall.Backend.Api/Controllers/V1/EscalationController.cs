using Heimdall.Backend.Api.Hubs;
using Heimdall.Backend.Api.Security;
using Heimdall.Backend.Api.Services;
using Heimdall.Contracts.Caching;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Errors;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Services.Escalations;
using Heimdall.Shared.Data;
using Heimdall.Shared.Escalations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Heimdall.Contracts.Configuration;

namespace Heimdall.Backend.Api.Controllers.V1;

/// <summary>Body of <c>PUT escalations/matrix</c>.</summary>
public sealed class SaveEscalationMatrixRequest
{
    public EscalationMatrixDefinition? Definition { get; set; }
    /// <summary>The own version the editor loaded (0 when it showed an inherited matrix).</summary>
    public int ExpectedVersion { get; set; }
    /// <summary>Why it changed (required).</summary>
    public string? ChangeNote { get; set; }
}

/// <summary>Body of <c>POST escalations/matrix/versions/{version}/restore</c>.</summary>
public sealed class RestoreEscalationMatrixRequest
{
    public int ExpectedVersion { get; set; }
    public string? ChangeNote { get; set; }
}

/// <summary>Body of <c>POST escalations/tickets/{id}/escalate</c>.</summary>
public sealed class EscalateToLevelRequest
{
    /// <summary>Level to escalate to (1-based); null = one level up.</summary>
    public int? Level { get; set; }
    public string? Reason { get; set; }
    /// <summary>Notification, HandOff or ParallelWork; null = the level's handover.</summary>
    public string? Handover { get; set; }
    /// <summary>Overrides the level's target.</summary>
    public EscalationTargetOverride? Target { get; set; }
}

public sealed class DeescalateRequest
{
    public string? Notes { get; set; }
}

/// <summary>A save refused by validation: the errors (and warnings) with their paths, for the editor to show inline.</summary>
public sealed record EscalationMatrixProblem(string Message, IReadOnlyList<EscalationMatrixIssue> Errors, IReadOnlyList<EscalationMatrixIssue> Warnings);

/// <summary>The matrix in force plus whether the caller may edit it.</summary>
public sealed record EscalationMatrixResponse(EscalationMatrixDocument Matrix, bool CanEdit, EscalationMatrixValidation Validation);

/// <summary>
/// Escalation matrix (versioned, per organization), ticket escalations onto matrix levels and the escalation
/// overview. Everyone with ticket access reads (tenant-scoped); editing the matrix needs
/// <see cref="AuthorizationPolicies.EscalationMatrixManagement"/>, escalating a ticket
/// <see cref="AuthorizationPolicies.MaintenanceOperations"/>.
/// The organization: the caller's; platform administrators (unscoped) edit the platform default unless they name an
/// organization with <c>?organizationId=</c>. Users without an organization read the platform default and cannot edit.
/// </summary>
[ApiController]
[Route("api/v1/escalations")]
[Authorize]
[PlatformModule(PlatformModuleId.Ticketing)]
public sealed class EscalationController : ControllerBase
{
    private readonly TicketEscalationService _service;
    private readonly IAuthorizationService? _authorization;
    private readonly IHubContext<MaintenanceHub, IMaintenanceClient>? _hub;
    private readonly ICacheService? _cache;

    public EscalationController(
        TicketEscalationService service,
        IAuthorizationService? authorization = null,
        IHubContext<MaintenanceHub, IMaintenanceClient>? hub = null,
        ICacheService? cache = null)
    {
        _service = service;
        _authorization = authorization;
        _hub = hub;
        _cache = cache;
    }

    /// <summary>The organization key the request addresses; null when the caller may only read the platform default.</summary>
    private string? WritableKey(string? organizationId)
    {
        var scope = TenantScopeMiddleware.RequestScope(HttpContext);
        if (scope == TenantScopeMiddleware.NoOrganizationSentinel) return null;
        if (scope != null) return scope;
        // Unscoped: platform administrator (or a test caller without the middleware).
        if (IsPlatformAdmin()) return string.IsNullOrWhiteSpace(organizationId) ? TicketEscalationService.PlatformKey : organizationId.Trim();
        var org = User.FindFirst(TenantScopeMiddleware.OrgClaimType)?.Value;
        return string.IsNullOrWhiteSpace(org) ? null : org;
    }

    private string ReadKey(string? organizationId) => WritableKey(organizationId) ?? TicketEscalationService.PlatformKey;

    private bool IsPlatformAdmin() => HeimdallRoles.PlantWideAccess.Any(User.IsInRole);

    private async Task<bool> CanEditAsync()
    {
        if (_authorization != null)
            return (await _authorization.AuthorizeAsync(User, AuthorizationPolicies.EscalationMatrixManagement)).Succeeded;
        return EscalationMatrixManagementRoles.Any(User.IsInRole);
    }

    /// <summary>Roles of <see cref="AuthorizationPolicies.EscalationMatrixManagement"/> (Program.cs).</summary>
    public static readonly string[] EscalationMatrixManagementRoles =
    {
        HeimdallRoles.SystemAdmin, HeimdallRoles.HeimdallAdmin, HeimdallRoles.Admin, HeimdallRoles.PlantDirector,
        HeimdallRoles.EngineeringAdmin, HeimdallRoles.PlantEngineeringManager, HeimdallRoles.SeniorEngineeringManager, HeimdallRoles.Manager
    };

    private string CallerName() => User.Identity?.Name ?? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value ?? "unknown";

    // ------------------------------------------------------------------ matrix

    [HttpGet("matrix")]
    public async Task<ActionResult<EscalationMatrixResponse>> GetMatrix([FromQuery] string? organizationId, CancellationToken cancellationToken)
    {
        var key = WritableKey(organizationId);
        var document = await _service.GetMatrixAsync(key ?? TicketEscalationService.PlatformKey, cancellationToken);
        var canEdit = key != null && await CanEditAsync();
        return Ok(new EscalationMatrixResponse(document, canEdit, EscalationMatrixValidator.Validate(document.Definition)));
    }

    [HttpPut("matrix")]
    [Authorize(Policy = AuthorizationPolicies.EscalationMatrixManagement)]
    public async Task<IActionResult> SaveMatrix([FromBody] SaveEscalationMatrixRequest request, [FromQuery] string? organizationId, CancellationToken cancellationToken)
    {
        var key = WritableKey(organizationId);
        if (key == null) return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.InvalidInput, "Users without an organization cannot change the escalation matrix."));
        if (request.Definition == null) return BadRequest(new ApiError(ErrorCode.InvalidInput, "definition is required."));
        if (string.IsNullOrWhiteSpace(request.ChangeNote)) return BadRequest(new ApiError(ErrorCode.InvalidInput, "A change note is required."));
        try
        {
            var saved = await _service.SaveAsync(key, request.Definition, request.ExpectedVersion, request.ChangeNote, CallerName(), cancellationToken: cancellationToken);
            return Ok(new EscalationMatrixResponse(saved, true, EscalationMatrixValidator.Validate(saved.Definition)));
        }
        catch (EscalationMatrixValidationException ex)
        {
            return BadRequest(new EscalationMatrixProblem(ex.Message, ex.Validation.Errors, ex.Validation.Warnings));
        }
        catch (EscalationMatrixConflictException ex)
        {
            return Conflict(new ApiError(ErrorCode.InvalidInput, ex.Message));
        }
    }

    [HttpPost("matrix/validate")]
    public async Task<ActionResult<EscalationMatrixValidation>> Validate([FromBody] EscalationMatrixDefinition? definition, [FromQuery] string? organizationId, CancellationToken cancellationToken) =>
        Ok(await _service.ValidateAsync(definition, ReadKey(organizationId), cancellationToken));

    [HttpGet("matrix/versions")]
    public async Task<ActionResult<List<EscalationMatrixVersionSummary>>> Versions([FromQuery] string? organizationId, CancellationToken cancellationToken) =>
        Ok(await _service.ListVersionsAsync(ReadKey(organizationId), cancellationToken));

    [HttpGet("matrix/versions/{version:int}")]
    public async Task<ActionResult<EscalationMatrixVersionDetail>> Version(int version, [FromQuery] string? organizationId, CancellationToken cancellationToken)
    {
        var detail = await _service.GetVersionAsync(ReadKey(organizationId), version, cancellationToken);
        return detail == null ? NotFound(new ApiError(ErrorCode.InvalidInput, $"Version {version} not found.")) : Ok(detail);
    }

    [HttpPost("matrix/versions/{version:int}/restore")]
    [Authorize(Policy = AuthorizationPolicies.EscalationMatrixManagement)]
    public async Task<IActionResult> Restore(int version, [FromBody] RestoreEscalationMatrixRequest request, [FromQuery] string? organizationId, CancellationToken cancellationToken)
    {
        var key = WritableKey(organizationId);
        if (key == null) return StatusCode(StatusCodes.Status403Forbidden, new ApiError(ErrorCode.InvalidInput, "Users without an organization cannot change the escalation matrix."));
        try
        {
            var saved = await _service.RestoreAsync(key, version, request.ExpectedVersion, request.ChangeNote, CallerName(), cancellationToken);
            return saved == null
                ? NotFound(new ApiError(ErrorCode.InvalidInput, $"Version {version} not found."))
                : Ok(new EscalationMatrixResponse(saved, true, EscalationMatrixValidator.Validate(saved.Definition)));
        }
        catch (EscalationMatrixValidationException ex)
        {
            return BadRequest(new EscalationMatrixProblem(ex.Message, ex.Validation.Errors, ex.Validation.Warnings));
        }
        catch (EscalationMatrixConflictException ex)
        {
            return Conflict(new ApiError(ErrorCode.InvalidInput, ex.Message));
        }
    }

    /// <summary>What the (draft) matrix does to a real ticket or a hypothetical one (priority, line stop, minutes open).</summary>
    [HttpPost("matrix/preview")]
    public async Task<ActionResult<TicketEscalationState>> Preview([FromBody] EscalationPreviewRequest request, [FromQuery] string? organizationId, CancellationToken cancellationToken)
    {
        if (request.Definition != null)
        {
            var validation = EscalationMatrixValidator.Validate(request.Definition.Clone().Normalize());
            if (!validation.IsValid) return BadRequest(new EscalationMatrixProblem(validation.Errors[0].Message, validation.Errors, validation.Warnings));
        }
        var state = await _service.PreviewAsync(request, ReadKey(organizationId), cancellationToken);
        return state == null ? NotFound(new ApiError(ErrorCode.TicketNotFound)) : Ok(state);
    }

    /// <summary>Personnel groups, users and roles for the editor's target pickers.</summary>
    [HttpGet("directory")]
    public async Task<ActionResult<EscalationDirectory>> Directory([FromQuery] string? organizationId, CancellationToken cancellationToken) =>
        // A user without an organisation reads no directory of people (review r9 C-6): the sentinel matches no member.
        Ok(await _service.GetDirectoryAsync(WritableKey(organizationId) ?? TenantScopeMiddleware.NoOrganizationSentinel, cancellationToken));

    // ------------------------------------------------------------------ tickets

    [HttpGet("overview")]
    public async Task<ActionResult<EscalationOverview>> Overview([FromQuery] int days = 7, [FromQuery] string? organizationId = null, CancellationToken cancellationToken = default) =>
        Ok(await _service.GetOverviewAsync(ReadKey(organizationId), days, cancellationToken));

    [HttpGet("tickets/{id:guid}")]
    public async Task<ActionResult<TicketEscalationState>> TicketState(Guid id, CancellationToken cancellationToken)
    {
        var state = await _service.GetTicketStateAsync(id, cancellationToken);
        return state == null ? NotFound(new ApiError(ErrorCode.TicketNotFound)) : Ok(state);
    }

    /// <summary>Escalates a ticket onto a matrix level (default: one up), optionally to another target than the level's.</summary>
    [HttpPost("tickets/{id:guid}/escalate")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TicketEscalationState>> Escalate(Guid id, [FromBody] EscalateToLevelRequest request, CancellationToken cancellationToken)
    {
        if (request.Handover != null && !EscalationMatrixRules.HandoverModes.Contains(request.Handover))
            return BadRequest(new ApiError(ErrorCode.InvalidInput, "handover must be Notification, HandOff or ParallelWork."));
        EscalationTargetDefinition? target = null;
        if (request.Target != null)
        {
            if (!EscalationTargetKinds.All.Contains(request.Target.Kind))
                return BadRequest(new ApiError(ErrorCode.InvalidInput, $"Unknown target kind '{request.Target.Kind}'."));
            if (EscalationTargetKinds.NeedsValue(request.Target.Kind) && string.IsNullOrWhiteSpace(request.Target.Value))
                return BadRequest(new ApiError(ErrorCode.InvalidInput, "The target needs a value."));
            target = new EscalationTargetDefinition { Kind = request.Target.Kind, Value = request.Target.Value?.Trim(), Label = request.Target.Label?.Trim() };
        }
        var handover = request.Handover == null ? (EscalationHandoverState?)null : EscalationMatrixRules.ParseHandover(request.Handover);
        var reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim();
        var ticket = await _service.EscalateAsync(id, request.Level, reason, CallerName(), handover, target, cancellationToken: cancellationToken);
        if (ticket == null) return NotFound(new ApiError(ErrorCode.TicketNotFound));
        await AnnounceAsync(ticket);
        return Ok(await _service.GetTicketStateAsync(id, cancellationToken));
    }

    [HttpPost("tickets/{id:guid}/deescalate")]
    [Authorize(Policy = AuthorizationPolicies.MaintenanceOperations)]
    public async Task<ActionResult<TicketEscalationState>> Deescalate(Guid id, [FromBody] DeescalateRequest? request, CancellationToken cancellationToken)
    {
        var ticket = await _service.DeescalateAsync(id, CallerName(), request?.Notes, cancellationToken);
        if (ticket == null) return NotFound(new ApiError(ErrorCode.TicketNotFound));
        await AnnounceAsync(ticket);
        return Ok(await _service.GetTicketStateAsync(id, cancellationToken));
    }

    private async Task AnnounceAsync(Heimdall.Shared.Entities.MaintenanceTicket ticket)
    {
        if (_cache != null)
        {
            await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Tickets.Namespace);
            await _cache.InvalidateNamespaceAsync(CacheKeyFactory.Dashboard.Namespace);
        }
        if (_hub != null) await MaintenanceHubGroups.ForOrganization(_hub.Clients, ticket.OrganizationId).TicketUpdated(ticket);
    }
}
