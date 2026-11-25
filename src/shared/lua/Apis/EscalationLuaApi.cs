namespace Heimdall.Shared.Lua.Apis;

using System;
using System.Linq;
using Heimdall.Shared.Escalations;
using Heimdall.Shared.Lua.Bridge;
using MoonSharp.Interpreter;

/// <summary>
/// Read-only escalation access: the global <c>escalation</c> table (<c>escalation.matrix()</c>). A ticket's
/// escalation is <c>tickets.escalation(id)</c> (<see cref="TicketsLuaApi"/>, shaped by <see cref="StateToTable"/>);
/// escalating stays <c>tickets.escalate</c>.
/// </summary>
public sealed class EscalationLuaApi
{
    private readonly ILuaPlantDataProvider _provider;

    public EscalationLuaApi(ILuaPlantDataProvider provider)
    {
        _provider = provider;
    }

    public void Register(Script script)
    {
        var table = new Table(script);
        table["matrix"] = (Func<DynValue>)(() =>
        {
            var snapshot = _provider.GetEscalationMatrixAsync().GetAwaiter().GetResult();
            return DynValue.NewTable(MatrixToTable(script, snapshot));
        });
        script.Globals["escalation"] = table;
    }

    private static DynValue Optional(string? value) => value == null ? DynValue.Nil : DynValue.NewString(value);
    private static DynValue Optional(DateTimeOffset? value) => value is { } v ? DynValue.NewString(v.ToString("o")) : DynValue.Nil;
    private static DynValue Optional(int? value) => value is { } v ? DynValue.NewNumber(v) : DynValue.Nil;

    internal static Table MatrixToTable(Script script, EscalationMatrixSnapshot snapshot)
    {
        var matrix = snapshot.Definition;
        var t = new Table(script);
        t["version"] = snapshot.Version;
        t["inherited"] = snapshot.Inherited;
        t["suspend_while_pending"] = matrix.SuspendWhilePending;
        var levels = new Table(script);
        for (var i = 0; i < matrix.Levels.Count; i++)
        {
            var level = new Table(script);
            level["level"] = i + 1;
            level["id"] = matrix.Levels[i].Id;
            level["name"] = matrix.Levels[i].Name;
            level["description"] = Optional(matrix.Levels[i].Description);
            levels[i + 1] = level;
        }
        t["levels"] = levels;
        var rows = new Table(script);
        foreach (var row in matrix.Rows)
        {
            var r = new Table(script);
            r["key"] = row.Key;
            r["enabled"] = row.Enabled;
            var cells = new Table(script);
            for (var i = 0; i < matrix.Levels.Count; i++)
            {
                var cell = row.Cells.FirstOrDefault(c => c.LevelId == matrix.Levels[i].Id);
                if (cell == null) continue;
                var c = new Table(script);
                c["level"] = i + 1;
                c["enabled"] = cell.Enabled;
                c["threshold_minutes"] = cell.ThresholdMinutes;
                c["target_kind"] = cell.Target?.Kind ?? string.Empty;
                c["target_value"] = Optional(cell.Target?.Value);
                c["target_label"] = TicketEscalationState.TargetLabelOf(cell.Target);
                c["handover"] = cell.Handover;
                cells[i + 1] = c;
            }
            r["cells"] = cells;
            rows[row.Key] = r;
        }
        t["rows"] = rows;
        return t;
    }

    internal static Table StateToTable(Script script, TicketEscalationState state)
    {
        var t = new Table(script);
        t["ticket_id"] = state.TicketId.ToString();
        t["is_escalated"] = state.IsEscalated;
        t["level"] = state.Level;
        t["level_name"] = Optional(state.LevelName);
        t["level_reached_at"] = Optional(state.LevelReachedAt);
        t["target"] = Optional(state.Target);
        t["handover"] = state.Handover;
        t["source"] = Optional(state.Source);
        t["row"] = state.RowKey;
        t["resolved"] = state.Resolved;
        t["suspended"] = state.Suspended;
        t["matrix_version"] = state.MatrixVersion;

        if (state.NextLevel is { } next)
        {
            var n = new Table(script);
            n["level"] = next;
            n["name"] = Optional(state.NextLevelName);
            n["due_at"] = Optional(state.NextDueAt);
            n["target"] = Optional(state.NextTarget);
            n["minutes_until_due"] = state.NextDueAt is { } due ? Math.Round((due - DateTimeOffset.UtcNow).TotalMinutes, 1) : 0;
            t["next"] = n;
        }
        else
        {
            t["next"] = DynValue.Nil;
        }

        var ladder = new Table(script);
        var i = 1;
        foreach (var step in state.Ladder)
        {
            var s = new Table(script);
            s["level"] = step.Level;
            s["name"] = step.Name;
            s["enabled"] = step.Enabled;
            s["threshold_minutes"] = step.ThresholdMinutes;
            s["due_at"] = step.DueAt.ToString("o");
            s["reached"] = step.Reached;
            s["reached_at"] = Optional(step.ReachedAt);
            s["current"] = step.Current;
            s["target"] = step.TargetLabel;
            s["handover"] = step.Handover;
            ladder[i++] = s;
        }
        t["ladder"] = ladder;

        var history = new Table(script);
        i = 1;
        foreach (var e in state.History)
        {
            var h = new Table(script);
            h["action"] = e.Action;
            h["source"] = e.Source;
            h["level"] = e.Level;
            h["level_name"] = Optional(e.LevelName);
            h["target"] = Optional(e.TargetLabel);
            h["handover"] = e.Handover;
            h["reason"] = Optional(e.Reason);
            h["actor"] = Optional(e.Actor);
            h["threshold_minutes"] = Optional(e.ThresholdMinutes);
            h["at"] = e.OccurredAt.ToString("o");
            history[i++] = h;
        }
        t["history"] = history;
        return t;
    }
}
