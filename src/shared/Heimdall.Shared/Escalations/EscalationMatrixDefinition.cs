namespace Heimdall.Shared.Escalations;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Heimdall.Contracts.Enums;
using Heimdall.Contracts.Security;

/// <summary>
/// An escalation matrix: rows are ticket classes (<see cref="EscalationRowKeys"/>: line stop overrides the priority
/// rows), columns are escalation levels (1..<see cref="EscalationMatrixRules.MaxLevels"/>), and each cell says after
/// how many minutes since the ticket was created the level is reached while the ticket is unresolved, who is
/// escalated to, and how (handover). Stored as JSON in <c>escalation_matrix_versions</c>.
/// </summary>
public sealed class EscalationMatrixDefinition
{
    /// <summary>Levels in order: index 0 is L1.</summary>
    public List<EscalationLevelDefinition> Levels { get; set; } = new();

    /// <summary>One row per <see cref="EscalationRowKeys.All"/> key.</summary>
    public List<EscalationRowDefinition> Rows { get; set; } = new();

    /// <summary>
    /// When true (default), the runner does not raise the level of a ticket while it is Pending (waiting for parts,
    /// an external party, ...). The clock is not paused: time spent pending still counts once the ticket leaves Pending.
    /// </summary>
    public bool SuspendWhilePending { get; set; } = true;

    public EscalationLevelDefinition? Level(int number) => number >= 1 && number <= Levels.Count ? Levels[number - 1] : null;

    public EscalationRowDefinition? Row(string key) => Rows.FirstOrDefault(r => string.Equals(r.Key, key, StringComparison.OrdinalIgnoreCase));

    /// <summary>The 1-based number of the level with <paramref name="levelId"/>, or 0.</summary>
    public int LevelNumber(string? levelId) => Levels.FindIndex(l => l.Id == levelId) + 1;

    /// <summary>The cell of <paramref name="row"/> for level <paramref name="number"/> (null when missing).</summary>
    public EscalationCellDefinition? Cell(EscalationRowDefinition row, int number)
    {
        var level = Level(number);
        return level == null ? null : row.Cells.FirstOrDefault(c => c.LevelId == level.Id);
    }

    /// <summary>
    /// Fills gaps a hand-written or older definition may have: every known row exists (missing ones disabled), every
    /// row has one cell per level (missing ones disabled), cells of unknown levels are dropped, rows come in the
    /// canonical order, cells in level order. Does not change anything that validation would refuse.
    /// </summary>
    public EscalationMatrixDefinition Normalize()
    {
        // A request body may carry JSON nulls (levels: null, a null row or cell, a null key): treat them as absent,
        // so validation reports the gap instead of a null reference failing the request.
        Levels = (Levels ?? new()).Where(l => l != null).ToList();
        foreach (var level in Levels) level.Id ??= string.Empty;
        Rows = (Rows ?? new()).Where(r => r != null).ToList();
        foreach (var row in Rows)
        {
            row.Key ??= string.Empty;
            row.Cells = (row.Cells ?? new()).Where(c => c != null).ToList();
            foreach (var cell in row.Cells)
            {
                cell.LevelId ??= string.Empty;
                cell.Target ??= new EscalationTargetDefinition();
                cell.Target.Kind ??= string.Empty;
                cell.Handover ??= string.Empty;
            }
        }

        var rows = new List<EscalationRowDefinition>();
        foreach (var key in EscalationRowKeys.All)
        {
            var row = Row(key) ?? new EscalationRowDefinition { Key = key, Enabled = false };
            row.Key = key;
            var cells = new List<EscalationCellDefinition>();
            foreach (var level in Levels)
            {
                cells.Add(row.Cells.FirstOrDefault(c => c.LevelId == level.Id)
                          ?? new EscalationCellDefinition { LevelId = level.Id, Enabled = false, ThresholdMinutes = 0, Target = new EscalationTargetDefinition() });
            }
            foreach (var cell in cells) cell.Target ??= new EscalationTargetDefinition();
            row.Cells = cells;
            rows.Add(row);
        }
        // Rows with unknown keys stay so validation can name them.
        rows.AddRange(Rows.Where(r => !EscalationRowKeys.All.Contains(r.Key, StringComparer.OrdinalIgnoreCase)));
        Rows = rows;
        return this;
    }

