using System.Security.Claims;
using System.Text.Json;
using Heimdall.Backend.Api.Hubs;
using Heimdall.Contracts.Security;
using Heimdall.Infrastructure.Services.LuaAccess;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services.LuaAccess;

/// <summary>A refused access-request operation, with the HTTP status that says why.</summary>
public sealed class LuaAccessRequestException : Exception
{
    public int StatusCode { get; }
    public LuaAccessRequestException(int statusCode, string message) : base(message) => StatusCode = statusCode;
}

public sealed class FileLuaAccessRequest
{
    /// <summary>One of <see cref="LuaAccessRights.All"/>.</summary>
    public string? Right { get; set; }
    /// <summary>Why the script needs it (10-2000 characters).</summary>
    public string? Reason { get; set; }
}

public sealed class DecideLuaAccessRequest
{
    public string? Note { get; set; }
    /// <summary>Approval only: when the grant stops applying (must be in the future); null = no expiry.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }
}

/// <summary>A requestable right: <c>{ right, requiredPolicy, alreadyHeld }</c> (<c>GET api/v1/lua/access-rights</c>).</summary>
public sealed record LuaAccessRightDto(string Right, string RequiredPolicy, bool AlreadyHeld);

/// <summary>A request / grant as the API returns it (also the payload of the <c>LuaAccessRequestChanged</c> SignalR event).</summary>
public sealed class LuaAccessRequestDto
{
    public Guid Id { get; set; }
    public Guid ScriptId { get; set; }
    public string ScriptName { get; set; } = string.Empty;
    public string? OrganizationId { get; set; }
    public string Right { get; set; } = string.Empty;
    public string Reason { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string RequestedByUserId { get; set; } = string.Empty;
    public string? RequestedByName { get; set; }
    public DateTimeOffset RequestedAt { get; set; }
    public string? DecidedByUserId { get; set; }
    public string? DecidedByName { get; set; }
    public DateTimeOffset? DecidedAt { get; set; }
    public string? DecisionNote { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public string? ClosedByUserId { get; set; }
    public string? ClosedByName { get; set; }
    public DateTimeOffset? ClosedAt { get; set; }
    public string? ClosedNote { get; set; }
    /// <summary>An approved grant that applies to the script as it is now (not expired, source unchanged).</summary>
    public bool InForce { get; set; }
    /// <summary>The caller may approve or reject this pending request (null when not evaluated).</summary>
    public bool? CanDecide { get; set; }
    /// <summary>Why the caller may not decide it.</summary>
    public string? CannotDecideReason { get; set; }

    public static LuaAccessRequestDto From(LuaAccessRequest r, bool inForce) => new()
    {
        Id = r.Id,
        ScriptId = r.ScriptId,
        ScriptName = r.ScriptName,
        OrganizationId = r.OrganizationId,
        Right = r.Right,
        Reason = r.Reason,
        Status = r.Status,
        RequestedByUserId = r.RequestedByUserId,
        RequestedByName = r.RequestedByName,
        RequestedAt = r.RequestedAt,
        DecidedByUserId = r.DecidedByUserId,
        DecidedByName = r.DecidedByName,
        DecidedAt = r.DecidedAt,
        DecisionNote = r.DecisionNote,
        ExpiresAt = r.ExpiresAt,
        ClosedByUserId = r.ClosedByUserId,
        ClosedByName = r.ClosedByName,
        ClosedAt = r.ClosedAt,
        ClosedNote = r.ClosedNote,
        InForce = inForce
    };
}

/// <summary>
/// Access requests for Lua scripts: the owner of a script asks for a right its run-as user lacks; a manager of the
/// script's organisation or a platform administrator approves or rejects; an approved request is the grant, used at
/// run time (<see cref="LuaRunAccessResolver.AdmitAsync"/>) until it expires, is revoked or the script's source
/// changes. Nobody decides their own request, and nobody grants a right they do not hold. Every step is audited.
/// </summary>
public sealed class LuaAccessRequestService
{
    public const int MinReasonLength = 10;
    public const int MaxReasonLength = 2000;

    private readonly AppDbContext _db;
    private readonly ILuaRunAccessResolver _resolver;
    private readonly IHubContext<MaintenanceHub, IMaintenanceClient>? _hub;
    private readonly ILogger<LuaAccessRequestService> _logger;
    private readonly TimeProvider _clock;
    private readonly LuaAutomationService? _admissionCache;

    public LuaAccessRequestService(AppDbContext db, ILuaRunAccessResolver resolver, ILogger<LuaAccessRequestService> logger,
        IHubContext<MaintenanceHub, IMaintenanceClient>? hub = null, TimeProvider? clock = null, LuaAutomationService? automation = null)
    {
        _admissionCache = automation;
        _db = db;
        _resolver = resolver;
        _logger = logger;
        _hub = hub;
        _clock = clock ?? TimeProvider.System;
    }

    private static LuaAccessRequestException Refuse(int status, string message) => new(status, message);

    /// <summary>The caller as they are now: from the user directory, or (a principal without an account) from its claims.</summary>
    private async Task<LuaRunIdentity> CallerIdentityAsync(ClaimsPrincipal caller, CancellationToken cancellationToken)
    {
        var id = caller.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!string.IsNullOrWhiteSpace(id))
        {
            var (identity, suspended) = await _resolver.ResolveUserAsync(_db, id, cancellationToken);
            if (identity != null)
            {
                if (suspended) throw Refuse(StatusCodes.Status403Forbidden, "Your account is suspended.");
                return identity;
            }
        }
        return await _resolver.ResolveCallerAsync(caller, cancellationToken);
    }

    private async Task<LuaAccessRequestDto> DtoAsync(LuaAccessRequest request, LuaScriptRecord? script, CancellationToken cancellationToken)
    {
        script ??= await _db.LuaScripts.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(s => s.Id == request.ScriptId, cancellationToken);
        return LuaAccessRequestDto.From(request, script != null && request.IsInForce(LuaAccessRights.SourceHash(script.Code), _clock.GetUtcNow()));
    }

    // ------------------------------------------------------------------ rights already held

    /// <summary>
    /// What a script holds without a new request: its run-as user's own rights in the script's scope and the script's
    /// grants in force. The one check behind the 409 of <see cref="FileAsync"/> and <c>alreadyHeld</c> of
    /// <see cref="RightsAsync"/>, so the dialog and the refusal cannot disagree.
    /// </summary>
    private sealed record HeldRights(LuaRunIdentity? RunAs, string? OrganizationId, IReadOnlySet<string> Granted)
    {
        /// <summary>Why <paramref name="right"/> needs no request, or null when it is not held.</summary>
        public string? Refusal(string right)
        {
            if (RunAs != null && LuaAccessRules.Holds(RunAs, right, OrganizationId))
            {
                return $"The script's run-as user '{RunAs.UserName}' already holds {right} in the script's scope: no grant is needed.";
            }
            return Granted.Contains(right) ? $"The script already has {right}." : null;
        }
    }

    private async Task<HeldRights> HeldRightsAsync(LuaScriptRecord script, string sourceHash, DateTimeOffset now, CancellationToken cancellationToken)
    {
        LuaRunIdentity? runAs = null;
        if (!string.IsNullOrWhiteSpace(script.RunAsUserId))
        {
            (runAs, _) = await _resolver.ResolveUserAsync(_db, script.RunAsUserId, cancellationToken);
        }
        var approved = await _db.LuaAccessRequests.IgnoreQueryFilters().AsNoTracking()
            .Where(r => r.ScriptId == script.Id && r.Status == LuaAccessRequestStatus.Approved)
            .ToListAsync(cancellationToken);
        var granted = approved.Where(r => r.IsInForce(sourceHash, now)).Select(r => r.Right).ToHashSet(StringComparer.Ordinal);
        return new HeldRights(runAs, script.OrganizationId, granted);
    }

    /// <summary>
    /// The requestable rights. With <paramref name="scriptId"/> (a script the caller can see: the organisation filter
    /// of a script read), <c>alreadyHeld</c> says whether filing a request for that right would be refused because the
    /// script's run-as user holds it or a grant is in force; without it <c>alreadyHeld</c> is false.
    /// </summary>
    public async Task<IReadOnlyList<LuaAccessRightDto>> RightsAsync(Guid? scriptId, CancellationToken cancellationToken = default)
    {
        HeldRights? held = null;
        if (scriptId is { } id)
        {
            var script = await _db.LuaScripts.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, cancellationToken)
                         ?? throw Refuse(StatusCodes.Status404NotFound, "The script was not found.");
            held = await HeldRightsAsync(script, LuaAccessRights.SourceHash(script.Code), _clock.GetUtcNow(), cancellationToken);
        }
        return LuaAccessRights.All
            .Select(right => new LuaAccessRightDto(right, LuaAccessRules.RequiredPolicy(right), held?.Refusal(right) != null))
            .ToList();
    }

