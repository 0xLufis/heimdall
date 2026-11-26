namespace Heimdall.Infrastructure.Services.Escalations;

using System;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Entities;

/// <summary>What <see cref="TicketEscalationService.AcknowledgeAsync"/> did.</summary>
public enum EscalationAcknowledgementOutcome
{
    /// <summary>The ticket does not exist or is outside the caller's organisation.</summary>
    NotFound,
    /// <summary>The ticket is closed: nothing to acknowledge any more.</summary>
    TicketClosed,
    /// <summary>The ticket has no active escalation.</summary>
    NotEscalated,
    /// <summary>The current level is now acknowledged by the caller.</summary>
    Acknowledged,
    /// <summary>The current level was acknowledged before (by anyone); nothing changed.</summary>
    AlreadyAcknowledged
}

/// <summary>The ticket after an acknowledgement attempt (null when not found) and what happened.</summary>
public sealed record EscalationAcknowledgementResult(MaintenanceTicket? Ticket, EscalationAcknowledgementOutcome Outcome);

/// <summary>
/// Acknowledging a ticket's escalation ("I have seen this"): who and when, for the level it was given at. A person
/// acknowledges explicitly (<c>POST /api/v1/tickets/{id}/escalation/acknowledge</c>) or by picking up the work (start,
/// resume, take over, reserve, QR pick-up); automatic and script changes never acknowledge. Reaching a level clears the
/// acknowledgement (<see cref="Clear"/>), so a higher level is unacknowledged again.
///
/// Acknowledging records attention only: it stops neither the SLA clock nor the matrix, which raises the ticket to the
/// next level when that level's threshold passes, as before. The matrix announces each level once (one event per
/// ticket and level), so there are no repeat notifications an acknowledgement would have to silence.
/// </summary>
public static class TicketEscalationAcknowledgement
{
    /// <summary>History field of an acknowledgement (<see cref="MaintenanceTicket.ChangeHistory"/>).</summary>
    public const string HistoryField = "escalationAcknowledged";

    /// <summary>
    /// Whether <paramref name="ticket"/> has an escalation a person can acknowledge now: escalated, on a level, not
    /// closed.
    /// </summary>
    public static bool CanAcknowledge(MaintenanceTicket ticket) =>
        ticket.IsEscalated && ticket.EscalationLevel > 0 && !TicketClosureGate.IsClosed(ticket.Status);

    /// <summary>
    /// Acknowledges the current level of the tracked <paramref name="ticket"/> as <paramref name="actor"/> and records
    /// it in the change history; the caller saves. False (nothing changed) when there is nothing to acknowledge or the
    /// level is acknowledged already, which keeps the first acknowledgement.
    /// </summary>
    /// <param name="pickedUp">The acknowledgement comes from picking up the work, not from the acknowledge action.</param>
    public static bool Apply(MaintenanceTicket ticket, string actor, DateTimeOffset now, bool pickedUp = false)
    {
        if (string.IsNullOrWhiteSpace(actor) || !CanAcknowledge(ticket) || ticket.EscalationAcknowledged) return false;
        var by = Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(actor.Trim(), 255);
        ticket.EscalationAcknowledgedLevel = ticket.EscalationLevel;
        ticket.EscalationAcknowledgedBy = by;
        ticket.EscalationAcknowledgedAt = now;
        var level = $"L{ticket.EscalationLevel}";
        TicketAuditTrail.AppendChange(ticket, by, HistoryField, null, level,
            pickedUp ? $"Escalation {level} acknowledged: work picked up" : $"Escalation {level} acknowledged", now);
        return true;
    }

    /// <summary>Forgets the acknowledgement (the ticket reached a level, which needs a new one).</summary>
    public static void Clear(MaintenanceTicket ticket)
    {
        ticket.EscalationAcknowledgedLevel = null;
        ticket.EscalationAcknowledgedBy = null;
        ticket.EscalationAcknowledgedAt = null;
    }
}
