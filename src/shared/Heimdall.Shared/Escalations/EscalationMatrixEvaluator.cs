namespace Heimdall.Shared.Escalations;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Heimdall.Contracts.Security;

/// <summary>One level of a ticket's ladder under a matrix row.</summary>
public sealed record EscalationLadderStep(
    int Level,
    string LevelId,
    string LevelName,
    bool Enabled,
    int ThresholdMinutes,
    DateTimeOffset DueAt,
    bool Due,
    EscalationCellDefinition Cell);

/// <summary>Where a ticket stands under a matrix at a point in time; <c>DueLevel</c> is the highest enabled level whose threshold passed (0 = none).</summary>
public sealed record EscalationLadder(
    string RowKey,
    bool RowEnabled,
    int DueLevel,
    IReadOnlyList<EscalationLadderStep> Steps)
{
    /// <summary>The first enabled step above <paramref name="currentLevel"/> (null at the top).</summary>
    public EscalationLadderStep? NextAbove(int currentLevel) =>
        RowEnabled ? Steps.FirstOrDefault(s => s.Enabled && s.Level > currentLevel) : null;
}

/// <summary>
/// Pure matrix arithmetic. The clock is the time since the ticket was created; a level is due once that reaches its
/// threshold. The row is the line-stop row for line-stop tickets (when that row is enabled), else the priority row.
/// </summary>
public static class EscalationMatrixEvaluator
{
    /// <summary>The row a ticket is classified into (line stop overrides the priority while its row is enabled).</summary>
    public static string RowKeyFor(EscalationMatrixDefinition matrix, string? priority, bool isLineStop)
    {
        if (isLineStop && matrix.Row(EscalationRowKeys.LineStop) is { Enabled: true }) return EscalationRowKeys.LineStop;
        return EscalationRowKeys.ForPriority(priority);
    }

    public static EscalationLadder Evaluate(EscalationMatrixDefinition matrix, string? priority, bool isLineStop, DateTimeOffset createdAt, DateTimeOffset now)
    {
        var rowKey = RowKeyFor(matrix, priority, isLineStop);
        var row = matrix.Row(rowKey);
        var elapsed = (now - createdAt).TotalMinutes;
        var steps = new List<EscalationLadderStep>();
        for (var i = 0; i < matrix.Levels.Count; i++)
        {
            var level = matrix.Levels[i];
            var cell = row?.Cells.FirstOrDefault(c => c.LevelId == level.Id)
                       ?? new EscalationCellDefinition { LevelId = level.Id, Enabled = false };
            var enabled = row?.Enabled == true && cell.Enabled;
            steps.Add(new EscalationLadderStep(i + 1, level.Id, level.Name, enabled, cell.ThresholdMinutes,
                createdAt.AddMinutes(cell.ThresholdMinutes), enabled && elapsed >= cell.ThresholdMinutes, cell));
        }
        var due = steps.Where(s => s.Due).Select(s => s.Level).DefaultIfEmpty(0).Max();
        return new EscalationLadder(rowKey, row?.Enabled == true, due, steps);
    }

    /// <summary>
    /// The level a manual escalation lands on when the caller named none: the next level above the current one
    /// (capped at the top), or for the legacy target keywords the first level escalating to that kind of target.
    /// </summary>
    public static int DefaultManualLevel(EscalationMatrixDefinition matrix, string rowKey, int currentLevel, string? legacyTarget)
    {
        var count = Math.Max(1, matrix.Levels.Count);
        var row = matrix.Row(rowKey);
        if (row != null && !string.IsNullOrWhiteSpace(legacyTarget))
        {
            var keyword = legacyTarget.Trim();
            int? match = null;
            if (keyword.Equals("DedicatedEngineer", StringComparison.OrdinalIgnoreCase))
            {
                match = FirstLevel(matrix, row, c => c.Target.Kind == EscalationTargetKinds.DedicatedEngineer);
            }
            else if (keyword.Equals("Management", StringComparison.OrdinalIgnoreCase))
            {
                match = FirstLevel(matrix, row, c => c.Target.Kind == EscalationTargetKinds.Role && ManagementRoles.Contains(c.Target.Value ?? string.Empty));
            }
            if (match is { } level) return level;
        }
        return Math.Min(count, Math.Max(1, currentLevel + 1));
    }

    private static readonly HashSet<string> ManagementRoles = new(StringComparer.OrdinalIgnoreCase)
    {
        HeimdallRoles.Manager, HeimdallRoles.PlantDirector, HeimdallRoles.PlantEngineeringManager, HeimdallRoles.SeniorEngineeringManager
    };

