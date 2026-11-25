namespace Heimdall.Shared.Lua.Apis;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;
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

        // tasks.block(id, blocker_id): id waits for blocker_id; the task, or nil (unknown, self, other organization, duplicate, cycle).
        table["block"] = (Func<DynValue, DynValue, DynValue>)((idOrKey, blocker) =>
        {
            var key = Text(idOrKey);
            var blocking = Text(blocker);
            if (key == null || blocking == null) return DynValue.Nil;
            return Result(script, _board.AddBlockerAsync(key, blocking).GetAwaiter().GetResult());
        });

        // tasks.unblock(id, blocker_id): removes the dependency; the task, or nil when it did not exist.
        table["unblock"] = (Func<DynValue, DynValue, DynValue>)((idOrKey, blocker) =>
        {
            var key = Text(idOrKey);
            var blocking = Text(blocker);
            if (key == null || blocking == null) return DynValue.Nil;
            return Result(script, _board.RemoveBlockerAsync(key, blocking).GetAwaiter().GetResult());
        });

        // tasks.blockers(id): the tasks id waits for (Done ones included), or nil for an unknown task.
        table["blockers"] = (Func<DynValue, DynValue>)((idOrKey) =>
        {
            var key = Text(idOrKey);
            if (key == null) return DynValue.Nil;
            var blockers = _board.ListBlockersAsync(key).GetAwaiter().GetResult();
            return blockers == null ? DynValue.Nil : DynValue.NewTable(RefsToTable(script, blockers));
        });

        // tasks.comment(id, body): adds a comment (mentions resolved); the comment, or nil.
        table["comment"] = (Func<DynValue, DynValue, DynValue>)((idOrKey, body) =>
        {
            var key = Text(idOrKey);
            var text = Text(body);
            if (key == null || text == null) return DynValue.Nil;
            var comment = _board.AddCommentAsync(key, text).GetAwaiter().GetResult();
            return comment == null ? DynValue.Nil : DynValue.NewTable(CommentToTable(script, comment));
        });

        // tasks.comments(id): the comments, oldest first, or nil for an unknown task.
        table["comments"] = (Func<DynValue, DynValue>)((idOrKey) =>
        {
            var key = Text(idOrKey);
            if (key == null) return DynValue.Nil;
            var comments = _board.ListCommentsAsync(key).GetAwaiter().GetResult();
            if (comments == null) return DynValue.Nil;
            var result = new Table(script);
            int idx = 1;
            foreach (var comment in comments) result[idx++] = CommentToTable(script, comment);
            return DynValue.NewTable(result);
        });

        // tasks.mention(kind, id[, label]): the token "@[label](kind:id)" for a description or comment. Without a label the
        // target's name is looked up (nil when the kind is unknown or the target unknown / invisible).
        table["mention"] = (Func<DynValue, DynValue, DynValue, DynValue>)((kind, id, label) =>
        {
            var canonical = TaskMentionKinds.Normalize(Text(kind));
            var target = canonical == null ? null : TaskMentions.NormalizeId(canonical, Text(id));
            if (canonical == null || target == null) return DynValue.Nil;
            var name = Text(label) ?? _board.ResolveMentionAsync(canonical, target).GetAwaiter().GetResult();
            var token = name == null ? null : TaskMentions.Token(canonical, target, name);
            return token == null ? DynValue.Nil : DynValue.NewString(token);
        });

        // tasks.overview({ scope = 'mine' | 'team' | 'organization', group_by = 'assignee' | 'personnel_group' | 'status',
        //                  due_soon_days, open_tasks }): counts per group and the open tasks; nil for unknown values, or
        // mine / team in a run without a run-as user.
        table["overview"] = (Func<Table, DynValue>)((opts) =>
        {
            var request = new TaskBoardOverviewRequest();
            var scope = Text(opts?.Get("scope"));
            var groupBy = Text(opts?.Get("group_by"));
            if (scope != null && (request.Scope = TaskBoardOverviewScopes.Normalize(scope)) == null) return DynValue.Nil;
            if (groupBy != null && (request.GroupBy = TaskBoardOverviewGroupings.Normalize(groupBy)) == null) return DynValue.Nil;
            if (opts?.Get("due_soon_days") is { Type: DataType.Number } days) request.DueSoonDays = (int)Math.Clamp(days.Number, 1, TaskBoardOverviewBuilder.MaxDueSoonDays);
            if (opts?.Get("open_tasks") is { Type: DataType.Number } open) request.OpenTasksPerGroup = (int)Math.Clamp(open.Number, 0, TaskBoardOverviewBuilder.MaxOpenTasksPerGroup);
            var overview = _board.OverviewAsync(request).GetAwaiter().GetResult();
            return overview == null ? DynValue.Nil : DynValue.NewTable(OverviewToTable(script, overview));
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
        query.AssigneeUserId = Text(filter.Get("assignee_user_id"));
        var blocked = filter.Get("blocked");
        if (blocked.Type == DataType.Boolean) query.Blocked = blocked.Boolean;
        if (Text(filter.Get("mentions")) is { } mention)
        {
            if (TaskMentions.ParseFilter(mention) is not { } target) return null;
            (query.MentionKind, query.MentionTargetId) = target;
        }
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
        tbl["assignee_user_id"] = t.AssigneeUserId == null ? DynValue.Nil : DynValue.NewString(t.AssigneeUserId);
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
        var relations = view.View;
        tbl["blocked_by"] = RefsToTable(script, relations.BlockedBy);
        tbl["blocks"] = RefsToTable(script, relations.Blocks);
        tbl["is_blocked"] = relations.IsBlocked;
        tbl["mentions"] = MentionsToTable(script, relations.Mentions);
        tbl["comment_count"] = relations.CommentCount;
        return tbl;
    }

    /// <summary>Task references (blockers, blocked tasks): id, key, title, status, assignee, is_done.</summary>
    private static Table RefsToTable(Script script, IEnumerable<TaskBoardTaskRef> refs)
    {
        var result = new Table(script);
        int idx = 1;
        foreach (var r in refs)
        {
            var row = new Table(script);
            row["id"] = r.Id.ToString();
            row["key"] = r.Key ?? string.Empty;
            row["title"] = r.Title;
            row["status"] = r.Status;
            row["assignee"] = r.Assignee == null ? DynValue.Nil : DynValue.NewString(r.Assignee);
            row["is_done"] = !r.IsOpen;
            result[idx++] = row;
        }
        return result;
    }

    /// <summary>Resolved mentions: kind, id, label, url (nil when the backend has none).</summary>
    private static Table MentionsToTable(Script script, IEnumerable<TaskMentionRef> mentions)
    {
        var result = new Table(script);
        int idx = 1;
        foreach (var m in mentions)
        {
            var row = new Table(script);
            row["kind"] = m.Kind;
            row["id"] = m.Id;
            row["label"] = m.Label;
            row["url"] = m.Url == null ? DynValue.Nil : DynValue.NewString(m.Url);
            result[idx++] = row;
        }
        return result;
    }

    private static Table CommentToTable(Script script, LuaTaskComment view)
    {
        var c = view.Comment;
        var tbl = new Table(script);
        tbl["id"] = c.Id.ToString();
        tbl["task_id"] = c.TaskId.ToString();
        tbl["author"] = c.AuthorName ?? string.Empty;
        tbl["author_user_id"] = c.AuthorUserId == null ? DynValue.Nil : DynValue.NewString(c.AuthorUserId);
        tbl["body"] = c.Body;
        tbl["created_at"] = c.CreatedAt.ToString("o");
        tbl["edited_at"] = Date(c.EditedAt);
        tbl["mentions"] = MentionsToTable(script, view.Mentions);
        return tbl;
    }

    private static Table CountsToTable(Script script, TaskBoardOverviewCounts c)
    {
        var tbl = new Table(script);
        tbl["total"] = c.Total;
        tbl["to_do"] = c.ToDo;
        tbl["in_progress"] = c.InProgress;
        tbl["done"] = c.Done;
        tbl["open"] = c.Open;
        tbl["overdue"] = c.Overdue;
        tbl["due_soon"] = c.DueSoon;
        tbl["blocked"] = c.Blocked;
        tbl["unassigned"] = c.Unassigned;
        return tbl;
    }

    private static Table OverviewToTable(Script script, TaskBoardOverview overview)
    {
        var tbl = new Table(script);
        tbl["scope"] = overview.Scope;
        tbl["group_by"] = overview.GroupBy;
        tbl["generated_at"] = overview.GeneratedAt.ToString("o");
        tbl["due_soon_days"] = overview.DueSoonDays;
        tbl["truncated"] = overview.Truncated;
        tbl["totals"] = CountsToTable(script, overview.Totals);
        var people = new Table(script);
        int p = 1;
        foreach (var person in overview.People)
        {
            var row = new Table(script);
            row["user_id"] = person.UserId;
            row["name"] = person.Name;
            people[p++] = row;
        }
        tbl["people"] = people;
        var groups = new Table(script);
        int g = 1;
        foreach (var group in overview.Groups)
        {
            var row = new Table(script);
            row["key"] = group.Key == null ? DynValue.Nil : DynValue.NewString(group.Key);
            row["label"] = group.Label;
            row["counts"] = CountsToTable(script, group.Counts);
            row["open_tasks_truncated"] = group.OpenTasksTruncated;
            var open = new Table(script);
            int o = 1;
            foreach (var t in group.OpenTasks)
            {
                var task = new Table(script);
                task["id"] = t.Id.ToString();
                task["key"] = t.Key ?? string.Empty;
                task["title"] = t.Title;
                task["status"] = t.Status;
                task["priority"] = t.Priority;
                task["severity"] = t.Severity;
                task["assignee"] = t.Assignee == null ? DynValue.Nil : DynValue.NewString(t.Assignee);
                task["assignee_user_id"] = t.AssigneeUserId == null ? DynValue.Nil : DynValue.NewString(t.AssigneeUserId);
                task["due_at"] = Date(t.DueAt);
                task["is_overdue"] = t.IsOverdue;
                task["is_due_soon"] = t.IsDueSoon;
                task["is_blocked"] = t.IsBlocked;
                open[o++] = task;
            }
            row["open_tasks"] = open;
            groups[g++] = row;
        }
        tbl["groups"] = groups;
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
