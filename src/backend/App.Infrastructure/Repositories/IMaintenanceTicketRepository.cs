using App.Shared.Entities;

namespace App.Infrastructure.Repositories;

public interface IMaintenanceTicketRepository
{
    Task<List<MaintenanceTicket>> GetAllAsync();
    Task<MaintenanceTicket?> GetByIdAsync(Guid id);
    Task<List<MaintenanceTicket>> GetByStatusAsync(string status);
    Task<List<MaintenanceTicket>> GetByDepartmentAsync(string department);
    Task<MaintenanceTicket> CreateAsync(MaintenanceTicket ticket);
    Task<MaintenanceTicket?> UpdateAsync(MaintenanceTicket ticket);
    Task<MaintenanceTicket?> UpdateStatusAsync(Guid id, string status);
    Task<MaintenanceTicket?> EscalateAsync(Guid id, string reason, string escalatedBy, App.Contracts.Enums.EscalationHandoverState handoverState = App.Contracts.Enums.EscalationHandoverState.Notification, string? target = null);
    Task<MaintenanceTicket?> DeescalateAsync(Guid id, string resolvedBy, string? resolutionNotes = null);
    Task<MaintenanceTicket?> SetPendingAsync(Guid id, App.Contracts.Enums.PendingReason reason, string? details);
    Task<MaintenanceTicket?> ReserveAsync(Guid id, string technician);
    Task<MaintenanceTicket?> QrPickupAsync(Guid id, string technician);
    /// <summary>Closes a ticket whose machine condition cleared; records a change-history entry and a transition comment.</summary>
    /// <param name="actor">The machine or controller that cleared the condition.</param>
    /// <param name="requestedBy">Authenticated caller that reported it, when different from the actor.</param>
    Task<MaintenanceTicket?> AutoCloseAsync(Guid id, string actor, string reason, string? resolutionNotes = null, string? requestedBy = null);

    /// <summary>Retracts (closes) a ticket; records a change-history entry and a transition comment.</summary>
    /// <param name="retractedBy">Name given for the retraction (kiosk operator).</param>
    /// <param name="requestedBy">Authenticated caller, recorded as the author when known.</param>
    Task<MaintenanceTicket?> RetractAsync(Guid id, string retractedBy, string reason, string? requestedBy = null);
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

