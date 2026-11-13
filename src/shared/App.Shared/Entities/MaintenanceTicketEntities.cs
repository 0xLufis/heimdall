using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using App.Contracts.Enums;

namespace App.Shared.Entities;

/// <summary>
/// Represents a maintenance ticket recorded against equipment, machines, or client PCs.
/// Part of the graph-relational incident management system.
/// </summary>
[Table("maintenance_tickets")]
public partial class MaintenanceTicket
{
    /// <summary>Unique identifier for the maintenance ticket.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>
    /// Human-facing number, stable and unique per organization (<c>TKT-000042</c>), assigned by
    /// <see cref="App.Shared.Data.AppDbContext"/> when the ticket is first saved (<see cref="TicketNumbers"/>).
    /// </summary>
    [MaxLength(32)]
    public string? TicketNumber { get; set; }

    /// <summary>Short summary title of the issue or maintenance requirement.</summary>
    [Required, MaxLength(255)]
    public string Title { get; set; } = string.Empty;

    /// <summary>Detailed description of the issue or ticket work.</summary>
    public string? Description { get; set; }

    /// <summary>Current status (strictly 5 canonical statuses: "Open", "InProgress", "Pending", "Resolved", "Closed").</summary>
    public string Status { get; set; } = "Open";

    /// <summary>Sub-status reason for tickets in Pending status.</summary>
    public PendingReason PendingReason { get; set; } = PendingReason.None;

    /// <summary>Contextual detail for pending status (parts required, external party, action needed).</summary>
    public string? PendingDetails { get; set; }

    /// <summary>Orthogonal escalation flag; a ticket can be escalated in any status.</summary>
    public bool IsEscalated { get; set; } = false;

    /// <summary>Reason for ticket escalation.</summary>
    public string? EscalationReason { get; set; }

    /// <summary>Timestamp when ticket was escalated.</summary>
    public DateTimeOffset? EscalatedAt { get; set; }

    /// <summary>User who initiated the escalation.</summary>
    public string? EscalatedBy { get; set; }

    /// <summary>Timestamp when the escalation was closed/cleared.</summary>
    public DateTimeOffset? EscalationClosedAt { get; set; }

    /// <summary>User who closed/cleared the escalation.</summary>
    public string? EscalationClosedBy { get; set; }

    /// <summary>Priority level (e.g., "Low", "Medium", "High", "Critical").</summary>
    public string Priority { get; set; } = "Medium";

    /// <summary>Flag indicating whether this incident causes plant line stoppage.</summary>
    public bool IsLineStop { get; set; } = false;

    /// <summary>Duration in minutes of line stoppage caused by this ticket.</summary>
    public double? LineStopDurationMinutes { get; set; }

    /// <summary>Responsible department (Assy, SMT, Test, IT, MES, SAP, ProcessEngineering, ProductOwner, etc.).</summary>
    [MaxLength(128)]
    public string? ResponsibleDepartment { get; set; }

    /// <summary>Originator classification (MachineAutomatic, ScheduledMaintenance, ManualUser).</summary>
    [MaxLength(64)]
    public string OriginatorType { get; set; } = "ManualUser";

    /// <summary>Issue classification (Transient, Maintenance, Improvement, Other).</summary>
    [MaxLength(64)]
    public string IssueType { get; set; } = "Maintenance";

    /// <summary>External system operator identifier or badge ID.</summary>
    [MaxLength(128)]
    public string? ExternalOperatorId { get; set; }

    /// <summary>External system operator display name.</summary>
    [MaxLength(255)]
    public string? ExternalOperatorName { get; set; }

    /// <summary>Timestamp when work started on the ticket.</summary>
    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>Timestamp when technician scanned the ticket QR code.</summary>
    public DateTimeOffset? QrScannedAt { get; set; }

    /// <summary>Calculated reaction time in minutes from ticket creation to start / QR pickup.</summary>
    public double? ReactionTimeMinutes { get; set; }

    /// <summary>Technician who reserved the ticket while in Open status.</summary>
    [MaxLength(128)]
    public string? ReservedBy { get; set; }

    /// <summary>Escalation target (DedicatedEngineer, Management, etc.).</summary>
    [MaxLength(128)]
    public string? EscalationTarget { get; set; }

