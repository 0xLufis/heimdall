using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using Heimdall.Contracts.Enums;

namespace Heimdall.Shared.Entities;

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
    /// <see cref="Heimdall.Shared.Data.AppDbContext"/> when the ticket is first saved (<see cref="TicketNumbers"/>).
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

    /// <summary>
    /// Highest escalation-matrix level the ticket reached (0 = never escalated). Server-owned: set by the matrix
    /// runner, a manual escalation or an automatic rule, never from a request body. It is kept when the escalation is
    /// closed, so the runner raises again only once the next level's threshold passes.
    /// </summary>
    public int EscalationLevel { get; set; }

    /// <summary>When the ticket reached <see cref="EscalationLevel"/> ("time at level").</summary>
    public DateTimeOffset? EscalationLevelReachedAt { get; set; }

    /// <summary>
    /// The escalation level a person acknowledged ("I have seen this"), with <see cref="EscalationAcknowledgedBy"/> and
    /// <see cref="EscalationAcknowledgedAt"/>. Server-owned: set by the acknowledge endpoint and when a person picks up
    /// the work (start, resume, take over, reserve, QR pick-up), cleared whenever the ticket reaches a level
    /// (<c>TicketEscalationService.ApplyLevelAsync</c>), so a higher level is unacknowledged again. Acknowledging
    /// stops neither the SLA clock nor the matrix.
    /// </summary>
    public int? EscalationAcknowledgedLevel { get; set; }

    /// <summary>Who acknowledged <see cref="EscalationAcknowledgedLevel"/>.</summary>
    [MaxLength(255)]
    public string? EscalationAcknowledgedBy { get; set; }

    /// <summary>When <see cref="EscalationAcknowledgedLevel"/> was acknowledged.</summary>
    public DateTimeOffset? EscalationAcknowledgedAt { get; set; }

    /// <summary>
    /// The ticket is escalated and its current level is acknowledged (read-only, not stored): the board and list
    /// badges tell acknowledged escalations from unacknowledged ones by it.
    /// </summary>
    [NotMapped]
    public bool EscalationAcknowledged =>
        IsEscalated && EscalationLevel > 0 && EscalationAcknowledgedAt != null && EscalationAcknowledgedLevel == EscalationLevel;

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

    /// <summary>Numeric error code the client reported (PLC error number, e.g. 4012); kept as sent.</summary>
    public int? ReportedErrorNumber { get; set; }

    /// <summary>Symbolic error name the client reported (PLC enum name, e.g. E_GRIPPER_TIMEOUT); kept as sent.</summary>
    [MaxLength(128)]
    public string? ReportedErrorName { get; set; }

    /// <summary>Error-catalog revision the client says it was built against (PLC firmware / agent); kept as sent.</summary>
    public int? ReportedCatalogRevision { get; set; }

    /// <summary>Error-definition version the client says it knows; kept as sent.</summary>
    public int? ReportedErrorVersion { get; set; }

    /// <summary>
    /// Error definition (<see cref="TicketErrorTemplate.Id"/>) the server resolved the reported code to.
    /// Server-owned: set when the ticket is opened, never from a request body.
    /// </summary>
    public Guid? ErrorDefinitionId { get; set; }

    /// <summary>Version of <see cref="ErrorDefinitionId"/> the reported code resolved to (<see cref="TicketErrorTemplateVersion.Version"/>).</summary>
    public int? ErrorDefinitionVersion { get; set; }

    /// <summary>Catalog revision the resolution was made against (the stated one, or the current one).</summary>
    public int? ErrorCatalogRevision { get; set; }

    /// <summary>How the reported code was resolved (<see cref="ErrorResolutionKinds"/>); null when the ticket carries no error code.</summary>
    [MaxLength(32)]
    public string? ErrorResolution { get; set; }

    /// <summary>
    /// The resolved definition version, filled by the ticket read endpoints for display (not stored on the ticket row).
    /// </summary>
    [NotMapped]
    public TicketErrorTemplateVersion? ErrorDefinition { get; set; }

    /// <summary>
    /// Linked tasks that still block closing the ticket (the closure gate's definition: blocking and not done,
    /// <c>Unknown</c> included), filled by the ticket list and read endpoints for display (not stored). Null where
    /// it was not computed.
    /// </summary>
    [NotMapped]
    public int? BlockingTaskCount { get; set; }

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
    /// Closing note, Issue field: what was wrong. Required (with <see cref="ClosingNoteImmediateAction"/>) when a person
    /// resolves the ticket (<c>POST /api/v1/tickets/{id}/resolve</c>); empty on notes that hold free text only (legacy
    /// resolution summaries, Lua and machine closes). Server-owned: written by the resolve and closing-note endpoints.
    /// </summary>
    [MaxLength(TicketClosingNoteLimits.FieldMaxLength)]
    public string? ClosingNoteIssue { get; set; }

    /// <summary>Closing note, Immediate action field: what was done to restore operation.</summary>
    [MaxLength(TicketClosingNoteLimits.FieldMaxLength)]
    public string? ClosingNoteImmediateAction { get; set; }

    /// <summary>Closing note, Root cause field (optional; can be filled or amended after the ticket is resolved or closed).</summary>
    [MaxLength(TicketClosingNoteLimits.FieldMaxLength)]
    public string? ClosingNoteRootCause { get; set; }

    /// <summary>Closing note, Long-term action field (optional; can be filled or amended later, like the root cause).</summary>
    [MaxLength(TicketClosingNoteLimits.FieldMaxLength)]
    public string? ClosingNoteLongTermAction { get; set; }

    /// <summary>
    /// The original free text of the closing note, kept as written: the technician's own note beside the four fields,
    /// a legacy "Resolution Summary" (migration <c>TicketClosingNote</c>), or the text a Lua script or a machine closed
    /// the ticket with. A future structurer (<c>IClosingNoteStructurer</c>) proposes the four fields from it.
    /// </summary>
    [MaxLength(TicketClosingNoteLimits.FreeTextMaxLength)]
    public string? ClosingNoteFreeText { get; set; }

    /// <summary>
    /// Provenance of the closing note (<see cref="ClosingNoteSources"/>): <c>Manual</c> (typed by a person or recorded
    /// as given) or <c>Converted</c> (proposed by a structurer from the free text). Null when the ticket has no note.
    /// </summary>
    [MaxLength(16)]
    public string? ClosingNoteSource { get; set; }

    /// <summary>Opaque identifier of the structurer that converted the note (converted notes only).</summary>
    [MaxLength(128)]
    public string? ClosingNoteConverterId { get; set; }

    /// <summary>Whether a person reviewed a converted note before it was saved (converted notes only; null otherwise).</summary>
    public bool? ClosingNoteReviewed { get; set; }

    /// <summary>Who wrote the closing note last (resolve or amendment).</summary>
    [MaxLength(255)]
    public string? ClosingNoteRecordedBy { get; set; }

    /// <summary>When the closing note was written last.</summary>
    public DateTimeOffset? ClosingNoteRecordedAt { get; set; }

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

