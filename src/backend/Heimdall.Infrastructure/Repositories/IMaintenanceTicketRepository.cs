using Heimdall.Shared.Entities;

namespace Heimdall.Infrastructure.Repositories;

public interface IMaintenanceTicketRepository
{
    Task<List<MaintenanceTicket>> GetAllAsync();
    Task<MaintenanceTicket?> GetByIdAsync(Guid id);
    Task<List<MaintenanceTicket>> GetByStatusAsync(string status);
    Task<List<MaintenanceTicket>> GetByDepartmentAsync(string department);
    Task<MaintenanceTicket> CreateAsync(MaintenanceTicket ticket);
    /// <summary>
    /// Copies the editable fields of <paramref name="ticket"/> onto the stored ticket (or saves the tracked entity
    /// itself, as the Lua provider does). Status, timing and KPI fields, the reservation, the change history and the
    /// escalation state are never copied from a detached body; a changed line-stop duration is recorded in the
    /// history as <paramref name="changedBy"/>'s correction.
    /// </summary>
    /// <exception cref="TicketClosureBlockedException">The update closes the ticket while blocking linked tasks are open.</exception>
    Task<MaintenanceTicket?> UpdateAsync(MaintenanceTicket ticket, string? changedBy = null);
    /// <summary>Changes the status (one of <see cref="TicketStatuses.All"/>) and records the change as <paramref name="changedBy"/>'s.</summary>
    /// <param name="byPerson">
    /// <paramref name="changedBy"/> is a person (a REST caller), not a script: moving the ticket into InProgress
    /// (start, resume, take over) then acknowledges its current escalation level as that person, and a person cannot
    /// resolve by a status change (<see cref="ResolveAsync"/> takes the closing note).
    /// </param>
    /// <exception cref="TicketClosureBlockedException">Closing while blocking linked tasks are open.</exception>
    /// <exception cref="ArgumentException"><paramref name="status"/> is not a ticket status.</exception>
    /// <exception cref="Heimdall.Infrastructure.Services.ClosingNotes.ClosingNoteRequiredException">A person's change to Resolved.</exception>
    Task<MaintenanceTicket?> UpdateStatusAsync(Guid id, string status, string? changedBy = null, bool byPerson = false);
    /// <summary>
    /// A person resolves the ticket with a closing note (Issue and Immediate action required; Root cause, Long-term
    /// action and the free text optional), recorded as <paramref name="actor"/>'s. A Resolved ticket keeps its status and
    /// gets the new note. Null when the ticket is unknown.
    /// </summary>
    /// <exception cref="Heimdall.Infrastructure.Services.ClosingNotes.ClosingNoteRequiredException">Issue or Immediate action is missing.</exception>
    /// <exception cref="ArgumentException">A part of the note is too long.</exception>
    /// <exception cref="TicketAlreadyClosedException">The ticket is Closed (reopen it first).</exception>
    Task<MaintenanceTicket?> ResolveAsync(Guid id, Heimdall.Infrastructure.Services.ClosingNotes.ClosingNoteFields note, string? freeText, string actor);

