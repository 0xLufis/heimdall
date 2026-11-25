namespace Heimdall.Shared.Entities;

using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Heimdall.Contracts.Enums;

/// <summary>
/// One saved version of an organization's escalation matrix (<c>escalation_matrix_versions</c>). Versions are
/// append-only and monotonic per <see cref="OrganizationKey"/> (the empty key is the platform default every
/// organization without its own matrix inherits); the newest version is the matrix in force. A save or a restore
/// inserts version <c>current + 1</c>: two concurrent saves collide on the unique (organization, version) index, so
/// the second one gets a conflict instead of silently overwriting the first. The definition is the JSON of
/// <see cref="Heimdall.Shared.Escalations.EscalationMatrixDefinition"/>.
/// </summary>
[Table("escalation_matrix_versions")]
public class EscalationMatrixVersion
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Organization id, or the empty string for the platform default.</summary>
    [MaxLength(128)]
    public string OrganizationKey { get; set; } = string.Empty;

    /// <summary>1, 2, 3 ... per organization key.</summary>
    public int Version { get; set; }

    /// <summary>JSON of the matrix definition (levels, rows, cells).</summary>
    [Required]
    public string DefinitionJson { get; set; } = "{}";

    /// <summary>Why it changed (required on save; "Restored version N" on restore).</summary>
    [MaxLength(500)]
    public string? ChangeNote { get; set; }

    /// <summary>The version this one copies when it was created by a restore.</summary>
    public int? RestoredFromVersion { get; set; }

    [MaxLength(255)]
    public string? CreatedBy { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// One step in a ticket's escalation history (<c>ticket_escalation_events</c>): reaching a level (by the matrix runner,
/// a person, an automatic rule or a Lua script), a manual de-escalation, or the close of the escalation when the ticket
/// was resolved. The matrix runner writes at most one <see cref="TicketEscalationActions.Escalated"/> event per ticket
/// and level (unique partial index), which keeps it idempotent even if two instances raced past the lease.
/// </summary>
[Table("ticket_escalation_events")]
public class TicketEscalationEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid TicketId { get; set; }

    /// <summary>The ticket's organization (tenant filter).</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    /// <summary><see cref="TicketEscalationActions"/>.</summary>
    [MaxLength(32)]
    public string Action { get; set; } = TicketEscalationActions.Escalated;

    /// <summary><see cref="TicketEscalationSources"/>.</summary>
    [MaxLength(32)]
    public string Source { get; set; } = TicketEscalationSources.Manual;

    /// <summary>Level reached (1-based); for a close or de-escalation the level the ticket was at.</summary>
    public int Level { get; set; }

    /// <summary>Level name at the time (levels can be renamed later).</summary>
    [MaxLength(64)]
    public string? LevelName { get; set; }

    /// <summary>Matrix row the ticket was classified into (LineStop, Critical, High, Medium, Low).</summary>
    [MaxLength(32)]
    public string? RowKey { get; set; }

    /// <summary>The matrix threshold that fired (matrix events only).</summary>
    public int? ThresholdMinutes { get; set; }

    /// <summary>Target kind (<c>Heimdall.Shared.Escalations.EscalationTargetKinds</c>).</summary>
    [MaxLength(32)]
    public string? TargetKind { get; set; }

    /// <summary>Target reference: group id, user id, role name or external contact text.</summary>
    [MaxLength(255)]
    public string? TargetValue { get; set; }

    /// <summary>Readable target ("Line 3 maintenance team", "Dedicated engineer: Anna Kovács").</summary>
    [MaxLength(255)]
    public string? TargetLabel { get; set; }

    /// <summary>JSON array of the people the target resolved to (<c>[{"id":"...","name":"..."}]</c>).</summary>
    public string? RecipientsJson { get; set; }

    public EscalationHandoverState Handover { get; set; } = EscalationHandoverState.Notification;

    [MaxLength(1000)]
    public string? Reason { get; set; }

    /// <summary>User name, or <c>System:EscalationMatrix</c> / <c>System:AutoCollisionRule</c> / a script name.</summary>
    [MaxLength(255)]
    public string? Actor { get; set; }

    /// <summary>Matrix version in force when the event was written.</summary>
    public int? MatrixVersion { get; set; }

    public DateTimeOffset OccurredAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Values of <see cref="TicketEscalationEvent.Action"/>.</summary>
public static class TicketEscalationActions
{
    /// <summary>A level was reached (first escalation or a raise).</summary>
    public const string Escalated = "Escalated";
    /// <summary>Someone closed the escalation while the ticket stayed open.</summary>
    public const string Deescalated = "Deescalated";
    /// <summary>The ticket was resolved or closed, which ends its escalation.</summary>
    public const string Closed = "Closed";
}

/// <summary>Values of <see cref="TicketEscalationEvent.Source"/>.</summary>
public static class TicketEscalationSources
{
    /// <summary>The escalation matrix runner (time thresholds).</summary>
    public const string Matrix = "Matrix";
    /// <summary>A person (ticket page, kanban, API).</summary>
    public const string Manual = "Manual";
    /// <summary>A built-in rule (robot collision on ticket creation).</summary>
    public const string Rule = "Rule";
    /// <summary>A Lua automation script (<c>tickets.escalate</c>).</summary>
    public const string Lua = "Lua";

    /// <summary>Actor name the matrix runner writes.</summary>
    public const string MatrixActor = "System:EscalationMatrix";
}

/// <summary>
/// Lease of a singleton background job across backend instances (<c>escalation_runner_leases</c>). The escalation
/// runner claims the row named <see cref="EscalationRunnerName"/> with an optimistic-concurrency update and renews
/// it every round; other instances skip their round while it is held, and take over once it lapses (owner died).
/// Also the runner's heartbeat for the UI (last round, escalations raised).
/// </summary>
[Table("escalation_runner_leases")]
public class EscalationRunnerLease
{
    public const string EscalationRunnerName = "ticket-escalation";

    [Key, MaxLength(64)]
    public string Name { get; set; } = EscalationRunnerName;

    [MaxLength(128)]
    public string? LeaseOwner { get; set; }

    public DateTimeOffset? LeaseExpiresAt { get; set; }

    public DateTimeOffset? LastRunAt { get; set; }

    /// <summary>Levels raised in the last round.</summary>
    public int LastRunEscalations { get; set; }

    /// <summary>Escalations closed (ticket resolved) in the last round.</summary>
    public int LastRunClosures { get; set; }

    /// <summary>Optimistic concurrency token, renewed by every claim.</summary>
    [ConcurrencyCheck]
    public Guid Version { get; set; } = Guid.NewGuid();
}