/// <summary>Values of <see cref="MaintenanceTicket.ClosingNoteSource"/>.</summary>
public static class ClosingNoteSources
{
    /// <summary>Typed by a person, or recorded as a script or machine gave it.</summary>
    public const string Manual = "Manual";
    /// <summary>Proposed by a closing-note structurer from free text (shown to a person before it was saved).</summary>
    public const string Converted = "Converted";
}

/// <summary>Length limits of the closing note's fields (<see cref="MaintenanceTicket.ClosingNoteIssue"/> and its siblings).</summary>
public static class TicketClosingNoteLimits
{
    /// <summary>Most characters of each of the four structured fields.</summary>
    public const int FieldMaxLength = 4000;
    /// <summary>Most characters of the free text (a ticket comment's limit).</summary>
    public const int FreeTextMaxLength = 10000;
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

    /// <summary>Symbolic error name (PLC enum name), unique per organization (e.g. E-MOT-01, E_GRIPPER_TIMEOUT).</summary>
    [MaxLength(64)]
    public string ErrorCode { get; set; } = string.Empty;

    /// <summary>
    /// Numeric error code the PLC reports (e.g. 4012); optional, unique per organization among current definitions
    /// (checked by the application, not by an index, so an import may swap two numbers).
    /// </summary>
    public int? NumericCode { get; set; }

    /// <summary>Latest immutable version of this definition (<see cref="TicketErrorTemplateVersion"/>); bumped automatically on change.</summary>
    public int CurrentVersion { get; set; } = 1;