    private static int? FirstLevel(EscalationMatrixDefinition matrix, EscalationRowDefinition row, Func<EscalationCellDefinition, bool> predicate)
    {
        for (var i = 0; i < matrix.Levels.Count; i++)
        {
            var cell = row.Cells.FirstOrDefault(c => c.LevelId == matrix.Levels[i].Id);
            if (cell != null && predicate(cell)) return i + 1;
        }
        return null;
    }
}

/// <summary>A validation finding; <see cref="Path"/> points at the offending part (levels[1].name, rows.High.cells.l2.thresholdMinutes).</summary>
public sealed record EscalationMatrixIssue(string Path, string Message, string? RowKey = null, string? LevelId = null);

public sealed record EscalationMatrixValidation(IReadOnlyList<EscalationMatrixIssue> Errors, IReadOnlyList<EscalationMatrixIssue> Warnings)
{
    public bool IsValid => Errors.Count == 0;
}

/// <summary>
/// Structural rules of a matrix (the web editor mirrors them in <c>app/utils/escalationMatrix.ts</c>): 1-5 levels with
/// unique ids and names; the five known rows, each with one cell per level; enabled cells need a threshold between
/// 0 and 30 days that strictly increases along the row, a known target kind with a value where the kind needs one
/// (roles must exist), and a handover mode. References to groups and users are checked against the database by the
/// service on save.
/// </summary>
public static partial class EscalationMatrixValidator
{
    [GeneratedRegex("^[A-Za-z0-9_-]+$")]
    private static partial Regex LevelIdPattern();

    public static EscalationMatrixValidation Validate(EscalationMatrixDefinition? matrix)
    {
        var errors = new List<EscalationMatrixIssue>();
        var warnings = new List<EscalationMatrixIssue>();
        if (matrix == null)
        {
            errors.Add(new("matrix", "The matrix is missing or not readable."));
            return new(errors, warnings);
        }

        if (matrix.Levels.Count < EscalationMatrixRules.MinLevels) errors.Add(new("levels", "Define at least one level."));
        if (matrix.Levels.Count > EscalationMatrixRules.MaxLevels) errors.Add(new("levels", $"At most {EscalationMatrixRules.MaxLevels} levels are allowed."));

        var ids = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < matrix.Levels.Count; i++)
        {
            var level = matrix.Levels[i];
            var path = $"levels[{i}]";
            if (string.IsNullOrWhiteSpace(level.Id) || level.Id.Length > EscalationMatrixRules.MaxLevelIdLength || !LevelIdPattern().IsMatch(level.Id))
                errors.Add(new($"{path}.id", $"L{i + 1} needs an id of letters, digits, '-' or '_' (at most {EscalationMatrixRules.MaxLevelIdLength}).", LevelId: level.Id));
            else if (!ids.Add(level.Id))
                errors.Add(new($"{path}.id", $"L{i + 1} repeats the id '{level.Id}'.", LevelId: level.Id));

            var name = level.Name?.Trim() ?? string.Empty;
            if (name.Length == 0) errors.Add(new($"{path}.name", $"L{i + 1} needs a name.", LevelId: level.Id));
            else if (name.Length > EscalationMatrixRules.MaxLevelNameLength) errors.Add(new($"{path}.name", $"L{i + 1}: the name is longer than {EscalationMatrixRules.MaxLevelNameLength} characters.", LevelId: level.Id));
            else if (!names.Add(name)) errors.Add(new($"{path}.name", $"L{i + 1}: another level is already called '{name}'.", LevelId: level.Id));
        }