    /// <summary>Handover sub-state for escalation (Notification, HandOff, ParallelWork).</summary>
    public EscalationHandoverState EscalationHandoverState { get; set; } = EscalationHandoverState.None;

    /// <summary>Snapshot of real-time telemetry data-points recorded at ticket raise.</summary>
    public string? TelemetrySnapshot { get; set; }

    /// <summary>Comma-separated or JSON list of grouping tags.</summary>
    public string? Tags { get; set; }

    /// <summary>JSON audit log of ticket modifications allowing historical corrections.</summary>
    public string? ChangeHistory { get; set; }

    /// <summary>Optional organization or plant floor assignment for multi-tenant scoping.</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    /// <summary>Optional reference to associated inventory item.</summary>
    public Guid? EquipmentId { get; set; }
    /// <summary>Navigation property for associated equipment.</summary>
    public BaseInventoryItem? Equipment { get; set; }

    [NotMapped]
    public Guid? AssetId { get => EquipmentId; set => EquipmentId = value; }
    [NotMapped]
    public BaseInventoryItem? Asset { get => Equipment; set => Equipment = value; }

    /// <summary>Optional reference to associated Client PC.</summary>
    public Guid? ClientPcId { get; set; }
    /// <summary>Navigation property for associated Client PC.</summary>
    public ClientPc? ClientPc { get; set; }

    /// <summary>Optional reference to associated Machine / Production Station.</summary>
    public Guid? MachineId { get; set; }
    /// <summary>Navigation property for associated Machine.</summary>
    public Machine? Machine { get; set; }

    /// <summary>Optional reference to specific target MachineComponent slot.</summary>
    public Guid? TargetComponentId { get; set; }
    /// <summary>Navigation property for associated MachineComponent slot.</summary>
    public MachineComponent? TargetComponent { get; set; }

    /// <summary>Device tag (BMK / identifier) of the target component at time of incident.</summary>
    [MaxLength(128)]
    public string? TargetComponentBmk { get; set; }

    /// <summary>Alarm code from PLC or industrial controller if machine-raised.</summary>
    [MaxLength(128)]
    public string? AlarmCode { get; set; }

    /// <summary>PLC or industrial controller error ID.</summary>
    [MaxLength(128)]
    public string? PlcErrorId { get; set; }

    /// <summary>Controller source address or hostname (e.g. TwinCAT AMS NetId, OPC UA endpoint).</summary>
    [MaxLength(255)]
    public string? ControllerSource { get; set; }

    /// <summary>JSON array of affected component GUIDs if multiple sub-components were involved.</summary>
    public string? AffectedComponentIdsJson { get; set; }

    /// <summary>JSON array of strongly-typed TicketTelemetryProbe data captures.</summary>
    public string? TelemetryProbesJson { get; set; }

    /// <summary>User or team assigned to resolve the ticket.</summary>
    public string? AssignedTo { get; set; }

    /// <summary>User who created the ticket.</summary>
    public string? CreatedBy { get; set; }

    /// <summary>Timestamp when ticket was created.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Timestamp when ticket was resolved.</summary>
    public DateTimeOffset? ResolvedAt { get; set; }

    /// <summary>
    /// Resolution due time: creation time plus the SLA target of the ticket's priority
    /// (<c>TicketSlaPolicy</c>). Set by the backend on create and when the priority changes; not client-settable.
    /// </summary>
    public DateTimeOffset? SlaDueAt { get; set; }

    /// <summary>Flexible JSONB metadata for extra ticket context.</summary>
    public JsonDocument? Metadata { get; set; }

    /// <summary>Collection of comments associated with this ticket.</summary>
    public List<TicketComment> Comments { get; set; } = new();

    /// <summary>Collection of file attachments associated with this ticket.</summary>
    public List<TicketAttachment> Attachments { get; set; } = new();
}

/// <summary>
/// Represents a comment posted on a maintenance ticket.
/// </summary>
[Table("ticket_comments")]
public partial class TicketComment
{
    /// <summary>Unique identifier for the comment.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The maintenance ticket ID.</summary>
    public Guid MaintenanceTicketId { get; set; }
    /// <summary>Navigation property for the maintenance ticket.</summary>
    public MaintenanceTicket? MaintenanceTicket { get; set; }

    /// <summary>Author of the comment.</summary>
    [Required, MaxLength(255)]
    public string Author { get; set; } = string.Empty;

