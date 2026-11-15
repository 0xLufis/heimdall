namespace App.Shared.Lua.Apis;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using App.Shared.Data;
using App.Shared.Entities;
using App.Shared.Lua.Bridge;
using MoonSharp.Interpreter;

/// <summary>
/// Lua API exposed under the global 'tasks' table: the built-in task board (list / read / create / edit / move /
/// assign) and the links between maintenance tickets and tasks (board tasks, Jira issues, generic tracker issues).
/// </summary>
/// <remarks>
/// Like <see cref="TicketsLuaApi"/>, provider calls are awaited synchronously (scripts run on a thread-pool thread
/// without a synchronization context). Unknown ids, unknown filter values and refused writes answer nil (or an empty
/// list) instead of raising, so a script can branch on the result. Option tables use snake_case keys.
/// </remarks>
public class TasksLuaApi
{
    private readonly ILuaTaskBoard _board;

    public TasksLuaApi(ILuaTaskBoard board)
    {
        _board = board;
    }

    public void Register(Script script)
    {
        var table = new Table(script);

        // tasks.list({ status, assignee, priority, severity, ticket_id, linked, text, sort, desc, limit })
        table["list"] = (Func<Table, DynValue>)((filter) =>
        {
            var result = new Table(script);
            var query = ToFilter(filter);
            if (query == null) return DynValue.NewTable(result);
            var ticketRef = Text(filter?.Get("ticket_id"));
            if (ticketRef != null && !Guid.TryParse(ticketRef, out _))
            {
                // A ticket number: the ticket's id comes from its links (no links, no tasks).
                var links = _board.ListTaskLinksAsync(ticketRef).GetAwaiter().GetResult();
                if (links == null || links.Count == 0) return DynValue.NewTable(result);
                query.TicketId = links[0].MaintenanceTicketId;
            }
            int idx = 1;
            foreach (var task in _board.ListTasksAsync(query).GetAwaiter().GetResult())
            {
                result[idx++] = TaskToTable(script, task);
            }
            return DynValue.NewTable(result);
        });

        table["get"] = (Func<DynValue, DynValue>)((idOrKey) =>
        {
            var key = Text(idOrKey);
            if (key == null) return DynValue.Nil;
            return Result(script, _board.GetTaskAsync(key).GetAwaiter().GetResult());
        });

        // tasks.create({ title, description, priority, severity, assignee, due_at, status, ticket_id, blocks_closure })
        table["create"] = (Func<Table, DynValue>)((opts) =>
        {
            if (opts == null) return DynValue.Nil;
            var title = Text(opts.Get("title"));
            if (title == null) return DynValue.Nil;
            var due = opts.Get("due_at");
            DateTimeOffset? dueAt = null;
            if (!due.IsNil())
            {
                dueAt = ParseDate(due);
                if (dueAt == null) return DynValue.Nil;
            }
            var draft = new TaskBoardDraft
            {
                Title = title,
                Description = Text(opts.Get("description")),
                Priority = Text(opts.Get("priority")),
                Severity = Text(opts.Get("severity")),
                Assignee = Text(opts.Get("assignee")),
                Status = Text(opts.Get("status")),
                DueAt = dueAt,
                TicketId = Text(opts.Get("ticket_id")),
                BlocksClosure = opts.Get("blocks_closure").Type != DataType.Boolean || opts.Get("blocks_closure").Boolean
            };
            return Result(script, _board.CreateTaskAsync(draft).GetAwaiter().GetResult());
        });

        // tasks.update(id, { title, description, priority, severity, assignee, due_at, status })
        table["update"] = (Func<DynValue, Table, DynValue>)((idOrKey, fields) =>
        {
            var key = Text(idOrKey);
            if (key == null || fields == null) return DynValue.Nil;
            var changes = new TaskBoardChanges
            {
                Title = RawText(fields.Get("title")),
                Description = RawText(fields.Get("description")),
                Priority = RawText(fields.Get("priority")),
                Severity = RawText(fields.Get("severity")),
                Status = RawText(fields.Get("status"))
            };
            var assignee = fields.Get("assignee");
            // assignee = false (or "") removes the assignee.
            if (assignee.Type == DataType.Boolean && !assignee.Boolean) changes.Assignee = string.Empty;
            else if (!assignee.IsNil()) changes.Assignee = RawText(assignee) ?? string.Empty;
            var due = fields.Get("due_at");
            if ((due.Type == DataType.Boolean && !due.Boolean) || (due.Type == DataType.String && string.IsNullOrWhiteSpace(due.String)))
            {
                changes.ClearDueAt = true;
            }
            else if (!due.IsNil())
            {
                changes.DueAt = ParseDate(due);
                if (changes.DueAt == null) return DynValue.Nil;
            }
            return Result(script, _board.UpdateTaskAsync(key, changes).GetAwaiter().GetResult());
        });

        table["move"] = (Func<DynValue, string, DynValue>)((idOrKey, status) =>
        {
            var key = Text(idOrKey);
            if (key == null || string.IsNullOrWhiteSpace(status)) return DynValue.Nil;
            return Result(script, _board.MoveTaskAsync(key, status).GetAwaiter().GetResult());
        });

        // tasks.assign(id, assignee); nil or "" unassigns.
        table["assign"] = (Func<DynValue, DynValue, DynValue>)((idOrKey, assignee) =>
        {
            var key = Text(idOrKey);
            if (key == null) return DynValue.Nil;
            var changes = new TaskBoardChanges { Assignee = Text(assignee) ?? string.Empty };
            return Result(script, _board.UpdateTaskAsync(key, changes).GetAwaiter().GetResult());
        });

        table["links"] = (Func<DynValue, DynValue>)((ticketId) =>
        {
            var ticket = Text(ticketId);
            if (ticket == null) return DynValue.Nil;
            var links = _board.ListTaskLinksAsync(ticket).GetAwaiter().GetResult();
            if (links == null) return DynValue.Nil;
            var result = new Table(script);
            int idx = 1;
            foreach (var link in links) result[idx++] = LinkToTable(script, link);
            return DynValue.NewTable(result);
        });

        // tasks.link(ticket_id, task_id_or_key, { blocks_closure = true })
        table["link"] = (Func<DynValue, DynValue, Table, DynValue>)((ticketId, taskIdOrKey, opts) =>
        {
            var ticket = Text(ticketId);
            var task = Text(taskIdOrKey);
            if (ticket == null || task == null) return DynValue.Nil;
            var blocks = opts?.Get("blocks_closure");
            bool blocksClosure = blocks == null || blocks.Type != DataType.Boolean || blocks.Boolean;
            var link = _board.LinkTaskAsync(ticket, task, blocksClosure).GetAwaiter().GetResult();
            return link == null ? DynValue.Nil : DynValue.NewTable(LinkToTable(script, link));
        });

        script.Globals["tasks"] = table;
    }

