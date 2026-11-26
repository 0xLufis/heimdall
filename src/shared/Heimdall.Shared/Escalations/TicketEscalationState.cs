namespace Heimdall.Shared.Escalations;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Heimdall.Contracts.Enums;
using Heimdall.Shared.Entities;

/// <summary>A person an escalation target resolved to.</summary>
public sealed record EscalationRecipient(string Id, string Name);

/// <summary>One level of a ticket's ladder: when it triggers under the matrix, whether and when it was reached, and who it goes to.</summary>
public sealed class TicketEscalationStep
{
    public int Level { get; set; }
    public string LevelId { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    /// <summary>False when the row or the cell is disabled (the ladder skips it).</summary>
    public bool Enabled { get; set; }
    public int ThresholdMinutes { get; set; }
    public DateTimeOffset DueAt { get; set; }
    /// <summary>The threshold passed (by the clock).</summary>
    public bool Due { get; set; }
    /// <summary>The ticket reached this level (history), or passed it on the way up.</summary>
    public bool Reached { get; set; }
    public DateTimeOffset? ReachedAt { get; set; }
    /// <summary>The ticket is escalated at exactly this level now.</summary>
    public bool Current { get; set; }
    public string TargetKind { get; set; } = EscalationTargetKinds.DedicatedEngineer;
    public string? TargetValue { get; set; }
    public string TargetLabel { get; set; } = string.Empty;
    public string Handover { get; set; } = "Notification";
    public List<EscalationRecipient> Recipients { get; set; } = new();
}

public sealed class TicketEscalationHistoryEntry
{
    public Guid Id { get; set; }
    public string Action { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public int Level { get; set; }
    public string? LevelName { get; set; }
    public string? RowKey { get; set; }
    public int? ThresholdMinutes { get; set; }
    public string? TargetKind { get; set; }
    public string? TargetLabel { get; set; }
    public List<EscalationRecipient> Recipients { get; set; } = new();
    public string Handover { get; set; } = "Notification";
    public string? Reason { get; set; }
    public string? Actor { get; set; }
    public DateTimeOffset OccurredAt { get; set; }

    public static TicketEscalationHistoryEntry From(TicketEscalationEvent e) => new()
    {
        Id = e.Id,
        Action = e.Action,
        Source = e.Source,
        Level = e.Level,
        LevelName = e.LevelName,
        RowKey = e.RowKey,
        ThresholdMinutes = e.ThresholdMinutes,
        TargetKind = e.TargetKind,
        TargetLabel = e.TargetLabel,
        Recipients = TicketEscalationState.ParseRecipients(e.RecipientsJson),
        Handover = e.Handover.ToString(),
        Reason = e.Reason,
        Actor = e.Actor,
        OccurredAt = e.OccurredAt
    };
}

/// <summary>
/// A ticket's escalation as the ticket page, the overview and Lua (<c>tickets.escalation(id)</c>) see it: current
/// level, the ladder under the matrix row with the next level and its due time, and the history.
/// </summary>
public sealed class TicketEscalationState
{
    public Guid TicketId { get; set; }
    public string? TicketNumber { get; set; }
    public string Title { get; set; } = string.Empty;
    public string Status { get; set; } = "Open";
    public string Priority { get; set; } = "Medium";
    public bool IsLineStop { get; set; }
    public Guid? StationId { get; set; }
    public string? StationName { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public bool IsEscalated { get; set; }
    /// <summary>Highest level reached (kept after the escalation closed; 0 = never escalated).</summary>
    public int Level { get; set; }
    public string? LevelName { get; set; }
    public DateTimeOffset? LevelReachedAt { get; set; }
    public DateTimeOffset? EscalatedAt { get; set; }
    public string? EscalatedBy { get; set; }
    public string? Reason { get; set; }
    public string? Target { get; set; }
    public string Handover { get; set; } = "Notification";
    /// <summary>Source of the event that set the current level (Matrix, Manual, Rule, Lua).</summary>
    public string? Source { get; set; }

    /// <summary>The current level is acknowledged (<see cref="MaintenanceTicket.EscalationAcknowledged"/>).</summary>
    public bool Acknowledged { get; set; }
    /// <summary>The level the last acknowledgement was given at; null when none is recorded.</summary>
    public int? AcknowledgedLevel { get; set; }
    public string? AcknowledgedBy { get; set; }
    public DateTimeOffset? AcknowledgedAt { get; set; }

    public string RowKey { get; set; } = EscalationRowKeys.Medium;
    /// <summary>The ticket is resolved or closed: nothing escalates any more.</summary>
    public bool Resolved { get; set; }
    /// <summary>The matrix suspends raising while the ticket is Pending.</summary>
    public bool Suspended { get; set; }

    public int? NextLevel { get; set; }
    public string? NextLevelName { get; set; }
    public DateTimeOffset? NextDueAt { get; set; }
    public string? NextTarget { get; set; }

    public int MatrixVersion { get; set; }
    public List<TicketEscalationStep> Ladder { get; set; } = new();
    public List<TicketEscalationHistoryEntry> History { get; set; } = new();

    public static bool IsResolvedStatus(string? status) =>
        string.Equals(status, "Resolved", StringComparison.OrdinalIgnoreCase) || string.Equals(status, "Closed", StringComparison.OrdinalIgnoreCase);

    public static bool IsPendingStatus(string? status) => string.Equals(status, "Pending", StringComparison.OrdinalIgnoreCase);

    /// <summary>The label a cell's target shows before it is resolved to people.</summary>
    public static string TargetLabelOf(EscalationTargetDefinition? target)
    {
        if (target == null) return "Unassigned";
        var label = string.IsNullOrWhiteSpace(target.Label) ? null : target.Label.Trim();
        return target.Kind switch
        {
            EscalationTargetKinds.DedicatedEngineer => "Responsible engineer (dedications)",
            EscalationTargetKinds.PersonnelGroup => label ?? $"Group {target.Value}",
            EscalationTargetKinds.User => label ?? target.Value ?? "User",
            EscalationTargetKinds.Role => label ?? $"Role {target.Value}",
            EscalationTargetKinds.External => target.Value?.Trim() ?? label ?? "External contact",
            _ => label ?? target.Value ?? "Unassigned"
        };
    }

    public static List<EscalationRecipient> ParseRecipients(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try
        {
            return JsonSerializer.Deserialize<List<EscalationRecipient>>(json, EscalationMatrixJson.Options) ?? new();
        }
        catch (JsonException)
        {
            return new();
        }
    }

    public static string SerializeRecipients(IEnumerable<EscalationRecipient> recipients) =>
        JsonSerializer.Serialize(recipients.ToList(), EscalationMatrixJson.Options);

    /// <summary>
    /// Builds the state of <paramref name="ticket"/> under <paramref name="matrix"/> at <paramref name="now"/> from the
    /// ticket's fields and its history (<paramref name="events"/>, any order). Recipients stay empty; the backend
    /// service fills them.
    /// </summary>
    public static TicketEscalationState Build(MaintenanceTicket ticket, EscalationMatrixDefinition matrix, int matrixVersion,
        IEnumerable<TicketEscalationEvent> events, DateTimeOffset now)
    {
        var history = events.OrderBy(e => e.OccurredAt).ToList();
        var ladder = EscalationMatrixEvaluator.Evaluate(matrix, ticket.Priority, ticket.IsLineStop, ticket.CreatedAt, now);
        var resolved = IsResolvedStatus(ticket.Status);
        var level = ticket.EscalationLevel;
        var lastEscalation = history.LastOrDefault(e => e.Action == TicketEscalationActions.Escalated && e.Level == level)
                             ?? history.LastOrDefault(e => e.Action == TicketEscalationActions.Escalated);

        var state = new TicketEscalationState
        {
            TicketId = ticket.Id,
            TicketNumber = ticket.TicketNumber,
            Title = ticket.Title,
            Status = ticket.Status,
            Priority = ticket.Priority,
            IsLineStop = ticket.IsLineStop,
            StationId = ticket.MachineId,
            StationName = ticket.Machine?.Name,
            CreatedAt = ticket.CreatedAt,
            IsEscalated = ticket.IsEscalated,
            Level = level,
            LevelName = matrix.Level(level)?.Name ?? lastEscalation?.LevelName,
            LevelReachedAt = ticket.EscalationLevelReachedAt ?? lastEscalation?.OccurredAt ?? (level > 0 ? ticket.EscalatedAt : null),
            EscalatedAt = ticket.EscalatedAt,
            EscalatedBy = ticket.EscalatedBy,
            Reason = ticket.EscalationReason,
            Target = ticket.EscalationTarget,
            Handover = (ticket.EscalationHandoverState == EscalationHandoverState.None ? EscalationHandoverState.Notification : ticket.EscalationHandoverState).ToString(),
            Source = lastEscalation?.Source,
            Acknowledged = ticket.EscalationAcknowledged,
            AcknowledgedLevel = ticket.EscalationAcknowledgedLevel,
            AcknowledgedBy = ticket.EscalationAcknowledgedBy,
            AcknowledgedAt = ticket.EscalationAcknowledgedAt,
            RowKey = ladder.RowKey,
            Resolved = resolved,
            Suspended = !resolved && matrix.SuspendWhilePending && IsPendingStatus(ticket.Status),
            MatrixVersion = matrixVersion,
            History = history.Select(TicketEscalationHistoryEntry.From).ToList()
        };

        foreach (var step in ladder.Steps)
        {
            var reachedAt = history.Where(e => e.Action == TicketEscalationActions.Escalated && e.Level == step.Level).Select(e => (DateTimeOffset?)e.OccurredAt).FirstOrDefault();
            state.Ladder.Add(new TicketEscalationStep
            {
                Level = step.Level,
                LevelId = step.LevelId,
                Name = step.LevelName,
                Enabled = step.Enabled,
                ThresholdMinutes = step.ThresholdMinutes,
                DueAt = step.DueAt,
                Due = step.Due,
                Reached = step.Level <= level,
                ReachedAt = reachedAt,
                Current = ticket.IsEscalated && step.Level == level,
                TargetKind = step.Cell.Target?.Kind ?? EscalationTargetKinds.DedicatedEngineer,
                TargetValue = step.Cell.Target?.Value,
                TargetLabel = TargetLabelOf(step.Cell.Target),
                Handover = step.Cell.Handover
            });
        }

        if (!resolved)
        {
            var next = ladder.NextAbove(level);
            if (next != null)
            {
                state.NextLevel = next.Level;
                state.NextLevelName = next.LevelName;
                state.NextDueAt = next.DueAt;
                state.NextTarget = TargetLabelOf(next.Cell.Target);
            }
        }
        return state;
    }
}

/// <summary>The matrix that applies to a scope, as Lua (<c>escalation.matrix()</c>) reads it.</summary>
public sealed record EscalationMatrixSnapshot(EscalationMatrixDefinition Definition, int Version, bool Inherited);