    // ------------------------------------------------------------------ filing

    public async Task<LuaAccessRequestDto> FileAsync(Guid scriptId, FileLuaAccessRequest body, ClaimsPrincipal caller, CancellationToken cancellationToken = default)
    {
        var script = await _db.LuaScripts.AsNoTracking().FirstOrDefaultAsync(s => s.Id == scriptId, cancellationToken)
                     ?? throw Refuse(StatusCodes.Status404NotFound, "The script was not found.");
        // Whoever may change the script may ask for it: a tenant cannot file for a global script.
        try
        {
            TenantWriteScope.EnsureMayChange(_db, script.OrganizationId);
        }
        catch (TenantWriteDeniedException ex)
        {
            throw Refuse(StatusCodes.Status403Forbidden, ex.Message);
        }

        var right = body?.Right?.Trim() ?? string.Empty;
        if (!LuaAccessRights.IsKnown(right))
        {
            throw Refuse(StatusCodes.Status400BadRequest, $"Unknown right '{right}'. Use one of: {string.Join(", ", LuaAccessRights.All)}.");
        }
        var reason = body?.Reason?.Trim() ?? string.Empty;
        if (reason.Length < MinReasonLength || reason.Length > MaxReasonLength)
        {
            throw Refuse(StatusCodes.Status400BadRequest, $"A reason of {MinReasonLength} to {MaxReasonLength} characters is required.");
        }
        if (string.IsNullOrWhiteSpace(script.RunAsUserId))
        {
            throw Refuse(StatusCodes.Status409Conflict, "The script has no run-as user yet: save it first, then request access for it.");
        }
        var hash = LuaAccessRights.SourceHash(script.Code);
        var now = _clock.GetUtcNow();
        // The same check GET access-rights?scriptId= reports as alreadyHeld.
        if ((await HeldRightsAsync(script, hash, now, cancellationToken)).Refusal(right) is { } held)
        {
            throw Refuse(StatusCodes.Status409Conflict, held);
        }

        var open = await _db.LuaAccessRequests.IgnoreQueryFilters()
            .Where(r => r.ScriptId == scriptId && r.Right == right
                        && (r.Status == LuaAccessRequestStatus.Pending || r.Status == LuaAccessRequestStatus.Approved))
            .ToListAsync(cancellationToken);
        foreach (var existing in open)
        {
            if (existing.Status == LuaAccessRequestStatus.Pending && existing.SourceHash == hash)
            {
                throw Refuse(StatusCodes.Status409Conflict, await PendingRefusalAsync(existing, cancellationToken));
            }
            // Stale (expired, or for an older source): closed so the new request can take its place.
            Close(existing, existing.ExpiresAt != null && existing.ExpiresAt <= now ? LuaAccessRequestStatus.Revoked : LuaAccessRequestStatus.Invalidated,
                null, "system", existing.ExpiresAt != null && existing.ExpiresAt <= now ? "Expired" : "The script's source changed", now);
        }

        var identity = await CallerIdentityAsync(caller, cancellationToken);
        var request = new LuaAccessRequest
        {
            ScriptId = script.Id,
            ScriptName = script.Name,
            OrganizationId = script.OrganizationId,
            Right = right,
            Reason = reason,
            SourceHash = hash,
            RequestedByUserId = identity.UserId,
            RequestedByName = identity.UserName,
            RequestedAt = now
        };
        _db.LuaAccessRequests.Add(request);
        Audit("LuaAccessRequestFiled", request, identity.UserId, identity.UserName, new { request.Right, request.Reason, request.ScriptId, request.OrganizationId });
        await SaveAsync(cancellationToken);
        return await PublishAsync(request, script, cancellationToken);
    }