        var seenRows = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in matrix.Rows)
        {
            var rowPath = $"rows.{row.Key}";
            if (!EscalationRowKeys.All.Contains(row.Key, StringComparer.Ordinal))
            {
                errors.Add(new(rowPath, $"Unknown row '{row.Key}'; rows are {string.Join(", ", EscalationRowKeys.All)}.", row.Key));
                continue;
            }
            if (!seenRows.Add(row.Key))
            {
                errors.Add(new(rowPath, $"The row '{EscalationRowKeys.Label(row.Key)}' appears twice.", row.Key));
                continue;
            }

            foreach (var cell in row.Cells.Where(c => !ids.Contains(c.LevelId)))
                errors.Add(new($"{rowPath}.cells.{cell.LevelId}", $"{EscalationRowKeys.Label(row.Key)}: a cell refers to the unknown level '{cell.LevelId}'.", row.Key, cell.LevelId));
            foreach (var group in row.Cells.GroupBy(c => c.LevelId).Where(g => g.Count() > 1))
                errors.Add(new($"{rowPath}.cells.{group.Key}", $"{EscalationRowKeys.Label(row.Key)}: level '{group.Key}' has more than one cell.", row.Key, group.Key));

            int? previous = null;
            string? previousName = null;
            var enabledCells = 0;
            for (var i = 0; i < matrix.Levels.Count; i++)
            {
                var level = matrix.Levels[i];
                var cell = row.Cells.FirstOrDefault(c => c.LevelId == level.Id);
                if (cell == null || !cell.Enabled) continue;
                enabledCells++;
                var cellPath = $"{rowPath}.cells.{level.Id}";
                var where = $"{EscalationRowKeys.Label(row.Key)} L{i + 1}";

                if (cell.ThresholdMinutes < 0 || cell.ThresholdMinutes > EscalationMatrixRules.MaxThresholdMinutes)
                    errors.Add(new($"{cellPath}.thresholdMinutes", $"{where}: the threshold must be between 0 minutes and 30 days.", row.Key, level.Id));
                else if (previous is { } before && cell.ThresholdMinutes <= before)
                    errors.Add(new($"{cellPath}.thresholdMinutes", $"{where}: {cell.ThresholdMinutes} min must be later than {previousName} ({before} min); thresholds increase along a row.", row.Key, level.Id));
                previous = Math.Max(previous ?? int.MinValue, cell.ThresholdMinutes);
                previousName = $"L{i + 1}";

                var target = cell.Target ?? new EscalationTargetDefinition();
                if (!EscalationTargetKinds.All.Contains(target.Kind, StringComparer.Ordinal))
                {
                    errors.Add(new($"{cellPath}.target.kind", $"{where}: unknown target kind '{target.Kind}'.", row.Key, level.Id));
                }
                else if (EscalationTargetKinds.NeedsValue(target.Kind))
                {
                    var value = target.Value?.Trim() ?? string.Empty;
                    if (value.Length == 0)
                        errors.Add(new($"{cellPath}.target.value", $"{where}: choose a {TargetNoun(target.Kind)}.", row.Key, level.Id));
                    else if (value.Length > EscalationMatrixRules.MaxTargetValueLength)
                        errors.Add(new($"{cellPath}.target.value", $"{where}: the target is longer than {EscalationMatrixRules.MaxTargetValueLength} characters.", row.Key, level.Id));
                    else if (target.Kind == EscalationTargetKinds.Role && !HeimdallRoles.All.Contains(value, StringComparer.Ordinal))
                        errors.Add(new($"{cellPath}.target.value", $"{where}: '{value}' is not a Heimdall role.", row.Key, level.Id));
                }

                if (!EscalationMatrixRules.HandoverModes.Contains(cell.Handover, StringComparer.Ordinal))
                    errors.Add(new($"{cellPath}.handover", $"{where}: handover must be Notification, HandOff or ParallelWork.", row.Key, level.Id));
            }

            if (row.Enabled && enabledCells == 0)
                warnings.Add(new(rowPath, $"{EscalationRowKeys.Label(row.Key)}: no level is enabled, so these tickets never escalate automatically.", row.Key));
        }

        foreach (var missing in EscalationRowKeys.All.Where(k => !seenRows.Contains(k)))
            errors.Add(new($"rows.{missing}", $"The row '{EscalationRowKeys.Label(missing)}' is missing.", missing));

        // A line stop escalating later than a critical ticket at the same level is almost always a mistake.
        var lineStop = matrix.Row(EscalationRowKeys.LineStop);
        var critical = matrix.Row(EscalationRowKeys.Critical);
        if (lineStop is { Enabled: true } && critical is { Enabled: true })
        {
            for (var i = 0; i < matrix.Levels.Count; i++)
            {
                var id = matrix.Levels[i].Id;
                var a = lineStop.Cells.FirstOrDefault(c => c.LevelId == id);
                var b = critical.Cells.FirstOrDefault(c => c.LevelId == id);
                if (a is { Enabled: true } && b is { Enabled: true } && a.ThresholdMinutes > b.ThresholdMinutes)
                    warnings.Add(new($"rows.{EscalationRowKeys.LineStop}.cells.{id}.thresholdMinutes",
                        $"Line stop L{i + 1} ({a.ThresholdMinutes} min) escalates later than Critical L{i + 1} ({b.ThresholdMinutes} min).", EscalationRowKeys.LineStop, id));
            }
        }

        for (var i = 0; i < matrix.Levels.Count; i++)
        {
            var id = matrix.Levels[i].Id;
            if (!matrix.Rows.Any(r => r.Enabled && r.Cells.Any(c => c.LevelId == id && c.Enabled)))
                warnings.Add(new($"levels[{i}]", $"L{i + 1} ({matrix.Levels[i].Name}) is not used by any row.", LevelId: id));
        }

        return new(errors, warnings);
    }

    private static string TargetNoun(string kind) => kind switch
    {
        EscalationTargetKinds.PersonnelGroup => "personnel group",
        EscalationTargetKinds.User => "user",
        EscalationTargetKinds.Role => "role",
        _ => "contact"
    };
}