    /// <summary>Markdown or plain text content of the comment.</summary>
    [Required]
    public string Content { get; set; } = string.Empty;

    /// <summary>Timestamp when the comment was created.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Represents a file attachment on a maintenance ticket.
/// </summary>
[Table("ticket_attachments")]
public partial class TicketAttachment
{
    /// <summary>Unique identifier for the attachment.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The maintenance ticket ID.</summary>
    public Guid MaintenanceTicketId { get; set; }
    /// <summary>Navigation property for the maintenance ticket.</summary>
    public MaintenanceTicket? MaintenanceTicket { get; set; }

    /// <summary>Optional associated comment ID if attachment belongs to a specific comment.</summary>
    public Guid? CommentId { get; set; }

    /// <summary>Original filename of the attachment.</summary>
    [Required, MaxLength(255)]
    public string FileName { get; set; } = string.Empty;

    /// <summary>Internal storage key or file path.</summary>
    [Required]
    public string StoragePath { get; set; } = string.Empty;

    /// <summary>MIME content type (e.g. "image/png", "application/pdf").</summary>
    public string? ContentType { get; set; }

    /// <summary>Size of the file in bytes.</summary>
    public long FileSizeBytes { get; set; }

    /// <summary>Timestamp when the file was uploaded.</summary>
    public DateTimeOffset UploadedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Per-organization ticket number sequence (<c>ticket_number_counters</c>); the empty key is the global scope.</summary>
public class TicketNumberCounter
{
    [MaxLength(255)]
    public string OrganizationKey { get; set; } = string.Empty;

    /// <summary>The last number handed out.</summary>
    public long LastNumber { get; set; }
}

/// <summary>Format of <see cref="MaintenanceTicket.TicketNumber"/>.</summary>
public static class TicketNumbers
{
    public const string Prefix = "TKT-";
    /// <summary>Digits the sequence number is zero-padded to (longer numbers are not truncated).</summary>
    public const int MinDigits = 6;

    public static string Format(long sequence) => Prefix + sequence.ToString("D" + MinDigits, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Counter key of an organization (null: tickets without an organization).</summary>
    public static string CounterKey(string? organizationId) => organizationId ?? string.Empty;
}

/// <summary>
/// Ticket error template (<c>ticket_error_templates</c>): a catalogue entry that pre-fills a ticket for a known fault
/// (error code, descriptions, default tags, target Kanban state, matching machine types). Organization-scoped;
/// null = shared by every organization.
/// </summary>
public class TicketErrorTemplate
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(255)]
    public string? OrganizationId { get; set; }

    /// <summary>Prevention, Error, Improvement or ETC (<see cref="TicketErrorTemplateCategories"/>).</summary>
    [MaxLength(32)]
    public string Category { get; set; } = TicketErrorTemplateCategories.Error;

    [MaxLength(128)]
    public string ErrorGroup { get; set; } = "General";

    /// <summary>Unique per organization (e.g. E-MOT-01).</summary>
    [MaxLength(64)]
    public string ErrorCode { get; set; } = string.Empty;

    [MaxLength(255)]
    public string ShortDescription { get; set; } = string.Empty;

    public string DetailedDescription { get; set; } = string.Empty;

    [MaxLength(32)]
    public string TargetKanbanState { get; set; } = "Open";

    [MaxLength(128)]
    public string? ExternalEscalationTarget { get; set; }

    public List<string> DefaultTags { get; set; } = new();
    public List<string> SampleTelemetryKeys { get; set; } = new();
    public List<string> AffectedMachineTypes { get; set; } = new();
    public List<string> AssignedTechnologies { get; set; } = new();
    public List<string> AssignedMachineGroups { get; set; } = new();
    public List<string> AssignedMachineIds { get; set; } = new();

    /// <summary>Example PLC function-block state (JSON object: blockName, state, subState, errorCode).</summary>
    public string? SampleFbStateJson { get; set; }

    [MaxLength(255)]
    public string? UpdatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Values of <see cref="TicketErrorTemplate.Category"/>.</summary>
public static class TicketErrorTemplateCategories
{
    public const string Prevention = "Prevention";
    public const string Error = "Error";
    public const string Improvement = "Improvement";
    public const string Etc = "ETC";
    public static readonly IReadOnlyList<string> All = new[] { Prevention, Error, Improvement, Etc };
}