    /// <summary>
    /// Why a second request for the same right cannot be filed while <paramref name="pending"/> waits. Who filed it
    /// and when are named only when the caller can read that request (the organisation filter of the request lists).
    /// </summary>
    private async Task<string> PendingRefusalAsync(LuaAccessRequest pending, CancellationToken cancellationToken)
    {
        var refusal = $"A request for {pending.Right} on this script is already waiting for a decision";
        if (!await _db.LuaAccessRequests.AsNoTracking().AnyAsync(r => r.Id == pending.Id, cancellationToken)) return refusal + ".";
        var requester = string.IsNullOrWhiteSpace(pending.RequestedByName) ? pending.RequestedByUserId : pending.RequestedByName;
        var filedAt = pending.RequestedAt.UtcDateTime.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
        return $"{refusal}: filed by {requester} on {filedAt} UTC. It can be decided or cancelled, not filed again.";
    }

    // ------------------------------------------------------------------ decisions

    /// <summary>
    /// Why <paramref name="approver"/> may not approve <paramref name="request"/>, or null. A manager of the script's
    /// organisation (OrganizationManagement and a member) or a platform administrator decides; never the requester or
    /// the user the script runs as; and never for a right the approver does not hold in that scope.
    /// </summary>
    public static string? ApprovalRefusal(LuaRunIdentity approver, LuaAccessRequest request, string? scriptRunAsUserId)
    {
        if (approver.UserId == request.RequestedByUserId) return "You cannot decide your own request.";
        if (!string.IsNullOrEmpty(scriptRunAsUserId) && approver.UserId == scriptRunAsUserId) return "The script runs as you: you cannot grant yourself access through it.";
        if (AuthorityRefusal(approver, request) is { } authority) return authority;
        return LuaAccessRules.Holds(approver, request.Right, request.OrganizationId)
            ? null
            : $"You cannot grant {request.Right} for {Scope(request)}: you do not hold it there yourself.";
    }