    /// <summary>SHA-256 of the current content (<c>ErrorDefinitionContent</c>), to detect no-op edits and imports.</summary>
    [MaxLength(64)]
    public string? ContentHash { get; set; }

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

/// <summary>
/// Immutable snapshot of a <see cref="TicketErrorTemplate"/> (an error definition) at one version
/// (<c>ticket_error_template_versions</c>). A new row is written whenever the definition's content changes
/// (renumbering, renaming or any other field); rows are never updated or deleted, so a ticket's
/// <see cref="MaintenanceTicket.ErrorDefinitionId"/> + <see cref="MaintenanceTicket.ErrorDefinitionVersion"/> always
/// resolve, even after the definition itself was deleted.
/// </summary>
public class TicketErrorTemplateVersion
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Stable identity of the definition (<see cref="TicketErrorTemplate.Id"/>); no foreign key, versions outlive deletion.</summary>
    public Guid TemplateId { get; set; }

    [MaxLength(255)]
    public string? OrganizationId { get; set; }

    /// <summary>1, 2, 3 ... per definition.</summary>
    public int Version { get; set; }

    /// <summary>Catalog revision (<see cref="ErrorCatalogRevision.Revision"/>) from which this version is in force.</summary>
    public int CatalogRevision { get; set; }

    /// <summary>Symbolic name at this version.</summary>
    [MaxLength(64)]
    public string ErrorCode { get; set; } = string.Empty;

    /// <summary>Numeric code at this version.</summary>
    public int? NumericCode { get; set; }

    [MaxLength(32)]
    public string Category { get; set; } = TicketErrorTemplateCategories.Error;

    [MaxLength(128)]
    public string ErrorGroup { get; set; } = "General";

    [MaxLength(255)]
    public string ShortDescription { get; set; } = string.Empty;

    /// <summary>Full content snapshot (JSON of <c>ErrorDefinitionContent</c>).</summary>
    public string ContentJson { get; set; } = "{}";

    /// <summary>SHA-256 (hex) of <see cref="ContentJson"/>'s canonical form; empty on rows migrated from before versioning.</summary>
    [MaxLength(64)]
    public string ContentHash { get; set; } = string.Empty;

    /// <summary>What changed against the previous version (<see cref="ErrorDefinitionChangeKinds"/>, comma-separated).</summary>
    [MaxLength(128)]
    public string ChangeKind { get; set; } = ErrorDefinitionChangeKinds.Created;

    /// <summary>The definition was deleted at this version (tombstone: content of the last live version).</summary>
    public bool IsRetired { get; set; }

    public DateTimeOffset ValidFrom { get; set; } = DateTimeOffset.UtcNow;

    [MaxLength(255)]
    public string? CreatedBy { get; set; }
}

/// <summary>
/// One revision of an organization's error catalog as a whole (<c>error_catalog_revisions</c>): monotonic per
/// organization (the empty key is the shared catalog). Every create, edit, import or delete that changes at least one
/// definition allocates exactly one revision; PLC firmware and agents report the revision they were built against.
/// </summary>
public class ErrorCatalogRevision
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Organization id, or the empty string for the shared catalog (<see cref="TicketNumbers.CounterKey"/> convention).</summary>
    [MaxLength(255)]
    public string OrganizationKey { get; set; } = string.Empty;

    public int Revision { get; set; }

    /// <summary>Definitions that got a new version in this revision.</summary>
    public int ChangedDefinitions { get; set; }

    /// <summary>create, update, import, delete or migration.</summary>
    [MaxLength(32)]
    public string Source { get; set; } = string.Empty;

    [MaxLength(255)]
    public string? CreatedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Values of <see cref="TicketErrorTemplateVersion.ChangeKind"/>.</summary>
public static class ErrorDefinitionChangeKinds
{
    public const string Created = "Created";
    public const string Renumbered = "Renumbered";
    public const string Renamed = "Renamed";
    public const string Content = "Content";
    public const string Retired = "Retired";
    public const string Migrated = "Migrated";
}

/// <summary>Values of <see cref="MaintenanceTicket.ErrorResolution"/>.</summary>
public static class ErrorResolutionKinds
{
    /// <summary>Resolved against the catalog revision the client stated.</summary>
    public const string CatalogRevision = "CatalogRevision";
    /// <summary>Resolved against the current catalog.</summary>
    public const string Current = "Current";
    /// <summary>Not in the current catalog; resolved through an earlier version's name or number (renamed, renumbered or deleted since).</summary>
    public const string History = "History";
    /// <summary>The code matches no definition, current or past: the ticket is opened anyway.</summary>
    public const string Unresolved = "Unresolved";
}
