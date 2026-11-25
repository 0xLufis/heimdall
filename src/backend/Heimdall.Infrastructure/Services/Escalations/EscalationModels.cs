namespace Heimdall.Infrastructure.Services.Escalations;

using System;
using System.Collections.Generic;
using Heimdall.Shared.Escalations;

/// <summary>The matrix in force for an organization, with where it comes from.</summary>
public sealed class EscalationMatrixDocument
{
    /// <summary>The organization key the caller edits (empty = platform default).</summary>
    public string OrganizationKey { get; set; } = string.Empty;
    /// <summary>Version in force (0 = the built-in default, never saved).</summary>
    public int Version { get; set; }
    /// <summary>The caller's organization has no matrix of its own: this is the platform default (or built-in).</summary>
    public bool Inherited { get; set; }
    /// <summary>"platform" or "built-in" when inherited.</summary>
    public string? InheritedFrom { get; set; }
    /// <summary>The caller's own latest version (the expected version for the next save); 0 when none.</summary>
    public int OwnVersion { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
    public string? UpdatedBy { get; set; }
    public string? ChangeNote { get; set; }
    public EscalationMatrixDefinition Definition { get; set; } = new();
    /// <summary>Last round of the automatic runner (null = it has not run yet).</summary>
    public DateTimeOffset? RunnerLastRunAt { get; set; }
}

public sealed class EscalationMatrixVersionSummary
{
    public int Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? ChangeNote { get; set; }
    public int? RestoredFromVersion { get; set; }
    public bool Current { get; set; }
}

public sealed class EscalationMatrixVersionDetail
{
    public int Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public string? ChangeNote { get; set; }
    public int? RestoredFromVersion { get; set; }
    public EscalationMatrixDefinition Definition { get; set; } = new();
}

/// <summary>Save refused: the matrix breaks a rule (errors), or references groups / users that do not exist.</summary>
public sealed class EscalationMatrixValidationException(EscalationMatrixValidation validation)
    : Exception(validation.Errors.Count > 0 ? validation.Errors[0].Message : "The escalation matrix is invalid.")
{
    public EscalationMatrixValidation Validation { get; } = validation;
}

/// <summary>Save refused: someone saved a newer version since the editor loaded (or the save raced another).</summary>
public sealed class EscalationMatrixConflictException(int currentVersion)
    : Exception($"The matrix was changed by someone else (now version {currentVersion}). Reload and apply your changes again.")
{
    public int CurrentVersion { get; } = currentVersion;
}

/// <summary>A hypothetical ticket to preview under a (draft) matrix.</summary>
public sealed class EscalationPreviewRequest
{
    /// <summary>A real ticket to preview; its priority, line stop, creation time and level are used.</summary>
    public Guid? TicketId { get; set; }
    public string? Priority { get; set; }
    public bool IsLineStop { get; set; }
    /// <summary>How long the hypothetical ticket has been open.</summary>
    public int ElapsedMinutes { get; set; }
    public Guid? StationId { get; set; }
    /// <summary>A draft to preview instead of the saved matrix.</summary>
    public EscalationMatrixDefinition? Definition { get; set; }
}

/// <summary>The target a manual escalation goes to instead of the matrix cell's.</summary>
public sealed class EscalationTargetOverride
{
    public string Kind { get; set; } = EscalationTargetKinds.External;
    public string? Value { get; set; }
    public string? Label { get; set; }
}

public sealed class EscalationOverview
{
    public DateTimeOffset GeneratedAt { get; set; }
    public int Days { get; set; }
    /// <summary>IANA time zone the days of <see cref="Timeline"/> are calendar days of (the organisation's; UTC by default).</summary>
    public string TimeZone { get; set; } = "UTC";
    public List<EscalationOverviewLevel> Levels { get; set; } = new();
    public List<TicketEscalationState> Active { get; set; } = new();
    public EscalationOverviewKpis Kpis { get; set; } = new();
    /// <summary>Escalations reached per day (oldest first) and level, over <see cref="Days"/> days.</summary>
    public List<EscalationOverviewDay> Timeline { get; set; } = new();
    public DateTimeOffset? RunnerLastRunAt { get; set; }
    public int MatrixVersion { get; set; }
    /// <summary>True when the window held more events than the overview reads; the oldest days are then incomplete.</summary>
    public bool Truncated { get; set; }
}

public sealed class EscalationOverviewLevel
{
    public int Level { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Active { get; set; }
}

public sealed class EscalationOverviewKpis
{
    public int ActiveTotal { get; set; }
    public int ActiveAutomatic { get; set; }
    public int ActiveManual { get; set; }
    /// <summary>Active escalations whose next level is due within the hour.</summary>
    public int NextLevelWithinHour { get; set; }
    /// <summary>Escalations reached in the window (all levels).</summary>
    public int ReachedInWindow { get; set; }
    /// <summary>Escalations closed (resolved or de-escalated) in the window.</summary>
    public int ClosedInWindow { get; set; }
    /// <summary>Mean minutes from the start of an escalation to its close, over the window's closes; null without any.</summary>
    public double? MeanMinutesToDeescalate { get; set; }
}

public sealed class EscalationOverviewDay
{
    /// <summary>Calendar day (yyyy-MM-dd) in <see cref="EscalationOverview.TimeZone"/>.</summary>
    public string Date { get; set; } = string.Empty;
    /// <summary>The instant the day begins; a day is 23 or 25 hours long across a daylight-saving change.</summary>
    public DateTimeOffset Start { get; set; }
    /// <summary>The instant the day ends (exclusive).</summary>
    public DateTimeOffset End { get; set; }
    /// <summary>Count per level, index 0 = L1.</summary>
    public List<int> PerLevel { get; set; } = new();
    public int Automatic { get; set; }
    public int Manual { get; set; }
}

/// <summary>Pickers of the matrix editor: groups, users and roles of the caller's organization.</summary>
public sealed class EscalationDirectory
{
    public List<EscalationDirectoryEntry> Groups { get; set; } = new();
    public List<EscalationDirectoryEntry> Users { get; set; } = new();
    public List<EscalationDirectoryEntry> Roles { get; set; } = new();
}

public sealed record EscalationDirectoryEntry(string Id, string Name, string? Detail = null);