    /// <summary>Whether <paramref name="actor"/> is a manager of the request's organisation or a platform administrator.</summary>
    public static string? AuthorityRefusal(LuaRunIdentity actor, LuaAccessRequest request)
    {
        if (actor.Holds(AuthorizationPolicies.SystemAdministration)) return null;
        if (request.OrganizationId != null && actor.Holds(AuthorizationPolicies.OrganizationManagement) && actor.OrganizationIds.Contains(request.OrganizationId)) return null;
        return request.OrganizationId == null
            ? "Only a platform administrator decides requests of global scripts."
            : $"Only a manager of organisation '{request.OrganizationId}' or a platform administrator decides this request.";
    }

    private static string Scope(LuaAccessRequest request) =>
        request.OrganizationId == null ? "rows without an organisation" : $"organisation '{request.OrganizationId}'";

    private async Task<(LuaAccessRequest Request, LuaScriptRecord Script)> LoadAsync(Guid id, CancellationToken cancellationToken)
    {
        var request = await _db.LuaAccessRequests.FirstOrDefaultAsync(r => r.Id == id, cancellationToken)
                      ?? throw Refuse(StatusCodes.Status404NotFound, "The access request was not found.");
        var script = await _db.LuaScripts.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(s => s.Id == request.ScriptId, cancellationToken)
                     ?? throw Refuse(StatusCodes.Status404NotFound, "The script of this request no longer exists.");
        return (request, script);
    }