    public EscalationMatrixDefinition Clone() => EscalationMatrixJson.Deserialize(EscalationMatrixJson.Serialize(this))!;
}

public sealed class EscalationLevelDefinition
{
    /// <summary>Stable id (survives renames and reordering), e.g. "l1" or a short random id.</summary>
    public string Id { get; set; } = string.Empty;

    /// <summary>Display name, e.g. "Shift technician".</summary>
    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }
}

public sealed class EscalationRowDefinition
{
    /// <summary><see cref="EscalationRowKeys"/>.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>A disabled row never escalates automatically; a disabled line-stop row lets line stops use their priority row.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>One cell per level, in level order.</summary>
    public List<EscalationCellDefinition> Cells { get; set; } = new();
}

public sealed class EscalationCellDefinition
{
    public string LevelId { get; set; } = string.Empty;

    /// <summary>Disabled cells are skipped: the row jumps to the next enabled level.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Minutes since the ticket was created after which this level is reached (while unresolved).</summary>
    public int ThresholdMinutes { get; set; }

    public EscalationTargetDefinition Target { get; set; } = new();

    /// <summary><see cref="EscalationMatrixRules.HandoverModes"/>: Notification, HandOff or ParallelWork.</summary>
    public string Handover { get; set; } = "Notification";
}

public sealed class EscalationTargetDefinition
{
    /// <summary><see cref="EscalationTargetKinds"/>.</summary>
    public string Kind { get; set; } = EscalationTargetKinds.DedicatedEngineer;

    /// <summary>Group id (PersonnelGroup), user id (User), role name (Role) or contact text (External); unused for DedicatedEngineer.</summary>
    public string? Value { get; set; }

    /// <summary>Display label the editor stored (group or user name at the time); a fallback when the reference is gone.</summary>
    public string? Label { get; set; }
}

/// <summary>Ticket classes (matrix rows). <see cref="LineStop"/> overrides the priority rows when enabled.</summary>
public static class EscalationRowKeys
{
    public const string LineStop = "LineStop";
    public const string Critical = "Critical";
    public const string High = "High";
    public const string Medium = "Medium";
    public const string Low = "Low";

    public static readonly string[] All = { LineStop, Critical, High, Medium, Low };

    /// <summary>The priority row for a ticket priority (unknown priorities: Medium).</summary>
    public static string ForPriority(string? priority) => (priority ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "critical" => Critical,
        "high" => High,
        "low" => Low,
        _ => Medium
    };

    public static string Label(string key) => key == LineStop ? "Line stop" : key;
}

/// <summary>Who a level escalates to.</summary>
public static class EscalationTargetKinds
{
    /// <summary>The station's responsible engineer per dedications / delegation recipes.</summary>
    public const string DedicatedEngineer = "DedicatedEngineer";
    /// <summary>A personnel group (team); value = group id.</summary>
    public const string PersonnelGroup = "PersonnelGroup";
    /// <summary>A specific user; value = user id.</summary>
    public const string User = "User";
    /// <summary>Everyone holding a role in the ticket's organization; value = role name (e.g. manager).</summary>
    public const string Role = "Role";
    /// <summary>Someone outside Heimdall (OEM hotline, contractor); value = free text.</summary>
    public const string External = "External";

    public static readonly string[] All = { DedicatedEngineer, PersonnelGroup, User, Role, External };

    public static bool NeedsValue(string kind) => kind != DedicatedEngineer;
}