    /// <summary>
    /// Fills or amends the closing note (any status, Closed included): null parts stay, empty ones are cleared (not
    /// Issue or Immediate action); each change is recorded in the history. Null when the ticket is unknown.
    /// </summary>
    /// <exception cref="Heimdall.Infrastructure.Services.ClosingNotes.ClosingNoteRequiredException">The ticket has no closing note.</exception>
    /// <exception cref="ArgumentException">A required part would be cleared, or a part is too long.</exception>
    Task<MaintenanceTicket?> AmendClosingNoteAsync(Guid id, Heimdall.Infrastructure.Services.ClosingNotes.ClosingNoteFields note, string? freeText, string actor);
    Task<MaintenanceTicket?> EscalateAsync(Guid id, string reason, string escalatedBy, Heimdall.Contracts.Enums.EscalationHandoverState handoverState = Heimdall.Contracts.Enums.EscalationHandoverState.Notification, string? target = null);
    Task<MaintenanceTicket?> DeescalateAsync(Guid id, string resolvedBy, string? resolutionNotes = null);
    /// <summary>A person acknowledges the ticket's current escalation level (idempotent; refused when closed or not escalated).</summary>
    Task<Heimdall.Infrastructure.Services.Escalations.EscalationAcknowledgementResult> AcknowledgeEscalationAsync(Guid id, string actor);
    Task<MaintenanceTicket?> SetPendingAsync(Guid id, Heimdall.Contracts.Enums.PendingReason reason, string? details);
    /// <summary>Reserves the ticket for <paramref name="technician"/>; with <paramref name="acknowledgedBy"/> (the person acting) its escalation is acknowledged.</summary>
    Task<MaintenanceTicket?> ReserveAsync(Guid id, string technician, string? acknowledgedBy = null);
    /// <summary>QR pick-up: In progress for <paramref name="technician"/>; with <paramref name="acknowledgedBy"/> (the person acting) its escalation is acknowledged.</summary>
    Task<MaintenanceTicket?> QrPickupAsync(Guid id, string technician, string? acknowledgedBy = null);
    /// <summary>
    /// Closes a ticket whose machine condition cleared; records a change-history entry and a transition comment.
    /// With blocking linked tasks still open (closure gate) the ticket is moved to Resolved instead.
    /// </summary>
    /// <param name="actor">The machine or controller that cleared the condition.</param>
    /// <param name="requestedBy">Authenticated caller that reported it, when different from the actor.</param>
    Task<MaintenanceTicket?> AutoCloseAsync(Guid id, string actor, string reason, string? resolutionNotes = null, string? requestedBy = null);

    /// <summary>Retracts (closes) a ticket; records a change-history entry and a transition comment.</summary>
    /// <exception cref="TicketClosureBlockedException">Blocking linked tasks are open.</exception>
    /// <param name="retractedBy">Name given for the retraction (kiosk operator).</param>
    /// <param name="requestedBy">Authenticated caller, recorded as the author when known.</param>
    Task<MaintenanceTicket?> RetractAsync(Guid id, string retractedBy, string reason, string? requestedBy = null);

    /// <summary>
    /// Closes a Resolved ticket whose blocking linked tasks are all done (task-driven auto-close); records a
    /// change-history entry and a transition comment. Null when the ticket is unknown, not Resolved, or still blocked.
    /// </summary>
    Task<MaintenanceTicket?> CloseAfterTasksDoneAsync(Guid id, string actor, string summary);

    /// <summary>
    /// Closes a ticket despite open blocking tasks (platform administrators only, enforced by the caller), recording
    /// the reason and the open tasks in the change history and a comment. Null when the ticket is unknown.
    /// </summary>
    Task<MaintenanceTicket?> ForceCloseAsync(Guid id, string actor, string reason);

    /// <summary>
    /// Sets <see cref="MaintenanceTicket.BlockingTaskCount"/> on the tickets in one grouped query (the closure gate's
    /// open blocking links, read without tenant filters like the gate; <see cref="TicketClosureGate.FillBlockingTaskCountsAsync"/>).
    /// </summary>
    Task FillBlockingTaskCountsAsync(IReadOnlyCollection<MaintenanceTicket> tickets, CancellationToken cancellationToken = default);
    Task<bool> DeleteAsync(Guid id);

    /// <summary>Comments of a ticket, oldest first; null when the ticket does not exist (or is outside the tenant scope).</summary>
    Task<List<TicketComment>?> GetCommentsAsync(Guid ticketId);

    /// <summary>Adds a comment; null when the ticket does not exist (or is outside the tenant scope).</summary>
    Task<TicketComment?> AddCommentAsync(Guid ticketId, string author, string content);

    /// <summary>Machine service log entries linked to a ticket, newest first; null when the ticket does not exist.</summary>
    Task<List<MachineServiceLog>?> GetServiceLogsAsync(Guid ticketId);
    Task<int> GetPendingAlertsCountAsync(TimeSpan timeSpan);
    Task<List<AgentEvent>> GetRecentAgentEventsAsync(int count);
}