    public async Task<LuaAccessRequestDto> ApproveAsync(Guid id, DecideLuaAccessRequest? body, ClaimsPrincipal caller, CancellationToken cancellationToken = default)
    {
        var (request, script) = await LoadAsync(id, cancellationToken);
        var approver = await CallerIdentityAsync(caller, cancellationToken);
        if (request.Status != LuaAccessRequestStatus.Pending) throw Refuse(StatusCodes.Status409Conflict, $"The request is {request.Status}, not pending.");
        if (ApprovalRefusal(approver, request, script.RunAsUserId) is { } refusal) throw Refuse(StatusCodes.Status403Forbidden, refusal);

        var now = _clock.GetUtcNow();
        if (request.SourceHash != LuaAccessRights.SourceHash(script.Code))
        {
            // The script was edited after the request was filed: what was asked for is not what would be approved.
            Close(request, LuaAccessRequestStatus.Invalidated, null, "system", "The script's source changed after the request was filed", now);
            Audit("LuaAccessRequestInvalidated", request, approver.UserId, approver.UserName, new { reason = "source changed before approval" });
            await SaveAsync(cancellationToken);
            await PublishAsync(request, script, cancellationToken);
            throw Refuse(StatusCodes.Status409Conflict, "The script's source changed after the request was filed; it must be requested again.");
        }
        if (body?.ExpiresAt is { } expires && expires <= now) throw Refuse(StatusCodes.Status400BadRequest, "expiresAt must be in the future.");

        request.Status = LuaAccessRequestStatus.Approved;
        request.DecidedByUserId = approver.UserId;
        request.DecidedByName = approver.UserName;
        request.DecidedAt = now;
        request.DecisionNote = Clip(body?.Note);
        request.ExpiresAt = body?.ExpiresAt;
        Audit("LuaAccessRequestApproved", request, approver.UserId, approver.UserName, new { request.Right, request.ScriptId, request.OrganizationId, request.ExpiresAt, request.SourceHash, note = request.DecisionNote });
        await SaveAsync(cancellationToken);
        return await PublishAsync(request, script, cancellationToken);
    }

    public async Task<LuaAccessRequestDto> RejectAsync(Guid id, DecideLuaAccessRequest? body, ClaimsPrincipal caller, CancellationToken cancellationToken = default)
    {
        var (request, script) = await LoadAsync(id, cancellationToken);
        var actor = await CallerIdentityAsync(caller, cancellationToken);
        if (request.Status != LuaAccessRequestStatus.Pending) throw Refuse(StatusCodes.Status409Conflict, $"The request is {request.Status}, not pending.");
        if (actor.UserId == request.RequestedByUserId) throw Refuse(StatusCodes.Status403Forbidden, "You cannot decide your own request; cancel it instead.");
        if (AuthorityRefusal(actor, request) is { } refusal) throw Refuse(StatusCodes.Status403Forbidden, refusal);

        request.Status = LuaAccessRequestStatus.Rejected;
        request.DecidedByUserId = actor.UserId;
        request.DecidedByName = actor.UserName;
        request.DecidedAt = _clock.GetUtcNow();
        request.DecisionNote = Clip(body?.Note);
        Audit("LuaAccessRequestRejected", request, actor.UserId, actor.UserName, new { request.Right, request.ScriptId, note = request.DecisionNote });
        await SaveAsync(cancellationToken);
        return await PublishAsync(request, script, cancellationToken);
    }