/// <summary>Limits the validator and editor share.</summary>
public static class EscalationMatrixRules
{
    public const int MinLevels = 1;
    public const int MaxLevels = 5;
    public const int MaxLevelNameLength = 64;
    public const int MaxLevelIdLength = 32;
    public const int MaxTargetValueLength = 255;
    /// <summary>30 days.</summary>
    public const int MaxThresholdMinutes = 30 * 24 * 60;
    public const int MaxChangeNoteLength = 500;

    public static readonly string[] HandoverModes = { nameof(EscalationHandoverState.Notification), nameof(EscalationHandoverState.HandOff), nameof(EscalationHandoverState.ParallelWork) };

    public static EscalationHandoverState ParseHandover(string? value) =>
        Enum.TryParse<EscalationHandoverState>(value, true, out var parsed) && parsed is EscalationHandoverState.Notification or EscalationHandoverState.HandOff or EscalationHandoverState.ParallelWork
            ? parsed
            : EscalationHandoverState.Notification;
}

/// <summary>Serialization of a definition (camelCase, as the web app sends it).</summary>
public static class EscalationMatrixJson
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.Never
    };

    public static string Serialize(EscalationMatrixDefinition definition) => JsonSerializer.Serialize(definition, Options);

    /// <summary>The definition in <paramref name="json"/>, or null when it is not a readable matrix.</summary>
    public static EscalationMatrixDefinition? Deserialize(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonSerializer.Deserialize<EscalationMatrixDefinition>(json, Options);
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>The built-in matrix every organization starts from (version 0, until someone saves one).</summary>
public static class EscalationMatrixDefaults
{
    public static EscalationMatrixDefinition Create()
    {
        var levels = new List<EscalationLevelDefinition>
        {
            new() { Id = "l1", Name = "Shift lead", Description = "Shift leader of the line takes over coordination" },
            new() { Id = "l2", Name = "Responsible engineer", Description = "The station's dedicated engineer (dedications)" },
            new() { Id = "l3", Name = "Maintenance manager", Description = "Maintenance management decides on resources" },
            new() { Id = "l4", Name = "Plant management", Description = "Plant director; OEM support if configured" }
        };

        EscalationCellDefinition Cell(string level, int minutes, bool enabled = true)
        {
            var (target, handover) = level switch
            {
                "l1" => (new EscalationTargetDefinition { Kind = EscalationTargetKinds.Role, Value = HeimdallRoles.ShiftLeader, Label = "Shift leader" }, "Notification"),
                "l2" => (new EscalationTargetDefinition { Kind = EscalationTargetKinds.DedicatedEngineer }, "HandOff"),
                "l3" => (new EscalationTargetDefinition { Kind = EscalationTargetKinds.Role, Value = HeimdallRoles.Manager, Label = "Manager" }, "ParallelWork"),
                _ => (new EscalationTargetDefinition { Kind = EscalationTargetKinds.Role, Value = HeimdallRoles.PlantDirector, Label = "Plant director" }, "Notification")
            };
            return new EscalationCellDefinition { LevelId = level, Enabled = enabled, ThresholdMinutes = minutes, Target = target, Handover = handover };
        }

        EscalationRowDefinition Row(string key, params (int Minutes, bool Enabled)[] cells) => new()
        {
            Key = key,
            Enabled = true,
            Cells = cells.Select((c, i) => Cell(levels[i].Id, c.Minutes, c.Enabled)).ToList()
        };

        return new EscalationMatrixDefinition
        {
            Levels = levels,
            SuspendWhilePending = true,
            Rows = new List<EscalationRowDefinition>
            {
                Row(EscalationRowKeys.LineStop, (5, true), (15, true), (30, true), (60, true)),
                Row(EscalationRowKeys.Critical, (15, true), (30, true), (60, true), (120, true)),
                Row(EscalationRowKeys.High, (30, true), (120, true), (240, true), (480, false)),
                Row(EscalationRowKeys.Medium, (120, true), (480, true), (1440, true), (2880, false)),
                Row(EscalationRowKeys.Low, (480, true), (1440, true), (2880, false), (4320, false))
            }
        };
    }
}