    /// <summary>The filter of <c>tasks.list</c>, or null when a value is not on its scale (the listing is then empty).</summary>
    private static TaskBoardFilter? ToFilter(Table? filter)
    {
        var query = new TaskBoardFilter();
        if (filter == null) return query;
        var status = Text(filter.Get("status"));
        var priority = Text(filter.Get("priority"));
        var severity = Text(filter.Get("severity"));
        var sort = Text(filter.Get("sort"));
        if (status != null && (query.Status = TaskBoardStatuses.Normalize(status)) == null) return null;
        if (priority != null && (query.Priority = TaskBoardPriorities.Normalize(priority)) == null) return null;
        if (severity != null && (query.Severity = TaskBoardSeverities.Normalize(severity)) == null) return null;
        if (sort != null && (query.Sort = TaskBoardSort.Normalize(sort)) == null) return null;
        query.Assignee = Text(filter.Get("assignee"));
        query.Text = Text(filter.Get("text"));
        var desc = filter.Get("desc");
        if (desc.Type == DataType.Boolean) query.Descending = desc.Boolean;
        var linked = filter.Get("linked");
        if (linked.Type == DataType.Boolean) query.Linked = linked.Boolean;
        var limit = filter.Get("limit");
        if (limit.Type == DataType.Number) query.Limit = (int)Math.Clamp(limit.Number, 1, TaskBoardQueries.MaxResults);
        if (Text(filter.Get("ticket_id")) is { } ticket && Guid.TryParse(ticket, out var ticketId)) query.TicketId = ticketId;
        return query;
    }

    /// <summary>A non-empty trimmed string (numbers as text), else null.</summary>
    private static string? Text(DynValue? value)
    {
        if (value == null) return null;
        var text = value.Type switch
        {
            DataType.String => value.String,
            DataType.Number => value.Number.ToString(CultureInfo.InvariantCulture),
            _ => null
        };
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }

    /// <summary>A string as given (empty allowed: an edit that clears the field), null for nil / other types.</summary>
    private static string? RawText(DynValue value) => value.Type switch
    {
        DataType.String => value.String,
        DataType.Number => value.Number.ToString(CultureInfo.InvariantCulture),
        _ => null
    };

    /// <summary>An ISO 8601 date / date-time (UTC unless an offset is given) or Unix seconds.</summary>
    private static DateTimeOffset? ParseDate(DynValue value)
    {
        if (value.Type == DataType.Number)
        {
            try { return DateTimeOffset.FromUnixTimeSeconds((long)value.Number); }
            catch (ArgumentOutOfRangeException) { return null; }
        }
        if (value.Type == DataType.String
            && DateTimeOffset.TryParse(value.String, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var parsed))
        {
            return parsed;
        }
        return null;
    }

    private static DynValue Result(Script script, LuaTask? task) => task == null ? DynValue.Nil : DynValue.NewTable(TaskToTable(script, task));

    private static DynValue Date(DateTimeOffset? value) => value.HasValue ? DynValue.NewString(value.Value.ToString("o")) : DynValue.Nil;

    private static Table TaskToTable(Script script, LuaTask view)
    {
        var t = view.Task;
        var tbl = new Table(script);
        tbl["id"] = t.Id.ToString();
        tbl["key"] = t.TaskKey ?? string.Empty;
        tbl["title"] = t.Title;
        tbl["description"] = t.Description ?? string.Empty;
        tbl["status"] = t.Status;
        tbl["priority"] = t.Priority;
        tbl["priority_rank"] = TaskBoardPriorities.Rank(t.Priority);
        tbl["severity"] = t.Severity;
        tbl["severity_rank"] = TaskBoardSeverities.Rank(t.Severity);
        tbl["assignee"] = t.Assignee == null ? DynValue.Nil : DynValue.NewString(t.Assignee);
        tbl["due_at"] = Date(t.DueAt);
        tbl["is_overdue"] = t.DueAt.HasValue && t.Status != TaskBoardStatuses.Done && t.DueAt.Value < DateTimeOffset.UtcNow;
        tbl["sort_order"] = t.SortOrder;
        tbl["created_by"] = t.CreatedBy ?? string.Empty;
        tbl["created_at"] = t.CreatedAt.ToString("o");
        tbl["updated_at"] = t.UpdatedAt.ToString("o");
        tbl["completed_at"] = Date(t.CompletedAt);
        tbl["url"] = $"/dashboard/tasks?task={Uri.EscapeDataString(t.TaskKey ?? t.Id.ToString())}";
        var tickets = new Table(script);
        int idx = 1;
        foreach (var r in view.Tickets)
        {
            var ticket = new Table(script);
            ticket["id"] = r.TicketId.ToString();
            ticket["number"] = r.TicketNumber ?? string.Empty;
            ticket["title"] = r.Title;
            ticket["status"] = r.Status;
            ticket["blocks_closure"] = r.BlocksClosure;
            tickets[idx++] = ticket;
        }
        tbl["tickets"] = tickets;
        return tbl;
    }

    private static Table LinkToTable(Script script, TicketTaskLink l)
    {
        var tbl = new Table(script);
        tbl["id"] = l.Id.ToString();
        tbl["ticket_id"] = l.MaintenanceTicketId.ToString();
        tbl["provider"] = l.Provider;
        tbl["key"] = l.ExternalKey;
        tbl["external_id"] = l.ExternalId ?? string.Empty;
        tbl["title"] = l.Title ?? string.Empty;
        tbl["status"] = l.Status ?? string.Empty;
        tbl["status_category"] = l.StatusCategory;
        tbl["is_done"] = l.StatusCategory == TaskStatusCategories.Done;
        tbl["assignee"] = l.Assignee == null ? DynValue.Nil : DynValue.NewString(l.Assignee);
        tbl["url"] = l.Url ?? string.Empty;
        tbl["blocks_closure"] = l.BlocksClosure;
        tbl["last_synced_at"] = Date(l.LastSyncedAt);
        tbl["last_sync_error"] = l.LastSyncError == null ? DynValue.Nil : DynValue.NewString(l.LastSyncError);
        return tbl;
    }
}