    /// <summary>Takes an approved grant back: a manager of the organisation, a platform administrator, or the requester.</summary>
    public async Task<LuaAccessRequestDto> RevokeAsync(Guid id, DecideLuaAccessRequest? body, ClaimsPrincipal caller, CancellationToken cancellationToken = default)
    {
        var (request, script) = await LoadAsync(id, cancellationToken);
        var actor = await CallerIdentityAsync(caller, cancellationToken);
        if (request.Status != LuaAccessRequestStatus.Approved) throw Refuse(StatusCodes.Status409Conflict, $"The request is {request.Status}; only an approved grant can be revoked.");
        if (actor.UserId != request.RequestedByUserId && AuthorityRefusal(actor, request) is { } refusal) throw Refuse(StatusCodes.Status403Forbidden, refusal);

        Close(request, LuaAccessRequestStatus.Revoked, actor.UserId, actor.UserName, Clip(body?.Note), _clock.GetUtcNow());
        Audit("LuaAccessGrantRevoked", request, actor.UserId, actor.UserName, new { request.Right, request.ScriptId, note = request.ClosedNote });
        await SaveAsync(cancellationToken);
        return await PublishAsync(request, script, cancellationToken);
    }

    /// <summary>Withdraws a pending request (its requester only).</summary>
    public async Task<LuaAccessRequestDto> CancelAsync(Guid id, ClaimsPrincipal caller, CancellationToken cancellationToken = default)
    {
        var (request, script) = await LoadAsync(id, cancellationToken);
        var actor = await CallerIdentityAsync(caller, cancellationToken);
        if (request.Status != LuaAccessRequestStatus.Pending) throw Refuse(StatusCodes.Status409Conflict, $"The request is {request.Status}, not pending.");
        if (actor.UserId != request.RequestedByUserId) throw Refuse(StatusCodes.Status403Forbidden, "Only the requester can cancel a request.");

        Close(request, LuaAccessRequestStatus.Cancelled, actor.UserId, actor.UserName, null, _clock.GetUtcNow());
        Audit("LuaAccessRequestCancelled", request, actor.UserId, actor.UserName, new { request.Right, request.ScriptId });
        await SaveAsync(cancellationToken);
        return await PublishAsync(request, script, cancellationToken);
    }

    // ------------------------------------------------------------------ lists

    /// <summary>
    /// <paramref name="view"/>: <c>mine</c> (filed by the caller), <c>approvals</c> (pending ones the caller may
    /// decide), <c>script</c> (of <paramref name="scriptId"/>) or <c>all</c> (everything the caller's organisation scope shows).
    /// </summary>
    public async Task<IReadOnlyList<LuaAccessRequestDto>> ListAsync(string? view, Guid? scriptId, string? status, ClaimsPrincipal caller, CancellationToken cancellationToken = default)
    {
        var identity = await CallerIdentityAsync(caller, cancellationToken);
        var query = _db.LuaAccessRequests.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(status))
        {
            var wanted = LuaAccessRequestStatus.All.FirstOrDefault(s => s.Equals(status.Trim(), StringComparison.OrdinalIgnoreCase))
                         ?? throw Refuse(StatusCodes.Status400BadRequest, $"Unknown status '{status}'. Use one of: {string.Join(", ", LuaAccessRequestStatus.All)}.");
            query = query.Where(r => r.Status == wanted);
        }
        switch ((view ?? "mine").Trim().ToLowerInvariant())
        {
            case "mine":
                query = query.Where(r => r.RequestedByUserId == identity.UserId);
                break;
            case "approvals":
                query = query.Where(r => r.Status == LuaAccessRequestStatus.Pending);
                break;
            case "script":
                if (scriptId is not { } id) throw Refuse(StatusCodes.Status400BadRequest, "scriptId is required for view=script.");
                query = query.Where(r => r.ScriptId == id);
                break;
            case "all":
                break;
            default:
                throw Refuse(StatusCodes.Status400BadRequest, "view must be mine, approvals, script or all.");
        }
        var rows = await query.OrderByDescending(r => r.RequestedAt).Take(500).ToListAsync(cancellationToken);
        var scriptIds = rows.Select(r => r.ScriptId).Distinct().ToList();
        var scripts = await _db.LuaScripts.IgnoreQueryFilters().AsNoTracking()
            .Where(s => scriptIds.Contains(s.Id)).Select(s => new { s.Id, s.Code, s.RunAsUserId }).ToListAsync(cancellationToken);
        var byScript = scripts.ToDictionary(s => s.Id);
        var now = _clock.GetUtcNow();

