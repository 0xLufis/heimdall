using Heimdall.Infrastructure.Services.ClosingNotes;
using Heimdall.Infrastructure.Services.Escalations;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Heimdall.Infrastructure.Repositories;

public class MaintenanceTicketRepository : IMaintenanceTicketRepository
{
    private readonly AppDbContext _context;
    private readonly ILogger<MaintenanceTicketRepository> _logger;

    public MaintenanceTicketRepository(AppDbContext context, ILogger<MaintenanceTicketRepository>? logger = null)
    {
        _context = context;
        _logger = logger ?? NullLogger<MaintenanceTicketRepository>.Instance;
    }

    public async Task<List<MaintenanceTicket>> GetAllAsync()
    {
        return await _context.MaintenanceTickets
            .Include(t => t.Machine)
            .Include(t => t.TargetComponent)
            .Include(t => t.ClientPc)
            .Include(t => t.Equipment)
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync();
    }

    public async Task<MaintenanceTicket?> GetByIdAsync(Guid id)
    {
        var ticket = await _context.MaintenanceTickets
            .Include(t => t.Machine)
            .Include(t => t.TargetComponent)
            .Include(t => t.ClientPc)
            .Include(t => t.Equipment)
            .FirstOrDefaultAsync(t => t.Id == id);
        // The single-ticket read carries the resolved error definition version (immutable snapshot).
        if (ticket != null) await Heimdall.Infrastructure.Services.ErrorCatalog.ErrorCodeResolver.AttachSnapshotAsync(_context, ticket);
        return ticket;
    }

    public async Task<List<MaintenanceTicket>> GetByStatusAsync(string status)
    {
        return await _context.MaintenanceTickets
            .Include(t => t.Machine)
            .Include(t => t.TargetComponent)
            .Include(t => t.ClientPc)
            .Include(t => t.Equipment)
            .Where(t => t.Status.ToLower() == status.ToLower())
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync();
    }

    public async Task<List<MaintenanceTicket>> GetByDepartmentAsync(string department)
    {
        return await _context.MaintenanceTickets
            .Include(t => t.Machine)
            .Include(t => t.TargetComponent)
            .Include(t => t.ClientPc)
            .Include(t => t.Equipment)
            .Where(t => t.ResponsibleDepartment != null && t.ResponsibleDepartment.ToLower() == department.ToLower())
            .OrderByDescending(t => t.CreatedAt)
            .ToListAsync();
    }

    /// <summary>
    /// The ticket's links must name rows the caller can see (the context's tenant filters; components through
    /// their machine). Throws <see cref="ArgumentException"/> otherwise, so a ticket cannot be attached to
    /// another organization's machine, controller, equipment or component.
    /// </summary>
    private async Task EnsureLinksVisibleAsync(MaintenanceTicket ticket, MaintenanceTicket? existing = null)
    {
        if (ticket.MachineId is { } machineId && machineId != existing?.MachineId && !await _context.Machines.AnyAsync(m => m.Id == machineId))
            throw new ArgumentException($"Machine '{machineId}' was not found.");
        if (ticket.ClientPcId is { } pcId && pcId != existing?.ClientPcId && !await _context.ClientPcs.AnyAsync(p => p.Id == pcId))
            throw new ArgumentException($"Client PC '{pcId}' was not found.");
        if (ticket.EquipmentId is { } equipmentId && equipmentId != existing?.EquipmentId && !await _context.InventoryItems.AnyAsync(i => i.Id == equipmentId))
            throw new ArgumentException($"Equipment '{equipmentId}' was not found.");
        if (ticket.TargetComponentId is { } componentId && componentId != existing?.TargetComponentId &&
            !await _context.MachineComponents.AnyAsync(c => c.Id == componentId && _context.Machines.Any(m => m.Id == c.MachineId)))
            throw new ArgumentException($"Component '{componentId}' was not found.");
    }