        var result = new List<LuaAccessRequestDto>();
        foreach (var row in rows)
        {
            byScript.TryGetValue(row.ScriptId, out var script);
            var dto = LuaAccessRequestDto.From(row, script != null && row.IsInForce(LuaAccessRights.SourceHash(script.Code), now));
            if (row.Status == LuaAccessRequestStatus.Pending)
            {
                dto.CannotDecideReason = ApprovalRefusal(identity, row, script?.RunAsUserId);
                dto.CanDecide = dto.CannotDecideReason == null;
            }
            if ((view ?? "mine").Trim().Equals("approvals", StringComparison.OrdinalIgnoreCase) && dto.CanDecide != true) continue;
            result.Add(dto);
        }
        return result;
    }

    // ------------------------------------------------------------------ source changes

    /// <summary>
    /// Called while a script is saved with a new source: its pending requests and approved grants were for the old
    /// source and stop applying (tracked on <paramref name="db"/>; the caller saves).
    /// </summary>
    public static async Task InvalidateForSourceChangeAsync(AppDbContext db, LuaScriptRecord script, string? actorId, string? actorName, CancellationToken cancellationToken = default)
    {
        var open = await db.LuaAccessRequests.IgnoreQueryFilters()
            .Where(r => r.ScriptId == script.Id && (r.Status == LuaAccessRequestStatus.Pending || r.Status == LuaAccessRequestStatus.Approved))
            .ToListAsync(cancellationToken);
        var now = DateTimeOffset.UtcNow;
        foreach (var request in open)
        {
            var was = request.Status;
            Close(request, LuaAccessRequestStatus.Invalidated, actorId, actorName, "The script's source changed", now);
            db.AuditLogs.Add(AuditRow("LuaAccessRequestInvalidated", request, actorId ?? "system", actorName, new { request.Right, request.ScriptId, was }));
        }
    }

    // ------------------------------------------------------------------ helpers

    private static void Close(LuaAccessRequest request, string status, string? byId, string? byName, string? note, DateTimeOffset now)
    {
        request.Status = status;
        request.ClosedByUserId = byId;
        request.ClosedByName = byName;
        request.ClosedAt = now;
        request.ClosedNote = note;
    }

    private static string? Clip(string? note) => string.IsNullOrWhiteSpace(note) ? null : Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(note.Trim(), 2000);

    private static AuditLog AuditRow(string action, LuaAccessRequest request, string actorId, string? actorName, object values) => new()
    {
        UserId = actorId,
        UserName = actorName,
        Action = action,
        EntityType = nameof(LuaAccessRequest),
        EntityId = request.Id.ToString(),
        NewValuesJson = JsonSerializer.Serialize(values)
    };

    private void Audit(string action, LuaAccessRequest request, string actorId, string? actorName, object values) =>
        _db.AuditLogs.Add(AuditRow(action, request, actorId, actorName, values));

    private async Task SaveAsync(CancellationToken cancellationToken)
    {
        try
        {
            await _db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // The unique index on open requests per script and right: someone filed or decided at the same time.
            throw Refuse(StatusCodes.Status409Conflict, "The request changed meanwhile; reload and try again.");
        }
    }

    private async Task<LuaAccessRequestDto> PublishAsync(LuaAccessRequest request, LuaScriptRecord script, CancellationToken cancellationToken)
    {
        // Trigger runs reuse an admission for a few seconds: a decision applies to the next run.
        _admissionCache?.InvalidateRunAdmissions();
        var dto = await DtoAsync(request, script, cancellationToken);
        if (_hub != null)
        {
            try
            {
                await MaintenanceHubGroups.ForOrganization(_hub.Clients, request.OrganizationId).LuaAccessRequestChanged(dto);
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "LuaAccessRequestChanged notification failed");
            }
        }
        return dto;
    }
}