    /// <summary>
    /// The organisation a new ticket on <paramref name="machineId"/> belongs to: a station of an organisation files
    /// its tickets in that organisation, also when the caller has no scope of its own (a platform-scope Lua script, the
    /// development kiosk, a platform administrator who named no organisation). Before, such tickets were stored
    /// without one: every tenant saw them as shared rows and they were numbered from the shared counter, so their
    /// numbers repeated the station organisation's own (review r10, finding 1). A ticket that names another
    /// organisation than its station's is refused (<see cref="ArgumentException"/>). The station is read through
    /// <paramref name="context"/>'s tenant filter: a station the caller cannot see changes nothing (the link check
    /// refuses it). A station without an organisation keeps <paramref name="requested"/>.
    /// </summary>
    public static async Task<string?> OrganizationForStationAsync(AppDbContext context, Guid? machineId, string? requested, CancellationToken cancellationToken = default)
    {
        if (machineId is not { } id) return requested;
        var stationOrganization = await context.Machines.AsNoTracking()
            .Where(m => m.Id == id)
            .Select(m => m.OrganizationId)
            .FirstOrDefaultAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(stationOrganization)) return requested;
        if (string.IsNullOrWhiteSpace(requested)) return stationOrganization;
        if (!string.Equals(requested, stationOrganization, StringComparison.Ordinal))
            throw new ArgumentException($"Machine '{id}' belongs to another organisation than the ticket.");
        return requested;
    }

    public async Task<MaintenanceTicket> CreateAsync(MaintenanceTicket ticket)
    {
        // Request bodies bind to the entity: navigation graphs would be inserted with it (machines, client PCs,
        // comments ... with any organization) and the ticket number is server-allocated.
        ticket.Machine = null;
        ticket.ClientPc = null;
        ticket.Equipment = null;
        ticket.TargetComponent = null;
        ticket.Comments = new();
        ticket.Attachments = new();
        ticket.TicketNumber = null;
        await EnsureLinksVisibleAsync(ticket);
        ticket.OrganizationId = await OrganizationForStationAsync(_context, ticket.MachineId, ticket.OrganizationId);
        if (ticket.Id == Guid.Empty)
        {
            ticket.Id = Guid.NewGuid();
        }
        if (ticket.CreatedAt == default)
        {
            ticket.CreatedAt = DateTimeOffset.UtcNow;
        }
        if (ticket.Status.Equals("InProgress", StringComparison.OrdinalIgnoreCase))
        {
            ticket.StartedAt ??= ticket.CreatedAt;
        }
        // Server-owned: a client-supplied due date is replaced by the policy's.
        ticket.SlaDueAt = (await Heimdall.Infrastructure.Services.TicketSlaPolicy.LoadAsync(_context)).DueAt(ticket.Priority, ticket.CreatedAt);
        // Server-owned: the error definition version the reported code (alarm code, number, name, catalog revision) means.
        await Heimdall.Infrastructure.Services.ErrorCatalog.ErrorCodeResolver.ApplyAsync(_context, ticket);
        // Server-owned: the escalation level. A ticket that arrives escalated (collision rule) is put on a matrix level.
        ticket.EscalationLevel = 0;
        ticket.EscalationLevelReachedAt = null;
        await new Heimdall.Infrastructure.Services.Escalations.TicketEscalationService(_context).ApplyInitialEscalationAsync(ticket);
        _context.MaintenanceTickets.Add(ticket);
        await _context.SaveChangesAsync();
        return ticket;
    }

    /// <summary>
    /// Loads the ticket's comments into <see cref="MaintenanceTicket.Comments"/>, so a
    /// transition answer (auto-close, retract) carries the comment it just wrote.
    /// </summary>
    private async Task<MaintenanceTicket> WithCommentsAsync(MaintenanceTicket ticket)
    {
        await _context.Entry(ticket).Collection(t => t.Comments).LoadAsync();
        return ticket;
    }

    public async Task<List<TicketComment>?> GetCommentsAsync(Guid ticketId)
    {
        // The ticket lookup applies the tenant filter; comments carry no organization of their own.
        if (!await _context.MaintenanceTickets.AnyAsync(t => t.Id == ticketId)) return null;
        return await _context.TicketComments.AsNoTracking()
            .Where(c => c.MaintenanceTicketId == ticketId)
            .OrderBy(c => c.CreatedAt)
            .ToListAsync();
    }

    public async Task<TicketComment?> AddCommentAsync(Guid ticketId, string author, string content)
    {
        var owner = await _context.MaintenanceTickets.Where(t => t.Id == ticketId).Select(t => new { t.OrganizationId }).FirstOrDefaultAsync();
        if (owner == null) return null;
        TenantWriteScope.EnsureMayChange(_context, owner.OrganizationId);
        var comment = new TicketComment
        {
            Id = Guid.NewGuid(),
            MaintenanceTicketId = ticketId,
            Author = author,
            Content = content,
            CreatedAt = DateTimeOffset.UtcNow
        };
        _context.TicketComments.Add(comment);
        await _context.SaveChangesAsync();
        return comment;
    }

    public async Task<List<MachineServiceLog>?> GetServiceLogsAsync(Guid ticketId)
    {
        if (!await _context.MaintenanceTickets.AnyAsync(t => t.Id == ticketId)) return null;
        return await _context.MachineServiceLogs.AsNoTracking()
            .Where(l => l.LinkedTicketId == ticketId)
            .OrderByDescending(l => l.Timestamp)
            .ToListAsync();
    }

    public async Task<MaintenanceTicket?> UpdateAsync(MaintenanceTicket ticket, string? changedBy = null)
    {
        var existing = await _context.MaintenanceTickets.FindAsync(ticket.Id);
        if (existing == null) return null;
        // Global (organisation-less) tickets are read-only for tenants (review r9 A-5).
        TenantWriteScope.EnsureMayChange(_context, existing.OrganizationId);
        await EnsureLinksVisibleAsync(ticket, existing);
        // The stored status, not the tracked one: a caller holding the tracked entity (Lua provider) may
        // already have changed it before calling here. A detached body's status is not copied (status changes
        // go through UpdateStatusAsync and the transition endpoints), so only the tracked entity can change it.
        var storedStatus = _context.Entry(existing).Property(e => e.Status).OriginalValue;
        if (TicketClosureGate.IsClosing(storedStatus, existing.Status))
        {
            await TicketClosureGate.EnsureCanCloseAsync(_context, existing.Id);
        }

        existing.Title = ticket.Title;
        existing.Description = ticket.Description;
        existing.PendingReason = ticket.PendingReason;
        existing.PendingDetails = ticket.PendingDetails;
        // Server-owned: the escalation state (flag, level, target, handover, who and when). It changes through
        // EscalateAsync / DeescalateAsync and the matrix runner only, each with a history event. A body carries the
        // copy its sender read earlier: writing it back would silently undo an escalation raised in between (or
        // open one) without an event, and overwrite the resolved target and the recorded actor.
        if (!string.Equals(existing.Priority, ticket.Priority, StringComparison.OrdinalIgnoreCase) || existing.SlaDueAt == null)
        {
            existing.SlaDueAt = (await Heimdall.Infrastructure.Services.TicketSlaPolicy.LoadAsync(_context)).DueAt(ticket.Priority, existing.CreatedAt);
        }
        existing.Priority = ticket.Priority;
        existing.IsLineStop = ticket.IsLineStop;
        // The stoppage is a KPI the ticket form lets people correct: every change is recorded with its author.
        var storedLineStop = _context.Entry(existing).Property(e => e.LineStopDurationMinutes).OriginalValue;
        if (!ReferenceEquals(existing, ticket) && storedLineStop != ticket.LineStopDurationMinutes)
        {
            TicketAuditTrail.AppendChange(existing, changedBy ?? "unknown", "lineStopDurationMinutes",
                storedLineStop?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                ticket.LineStopDurationMinutes?.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "Line-stop duration corrected", DateTimeOffset.UtcNow);
        }
        existing.LineStopDurationMinutes = ticket.LineStopDurationMinutes;
        existing.ResponsibleDepartment = ticket.ResponsibleDepartment;
        existing.OriginatorType = ticket.OriginatorType;
        existing.IssueType = ticket.IssueType;
        existing.ExternalOperatorId = ticket.ExternalOperatorId;
        existing.ExternalOperatorName = ticket.ExternalOperatorName;
        // Server-owned and never copied from a detached body: the status (above), the timing and KPI fields
        // (StartedAt, QrScannedAt, ReactionTimeMinutes, ResolvedAt), the reservation (ReservedBy: /reserve and
        // /qr-pickup, which refuse a Closed ticket), the change history (appended by the server only) and the
        // telemetry snapshot taken when the ticket was raised.
        existing.Tags = ticket.Tags;
        existing.MachineId = ticket.MachineId;
        existing.ClientPcId = ticket.ClientPcId;
        existing.AssetId = ticket.AssetId;
        // A hand-over to another person is recorded with its author, like a status change (ui-review r9 E9).
        var storedAssignee = _context.Entry(existing).Property(e => e.AssignedTo).OriginalValue;
        if (!ReferenceEquals(existing, ticket) && !string.Equals(storedAssignee ?? string.Empty, ticket.AssignedTo ?? string.Empty, StringComparison.Ordinal))
        {
            TicketAuditTrail.AppendChange(existing, changedBy ?? "unknown", "assignedTo", storedAssignee, ticket.AssignedTo,
                string.IsNullOrWhiteSpace(ticket.AssignedTo) ? "Unassigned" : "Handed over", DateTimeOffset.UtcNow);
        }
        existing.AssignedTo = ticket.AssignedTo;

        if (existing.Status.Equals("InProgress", StringComparison.OrdinalIgnoreCase))
        {
            existing.StartedAt ??= DateTimeOffset.UtcNow;
            if (existing.ReactionTimeMinutes == null)
            {
                existing.ReactionTimeMinutes = (existing.StartedAt.Value - existing.CreatedAt).TotalMinutes;
            }
        }
        else if (existing.Status.Equals("Resolved", StringComparison.OrdinalIgnoreCase) ||
                 existing.Status.Equals("Closed", StringComparison.OrdinalIgnoreCase))
        {
            existing.ResolvedAt ??= DateTimeOffset.UtcNow;
            if (existing.IsLineStop && existing.LineStopDurationMinutes == null)
            {
                existing.LineStopDurationMinutes = (DateTimeOffset.UtcNow - existing.CreatedAt).TotalMinutes;
            }
        }

        await _context.SaveChangesAsync();
        return existing;
    }

    public async Task<MaintenanceTicket?> UpdateStatusAsync(Guid id, string status, string? changedBy = null, bool byPerson = false)
    {
        // Only the five canonical statuses, in their canonical spelling (the filters, the closure gate and the
        // KPI rules compare against them).
        status = TicketStatuses.Canonical(status) ?? throw new ArgumentException($"'{status}' is not a ticket status ({string.Join(", ", TicketStatuses.All)}).");
        var existing = await _context.MaintenanceTickets.FindAsync(id);
        if (existing == null) return null;
        // Global (organisation-less) tickets are read-only for tenants (review r9 A-5).
        TenantWriteScope.EnsureMayChange(_context, existing.OrganizationId);
        // A person resolves with a closing note (ResolveAsync), not with a bare status change; scripts (Lua) keep the
        // bare change. Closing directly stays a status change (a duplicate or a false alarm has nothing to resolve).
        if (byPerson && status == TicketStatuses.Resolved && !string.Equals(existing.Status, status, StringComparison.Ordinal))
        {
            throw new ClosingNoteRequiredException("A ticket is resolved with a closing note (POST /api/v1/tickets/{id}/resolve), not by a status change.");
        }
        if (TicketClosureGate.IsClosing(existing.Status, status))
        {
            await TicketClosureGate.EnsureCanCloseAsync(_context, existing.Id);
        }

        var previousStatus = existing.Status;
        existing.Status = status;
        if (!string.Equals(previousStatus, status, StringComparison.Ordinal))
        {
            TicketAuditTrail.AppendChange(existing, changedBy ?? "unknown", "status", previousStatus, status, "Status changed", DateTimeOffset.UtcNow);
        }
        if (status.Equals("InProgress", StringComparison.OrdinalIgnoreCase))
        {
            existing.StartedAt ??= DateTimeOffset.UtcNow;
            if (existing.ReactionTimeMinutes == null)
            {
                existing.ReactionTimeMinutes = (existing.StartedAt.Value - existing.CreatedAt).TotalMinutes;
            }
            // A person starting, resuming or taking over the work has seen the escalation (not a script).
            if (byPerson && !string.Equals(previousStatus, status, StringComparison.Ordinal) && !string.IsNullOrWhiteSpace(changedBy))
            {
                TicketEscalationAcknowledgement.Apply(existing, changedBy, DateTimeOffset.UtcNow, pickedUp: true);
            }
        }
        else if (status.Equals("Resolved", StringComparison.OrdinalIgnoreCase) ||
                 status.Equals("Closed", StringComparison.OrdinalIgnoreCase))
        {
            existing.ResolvedAt = DateTimeOffset.UtcNow;
            if (existing.IsLineStop && existing.LineStopDurationMinutes == null)
            {
                existing.LineStopDurationMinutes = (DateTimeOffset.UtcNow - existing.CreatedAt).TotalMinutes;
            }
        }

        await _context.SaveChangesAsync();
        return existing;
    }

    public async Task<MaintenanceTicket?> ResolveAsync(Guid id, ClosingNoteFields note, string? freeText, string actor)
    {
        var existing = await _context.MaintenanceTickets.FindAsync(id);
        if (existing == null) return null;
        // Global (organisation-less) tickets are read-only for tenants (review r9 A-5).
        TenantWriteScope.EnsureMayChange(_context, existing.OrganizationId);
        // A closed ticket is history: it is reopened explicitly before it is resolved again.
        if (TicketClosureGate.IsClosed(existing.Status)) throw new TicketAlreadyClosedException(existing.Id);

        var now = DateTimeOffset.UtcNow;
        TicketClosingNoteRules.ApplyOnResolve(existing, note, freeText, actor, now);
        var previousStatus = existing.Status;
        if (!string.Equals(previousStatus, TicketStatuses.Resolved, StringComparison.Ordinal))
        {
            existing.Status = TicketStatuses.Resolved;
            existing.ResolvedAt = now;
            if (existing.IsLineStop && existing.LineStopDurationMinutes == null)
            {
                existing.LineStopDurationMinutes = (now - existing.CreatedAt).TotalMinutes;
            }
            TicketAuditTrail.AppendChange(existing, actor, "status", previousStatus, TicketStatuses.Resolved, "Resolved with closing note", now);
        }

        await _context.SaveChangesAsync();
        return existing;
    }

    public async Task<MaintenanceTicket?> AmendClosingNoteAsync(Guid id, ClosingNoteFields note, string? freeText, string actor)
    {
        var existing = await _context.MaintenanceTickets.FindAsync(id);
        if (existing == null) return null;
        // Global (organisation-less) tickets are read-only for tenants (review r9 A-5). A closed ticket's note can
        // still be completed (root cause and long-term action are often known only later).
        TenantWriteScope.EnsureMayChange(_context, existing.OrganizationId);
        if (TicketClosingNoteRules.Amend(existing, note, freeText, actor, DateTimeOffset.UtcNow))
        {
            await _context.SaveChangesAsync();
        }
        return existing;
    }

    /// <summary>
    /// Escalates onto a matrix level (one up, or the level of the legacy target keyword) and records the history
    /// event; a free-text target becomes an external target (<see cref="Heimdall.Infrastructure.Services.Escalations.TicketEscalationService"/>).
    /// </summary>
    public Task<MaintenanceTicket?> EscalateAsync(
        Guid id,
        string reason,
        string escalatedBy,
        Heimdall.Contracts.Enums.EscalationHandoverState handoverState = Heimdall.Contracts.Enums.EscalationHandoverState.Notification,
        string? target = null)
    {
        return new Heimdall.Infrastructure.Services.Escalations.TicketEscalationService(_context)
            .EscalateAsync(id, null, reason, escalatedBy, handoverState, legacyTarget: target);
    }

    /// <summary>Acknowledges the current escalation level as <paramref name="actor"/> (<see cref="Heimdall.Infrastructure.Services.Escalations.TicketEscalationService.AcknowledgeAsync"/>).</summary>
    public Task<EscalationAcknowledgementResult> AcknowledgeEscalationAsync(Guid id, string actor)
    {
        return new Heimdall.Infrastructure.Services.Escalations.TicketEscalationService(_context).AcknowledgeAsync(id, actor);
    }

    /// <summary>Closes the escalation (the reached level stays) and records the history event.</summary>
    public Task<MaintenanceTicket?> DeescalateAsync(Guid id, string resolvedBy, string? resolutionNotes = null)
    {
        return new Heimdall.Infrastructure.Services.Escalations.TicketEscalationService(_context).DeescalateAsync(id, resolvedBy, resolutionNotes);
    }

    public async Task<MaintenanceTicket?> SetPendingAsync(Guid id, Heimdall.Contracts.Enums.PendingReason reason, string? details)
    {
        var existing = await _context.MaintenanceTickets.FindAsync(id);
        if (existing == null) return null;
        // Global (organisation-less) tickets are read-only for tenants (review r9 A-5).
        TenantWriteScope.EnsureMayChange(_context, existing.OrganizationId);
        // A closed ticket is history: it is reopened explicitly (status change) before anyone works on it again.
        if (TicketClosureGate.IsClosed(existing.Status)) throw new TicketAlreadyClosedException(existing.Id);

        existing.Status = "Pending";
        existing.PendingReason = reason;
        existing.PendingDetails = details;

        await _context.SaveChangesAsync();
        return existing;
    }

    public async Task<MaintenanceTicket?> ReserveAsync(Guid id, string technician, string? acknowledgedBy = null)
    {
        var existing = await _context.MaintenanceTickets.FindAsync(id);
        if (existing == null) return null;
        // Global (organisation-less) tickets are read-only for tenants (review r9 A-5).
        TenantWriteScope.EnsureMayChange(_context, existing.OrganizationId);
        // A closed ticket is history: it is reopened explicitly (status change) before anyone works on it again.
        if (TicketClosureGate.IsClosed(existing.Status)) throw new TicketAlreadyClosedException(existing.Id);

        var now = DateTimeOffset.UtcNow;
        existing.ReservedBy = technician;
        AssignTo(existing, technician, ActorOf(acknowledgedBy, technician), now);
        if (!string.IsNullOrWhiteSpace(acknowledgedBy))
        {
            TicketEscalationAcknowledgement.Apply(existing, acknowledgedBy, now, pickedUp: true);
        }

        await _context.SaveChangesAsync();
        return existing;
    }

    public async Task<MaintenanceTicket?> QrPickupAsync(Guid id, string technician, string? acknowledgedBy = null)
    {
        var existing = await _context.MaintenanceTickets.FindAsync(id);
        if (existing == null) return null;
        // Global (organisation-less) tickets are read-only for tenants (review r9 A-5).
        TenantWriteScope.EnsureMayChange(_context, existing.OrganizationId);
        // A closed ticket is history: it is reopened explicitly (status change) before anyone works on it again.
        if (TicketClosureGate.IsClosed(existing.Status)) throw new TicketAlreadyClosedException(existing.Id);

        var now = DateTimeOffset.UtcNow;
        existing.QrScannedAt = now;
        // The rule of a status change to InProgress (UpdateStatusAsync): the first start and its reaction time stay
        // (a second technician taking over by QR code does not restart the KPI), ResolvedAt stays as it is, and the
        // transition is recorded.
        var previousStatus = existing.Status;
        existing.Status = TicketStatuses.InProgress;
        if (!string.Equals(previousStatus, TicketStatuses.InProgress, StringComparison.Ordinal))
        {
            TicketAuditTrail.AppendChange(existing, ActorOf(acknowledgedBy, technician), "status", previousStatus, TicketStatuses.InProgress, "Picked up by QR code", now);
        }
        existing.StartedAt ??= now;
        existing.ReactionTimeMinutes ??= (existing.StartedAt.Value - existing.CreatedAt).TotalMinutes;
        if (!string.IsNullOrWhiteSpace(technician))
        {
            AssignTo(existing, technician, ActorOf(acknowledgedBy, technician), now);
            existing.ReservedBy = technician;
        }
        if (!string.IsNullOrWhiteSpace(acknowledgedBy))
        {
            TicketEscalationAcknowledgement.Apply(existing, acknowledgedBy, now, pickedUp: true);
        }

        await _context.SaveChangesAsync();
        return existing;
    }

    public async Task<MaintenanceTicket?> AutoCloseAsync(Guid id, string actor, string reason, string? resolutionNotes = null, string? requestedBy = null)
    {
        var existing = await _context.MaintenanceTickets.FindAsync(id);
        if (existing == null) return null;
        // Global (organisation-less) tickets are read-only for tenants (review r9 A-5).
        TenantWriteScope.EnsureMayChange(_context, existing.OrganizationId);
        // A repeated "fault cleared" (a retried command, a second PLC edge) leaves a closed ticket as it is, as
        // ForceCloseAsync does: no second history entry or comment, and its ResolvedAt (MTTR) does not move.
        if (TicketClosureGate.IsClosed(existing.Status)) return await WithCommentsAsync(existing);

        var now = DateTimeOffset.UtcNow;
        string previousStatus = existing.Status;
        string reportedBy = ReportedBySuffix(requestedBy, actor);
        // Closure gate: with blocking linked tasks still open the cleared fault resolves the ticket instead,
        // and it closes once the tasks are done (TicketTaskLinkService auto-close).
        IReadOnlyList<TicketTaskLink> openTasks = await TicketClosureGate.OpenBlockingLinksAsync(_context, existing.Id);
        string target = openTasks.Count == 0 ? "Closed" : "Resolved";
        // Likewise a Resolved ticket still waiting for its linked tasks: the repeat changes nothing.
        if (string.Equals(previousStatus, target, StringComparison.Ordinal)) return await WithCommentsAsync(existing);
        existing.Status = target;
        // A ticket already Resolved keeps the time it was resolved; a reopened one (ResolvedAt of an earlier
        // resolution still set) is resolved now.
        if (!string.Equals(previousStatus, TicketStatuses.Resolved, StringComparison.Ordinal) || existing.ResolvedAt == null) existing.ResolvedAt = now;
        if (existing.IsLineStop)
        {
            existing.IsLineStop = false;
            existing.LineStopDurationMinutes ??= (now - existing.CreatedAt).TotalMinutes;
        }

        // The machine's text is the ticket's closing note when it has none yet (free text only: a person adds the
        // structured fields later); a note a person wrote is never overwritten.
        TicketClosingNoteRules.ApplyFreeTextOnly(existing, resolutionNotes, actor, now);

        if (openTasks.Count == 0)
        {
            TicketAuditTrail.AppendChange(existing, actor, "status", previousStatus, "Closed", $"Auto-closed by machine: {reason}{reportedBy}", now);
            _context.TicketComments.Add(TicketAuditTrail.Comment(existing, actor,
                resolutionNotes ?? $"Ticket automatically closed by controller. Fault condition cleared: {reason}", now));
        }
        else
        {
            var keys = string.Join(", ", openTasks.Select(l => l.ExternalKey));
            TicketAuditTrail.AppendChange(existing, actor, "status", previousStatus, target,
                $"Resolved by machine: {reason}{reportedBy}; closure waits for linked tasks {keys}", now);
            _context.TicketComments.Add(TicketAuditTrail.Comment(existing, actor,
                (resolutionNotes ?? $"Fault condition cleared: {reason}.") + $" The ticket stays Resolved until the linked tasks {keys} are done.", now));
        }

        await _context.SaveChangesAsync();
        return await WithCommentsAsync(existing);
    }

    public async Task<MaintenanceTicket?> RetractAsync(Guid id, string retractedBy, string reason, string? requestedBy = null)
    {
        var existing = await _context.MaintenanceTickets.FindAsync(id);
        if (existing == null) return null;
        // Global (organisation-less) tickets are read-only for tenants (review r9 A-5).
        TenantWriteScope.EnsureMayChange(_context, existing.OrganizationId);

        if (TicketClosureGate.IsClosing(existing.Status, "Closed"))
        {
            await TicketClosureGate.EnsureCanCloseAsync(_context, existing.Id);
        }

        var now = DateTimeOffset.UtcNow;
        string previousStatus = existing.Status;
        existing.Status = "Closed";
        existing.PendingReason = Heimdall.Contracts.Enums.PendingReason.None;
        existing.PendingDetails = $"Retracted by {retractedBy}: {reason}";
        existing.ResolvedAt = now;

        // The authenticated caller is the author of record; the name given in the request is kept in the text.
        string author = string.IsNullOrWhiteSpace(requestedBy) ? retractedBy : requestedBy;
        TicketAuditTrail.AppendChange(existing, author, "status", previousStatus, "Closed",
            $"Ticket retracted: {reason}{ReportedBySuffix(retractedBy, author, "on behalf of")}", now);
        _context.TicketComments.Add(TicketAuditTrail.Comment(existing, author, $"Ticket retracted by {retractedBy}. Reason: {reason}", now));

        await _context.SaveChangesAsync();
        return await WithCommentsAsync(existing);
    }

    public async Task<MaintenanceTicket?> CloseAfterTasksDoneAsync(Guid id, string actor, string summary)
    {
        var existing = await _context.MaintenanceTickets.FindAsync(id);
        if (existing == null) return null;
        // Only a Resolved ticket is closed by its tasks; every other state is left alone.
        if (!string.Equals(existing.Status, "Resolved", StringComparison.OrdinalIgnoreCase)) return null;
        if ((await TicketClosureGate.OpenBlockingLinksAsync(_context, existing.Id)).Count > 0) return null;

        var now = DateTimeOffset.UtcNow;
        string previousStatus = existing.Status;
        existing.Status = "Closed";
        existing.ResolvedAt ??= now;
        TicketAuditTrail.AppendChange(existing, actor, "status", previousStatus, "Closed", $"Auto-closed: linked tasks done ({summary})", now);
        _context.TicketComments.Add(TicketAuditTrail.Comment(existing, actor,
            $"Ticket closed automatically: all blocking linked tasks are done ({summary}).", now));

        await _context.SaveChangesAsync();
        return await WithCommentsAsync(existing);
    }

    public Task FillBlockingTaskCountsAsync(IReadOnlyCollection<MaintenanceTicket> tickets, CancellationToken cancellationToken = default)
        => TicketClosureGate.FillBlockingTaskCountsAsync(_context, tickets, cancellationToken);

    public async Task<MaintenanceTicket?> ForceCloseAsync(Guid id, string actor, string reason)
    {
        var existing = await _context.MaintenanceTickets.FindAsync(id);
        if (existing == null) return null;
        // Global (organisation-less) tickets are read-only for tenants (review r9 A-5).
        TenantWriteScope.EnsureMayChange(_context, existing.OrganizationId);
        if (TicketClosureGate.IsClosed(existing.Status)) return await WithCommentsAsync(existing);

        var open = await TicketClosureGate.OpenBlockingLinksAsync(_context, existing.Id);
        var keys = open.Count == 0 ? "none" : string.Join(", ", open.Select(l => $"{l.ExternalKey} ({l.Status ?? l.StatusCategory})"));
        var now = DateTimeOffset.UtcNow;
        string previousStatus = existing.Status;
        existing.Status = "Closed";
        existing.ResolvedAt ??= now;
        TicketAuditTrail.AppendChange(existing, actor, "status", previousStatus, "Closed",
            $"Force-closed by administrator: {reason}; open blocking tasks: {keys}", now);
        _context.TicketComments.Add(TicketAuditTrail.Comment(existing, actor,
            $"Ticket force-closed by {actor} despite open linked tasks ({keys}). Reason: {reason}", now));

        await _context.SaveChangesAsync();
        return await WithCommentsAsync(existing);
    }

    /// <summary>Sets the assignee and records a hand-over to another person, as <see cref="UpdateAsync"/> does.</summary>
    private static void AssignTo(MaintenanceTicket ticket, string? assignee, string actor, DateTimeOffset now)
    {
        if (!string.Equals(ticket.AssignedTo ?? string.Empty, assignee ?? string.Empty, StringComparison.Ordinal))
        {
            TicketAuditTrail.AppendChange(ticket, actor, "assignedTo", ticket.AssignedTo, assignee,
                string.IsNullOrWhiteSpace(assignee) ? "Unassigned" : "Handed over", now);
        }
        ticket.AssignedTo = assignee;
    }

    /// <summary>The author of a reserve or QR pick-up entry: the person acting, else the named technician.</summary>
    private static string ActorOf(string? acknowledgedBy, string? technician) =>
        !string.IsNullOrWhiteSpace(acknowledgedBy) ? acknowledgedBy : !string.IsNullOrWhiteSpace(technician) ? technician : "unknown";

    /// <summary>" (reported by X)" when <paramref name="other"/> is known and differs from <paramref name="actor"/>.</summary>
    private static string ReportedBySuffix(string? other, string actor, string verb = "reported by")
        => string.IsNullOrWhiteSpace(other) || string.Equals(other, actor, StringComparison.Ordinal) ? string.Empty : $" ({verb} {other})";

    public async Task<bool> DeleteAsync(Guid id)
    {
        var ticket = await _context.MaintenanceTickets.FindAsync(id);
        if (ticket == null) return false;
        TenantWriteScope.EnsureMayChange(_context, ticket.OrganizationId);
        _context.MaintenanceTickets.Remove(ticket);
        await _context.SaveChangesAsync();
        return true;
    }

    public async Task<int> GetPendingAlertsCountAsync(TimeSpan timeSpan)
    {
        var threshold = DateTime.UtcNow.Subtract(timeSpan);
        try
        {
            return await _context.AgentEvents.CountAsync(e =>
                (e.Level == "Warning" || e.Level == "Error" || e.Level == "Critical") &&
                e.Timestamp >= threshold);
        }
        catch (DbException ex)
        {
            // Dashboard tile: degrade to 0 rather than fail the whole dashboard, but say so.
            _logger.LogWarning(ex, "Counting recent agent warnings failed");
            return 0;
        }
    }

    public async Task<List<AgentEvent>> GetRecentAgentEventsAsync(int count)
    {
        try
        {
            return await _context.AgentEvents
                .OrderByDescending(e => e.Timestamp)
                .Take(count)
                .ToListAsync();
        }
        catch (DbException ex)
        {
            // Dashboard tile: degrade to an empty list rather than fail the whole dashboard, but say so.
            _logger.LogWarning(ex, "Reading recent agent events failed");
            return new List<AgentEvent>();
        }
    }
}
