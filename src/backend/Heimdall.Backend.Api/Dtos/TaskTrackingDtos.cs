using Heimdall.Contracts.Errors;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Lua.Bridge;

namespace Heimdall.Backend.Api.Dtos;

/// <summary>409 answer of a close that the closure gate refused: the message plus the open blocking tasks.</summary>
public sealed class TicketClosureBlockedError : ApiError
{
    public Guid TicketId { get; set; }
    public IReadOnlyList<OpenBlockingTask> OpenTasks { get; set; } = Array.Empty<OpenBlockingTask>();

    public static TicketClosureBlockedError From(TicketClosureBlockedException ex) => new()
    {
        Code = ErrorCode.TicketClosureBlocked,
        Message = ex.Message,
        TicketId = ex.TicketId,
        OpenTasks = ex.OpenTasks
    };
}

/// <summary>A ticket's link to a task as the API returns it.</summary>
public sealed record TicketTaskLinkDto(
    Guid Id,
    Guid TicketId,
    string Provider,
    Guid? ConnectionId,
    string? ConnectionName,
    string ExternalKey,
    string? ExternalId,
    string? Url,
    string? Title,
    string? Status,
    string StatusCategory,
    string? Assignee,
    bool BlocksClosure,
    DateTimeOffset? LastSyncedAt,
    string? LastSyncError,
    string? CreatedBy,
    DateTimeOffset CreatedAt)
{
    public static TicketTaskLinkDto From(TicketTaskLink l, string? connectionName = null) => new(
        l.Id, l.MaintenanceTicketId, l.Provider, l.ConnectionId, connectionName ?? l.Connection?.Name, l.ExternalKey, l.ExternalId,
        l.Url, l.Title, l.Status, l.StatusCategory, l.Assignee, l.BlocksClosure, l.LastSyncedAt, l.LastSyncError, l.CreatedBy, l.CreatedAt);
}

/// <summary>The links of a ticket and whether the closure gate lets it close.</summary>
public sealed record TicketTaskLinksDto(
    Guid TicketId,
    string TicketStatus,
    bool CanClose,
    string? ClosureBlockedReason,
    IReadOnlyList<TicketTaskLinkDto> Links);

/// <summary>Link an existing task: a native task key (TASK-000012), a Jira key (PROJ-123) or an issue URL.</summary>
public sealed class AddTicketTaskLinkRequest
{
    /// <summary>heimdall, jira or generic; inferred from the connection when omitted.</summary>
    public string? Provider { get; set; }
    /// <summary>Connection of an external tracker (required for jira / generic).</summary>
    public Guid? ConnectionId { get; set; }
    /// <summary>Key, id or URL of the task.</summary>
    public string KeyOrUrl { get; set; } = string.Empty;
    public bool BlocksClosure { get; set; } = true;
}

/// <summary>Create a task (native, or a Jira issue) from the ticket and link it.</summary>
public sealed class CreateLinkedTaskRequest
{
    public string? Provider { get; set; }
    public Guid? ConnectionId { get; set; }
    /// <summary>Defaults to the ticket number and title.</summary>
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Assignee { get; set; }
    public DateTimeOffset? DueAt { get; set; }
    /// <summary>Board task priority; default: the ticket's priority (Medium when it is not on the scale).</summary>
    public string? Priority { get; set; }
    /// <summary>Board task severity; default: Critical for a line-stop ticket, else Moderate.</summary>
    public string? Severity { get; set; }
    /// <summary>Jira project key (else the connection's default).</summary>
    public string? ProjectKey { get; set; }
    /// <summary>Jira issue type (else the connection's default, else Task).</summary>
    public string? IssueType { get; set; }
    public bool BlocksClosure { get; set; } = true;
}

/// <summary>Change a link (only whether it blocks closure).</summary>
public sealed class UpdateTicketTaskLinkRequest
{
    public bool? BlocksClosure { get; set; }
}

/// <summary>Platform-administrator close despite open blocking tasks.</summary>
public sealed class ForceCloseTicketRequest
{
    /// <summary>Required audit reason (recorded in the change history and a comment).</summary>
    public string Reason { get; set; } = string.Empty;
}

/// <summary>A native board task.</summary>
/// <param name="AssigneeUserId">The assignee as a user (<c>auth.user.id</c>); null for a free-text assignee.</param>
/// <param name="BlockedBy">Tasks that have to be Done before this one can be (Done blockers included).</param>
/// <param name="Blocks">Tasks waiting for this one.</param>
/// <param name="IsBlocked">A blocker is not Done: moving the task to Done is refused (409 <c>TaskBlocked</c>).</param>
/// <param name="Mentions">Resolved mentions of the description.</param>
/// <param name="UnresolvedMentions">Mention tokens of the description that stay plain text (unknown kind, unknown or invisible target).</param>
/// <param name="CommentCount">Number of comments.</param>
public sealed record TaskBoardTaskDto(
    Guid Id,
    string? TaskKey,
    string Title,
    string? Description,
    string Status,
    string Priority,
    string Severity,
    string? Assignee,
    DateTimeOffset? DueAt,
    double SortOrder,
    string? OrganizationId,
    string? CreatedBy,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? CompletedAt,
    IReadOnlyList<LinkedTicketRefDto> LinkedTickets,
    string? AssigneeUserId,
    IReadOnlyList<TaskBoardTaskRefDto> BlockedBy,
    IReadOnlyList<TaskBoardTaskRefDto> Blocks,
    bool IsBlocked,
    IReadOnlyList<TaskMentionDto> Mentions,
    IReadOnlyList<TaskUnresolvedMentionDto> UnresolvedMentions,
    int CommentCount)
{
    public static TaskBoardTaskDto From(TaskBoardTask t, IReadOnlyList<LuaTaskTicketRef>? tickets = null, TaskBoardRelations? relations = null)
    {
        var view = relations ?? TaskBoardRelations.Empty;
        return new(
            t.Id, t.TaskKey, t.Title, t.Description, t.Status, t.Priority, t.Severity, t.Assignee, t.DueAt, t.SortOrder, t.OrganizationId,
            t.CreatedBy, t.CreatedAt, t.UpdatedAt, t.CompletedAt,
            tickets?.Select(r => new LinkedTicketRefDto(r.TicketId, r.TicketNumber, r.Title, r.Status, r.BlocksClosure)).ToList()
            ?? (IReadOnlyList<LinkedTicketRefDto>)Array.Empty<LinkedTicketRefDto>(),
            t.AssigneeUserId,
            view.BlockedBy.Select(TaskBoardTaskRefDto.From).ToList(),
            view.Blocks.Select(TaskBoardTaskRefDto.From).ToList(),
            view.IsBlocked,
            view.Mentions.Select(TaskMentionDto.From).ToList(),
            TaskUnresolvedMentionDto.Of(t.Description, view.Mentions),
            view.CommentCount);
    }
}

/// <summary>A ticket a task is linked to.</summary>
public sealed record LinkedTicketRefDto(Guid TicketId, string? TicketNumber, string Title, string Status, bool BlocksClosure);

/// <summary>Another board task as a task refers to it (blocker, blocked task, open blocker of a refused move).</summary>
public sealed record TaskBoardTaskRefDto(Guid Id, string? Key, string Title, string Status, string? Assignee)
{
    public static TaskBoardTaskRefDto From(TaskBoardTaskRef r) => new(r.Id, r.Key, r.Title, r.Status, r.Assignee);
}

/// <summary>A resolved mention: kind, target id, the target's current name and a web path when the backend knows one (tasks).</summary>
public sealed record TaskMentionDto(string Kind, string Id, string Label, string? Url)
{
    public static TaskMentionDto From(TaskMentionRef m) => new(m.Kind, m.Id, m.Label, m.Url);
}

/// <summary>A mention token that stays plain text: the kind and id as written and the token's own label.</summary>
public sealed record TaskUnresolvedMentionDto(string Kind, string Id, string Label, string Token)
{
    /// <summary>The tokens of <paramref name="text"/> without a resolved mention.</summary>
    public static IReadOnlyList<TaskUnresolvedMentionDto> Of(string? text, IReadOnlyList<TaskMentionRef> resolved)
    {
        var tokens = TaskMentions.Parse(text);
        if (tokens.Count == 0) return Array.Empty<TaskUnresolvedMentionDto>();
        var known = new HashSet<(string, string)>(resolved.Select(m => (m.Kind, m.Id)));
        return tokens.Where(t => t.Kind == null || TaskMentions.NormalizeId(t.Kind, t.Id) is not { } id || !known.Contains((t.Kind, id)))
            .Select(t => new TaskUnresolvedMentionDto(t.Kind ?? t.RawKind, t.Id, t.Label, t.Token)).ToList();
    }
}

/// <summary>409 answer of a move to Done that open blockers refused: the message plus the open blockers.</summary>
public sealed class TaskBlockedError : ApiError
{
    public Guid TaskId { get; set; }
    public string? TaskKey { get; set; }
    public IReadOnlyList<TaskBoardTaskRefDto> OpenBlockers { get; set; } = Array.Empty<TaskBoardTaskRefDto>();

    public static TaskBlockedError From(Heimdall.Backend.Api.Services.TaskTracking.TaskBlockedException ex) => new()
    {
        Code = ErrorCode.TaskBlocked,
        Message = ex.Message,
        TaskId = ex.TaskId,
        TaskKey = ex.TaskKey,
        OpenBlockers = ex.OpenBlockers.Select(TaskBoardTaskRefDto.From).ToList()
    };
}

/// <summary>Make a task wait for another: <c>blocker</c> is the blocking task's id or key (<c>blockerId</c> is accepted as well).</summary>
public sealed class AddTaskBlockerRequest
{
    /// <summary>Id (GUID) or key (TASK-000012) of the task that has to be Done first.</summary>
    public string? Blocker { get; set; }
    /// <summary>Alternative to <see cref="Blocker"/>: the blocking task's id.</summary>
    public Guid? BlockerId { get; set; }
}

/// <summary>A task comment.</summary>
/// <param name="CanEdit">The caller may edit / delete it (its author, or a comment moderator).</param>
public sealed record TaskCommentDto(
    Guid Id,
    Guid TaskId,
    string? AuthorUserId,
    string? AuthorName,
    string Body,
    DateTimeOffset CreatedAt,
    DateTimeOffset? EditedAt,
    IReadOnlyList<TaskMentionDto> Mentions,
    IReadOnlyList<TaskUnresolvedMentionDto> UnresolvedMentions,
    bool CanEdit)
{
    public static TaskCommentDto From(LuaTaskComment c, bool canEdit) => new(
        c.Comment.Id, c.Comment.TaskId, c.Comment.AuthorUserId, c.Comment.AuthorName, c.Comment.Body, c.Comment.CreatedAt, c.Comment.EditedAt,
        c.Mentions.Select(TaskMentionDto.From).ToList(), TaskUnresolvedMentionDto.Of(c.Comment.Body, c.Mentions), canEdit);
}

/// <summary>Write or edit a task comment (mentions: <c>@[label](kind:id)</c>).</summary>
public sealed class UpsertTaskCommentRequest
{
    public string? Body { get; set; }
}

/// <summary>
/// SignalR <c>TaskBoardChanged</c>: which task changed and how (<see cref="TaskBoardChangeKinds"/>); other tasks whose
/// view changed with it (the other side of a dependency) are in <see cref="RelatedTaskIds"/>.
/// </summary>
public sealed record TaskBoardChangeDto(Guid TaskId, string? TaskKey, string Change, IReadOnlyList<Guid> RelatedTaskIds);

/// <summary>Values of <see cref="TaskBoardChangeDto.Change"/>.</summary>
public static class TaskBoardChangeKinds
{
    public const string Created = "created";
    /// <summary>Fields, column or position changed.</summary>
    public const string Updated = "updated";
    public const string Deleted = "deleted";
    public const string Blockers = "blockers";
    public const string Comments = "comments";
}

/// <summary>A candidate of the mention picker.</summary>
/// <param name="Token">The token to insert: <c>@[label](kind:id)</c>.</param>
public sealed record TaskMentionCandidateDto(string Kind, string Id, string Label, string? Detail, string? Url, double Score, string Token);

/// <summary>Create or edit a native board task (null fields are left unchanged on edit).</summary>
public sealed class UpsertTaskBoardTaskRequest
{
    public string? Title { get; set; }
    public string? Description { get; set; }
    public string? Status { get; set; }
    /// <summary>Low, Medium (default), High, Critical.</summary>
    public string? Priority { get; set; }
    /// <summary>Minor, Moderate (default), Major, Critical.</summary>
    public string? Severity { get; set; }
    /// <summary>
    /// Empty removes the assignee on edit. A user id or e-mail of a member of the task's organization is stored as that
    /// user (name + <c>assigneeUserId</c>); any other text as a free-text assignee.
    /// </summary>
    public string? Assignee { get; set; }
    /// <summary>The assignee as a user id (wins over <see cref="Assignee"/>): must be a member of the task's organization (else 400); empty unassigns.</summary>
    public string? AssigneeUserId { get; set; }
    public DateTimeOffset? DueAt { get; set; }
    /// <summary>True removes the due date on edit.</summary>
    public bool ClearDueAt { get; set; }
    public double? SortOrder { get; set; }
}

/// <summary>Move a board task to a column (and position).</summary>
public sealed class MoveTaskBoardTaskRequest
{
    public string Status { get; set; } = TaskBoardStatuses.ToDo;
    public double? SortOrder { get; set; }
}

/// <summary>A tracker connection as the API returns it: secrets are never returned, only whether they are set.</summary>
public sealed record TaskTrackerConnectionDto(
    Guid Id,
    string? OrganizationId,
    string Name,
    string Provider,
    bool Enabled,
    string? BaseUrl,
    string? Deployment,
    string? Username,
    bool HasApiToken,
    bool HasWebhookSecret,
    string? DefaultProjectKey,
    string? DefaultIssueType,
    string? SettingsJson,
    bool AutoCloseTickets,
    int PollIntervalSeconds,
    bool WebhooksEnabled,
    string WebhookPath,
    DateTimeOffset? LastPolledAt,
    DateTimeOffset? NextPollAt,
    int ConsecutiveFailures,
    string? LastError,
    DateTimeOffset? LastWebhookAt,
    int LinkCount,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt)
{
    public static TaskTrackerConnectionDto From(TaskTrackerConnection c, int linkCount = 0) => new(
        c.Id, c.OrganizationId, c.Name, c.Provider, c.Enabled, c.BaseUrl, c.Deployment, c.Username,
        !string.IsNullOrEmpty(c.ApiToken), !string.IsNullOrEmpty(c.WebhookSecret), c.DefaultProjectKey, c.DefaultIssueType,
        c.SettingsJson, c.AutoCloseTickets, c.PollIntervalSeconds, c.WebhooksEnabled,
        $"/api/v1/integrations/task-trackers/webhooks/{c.Id}", c.LastPolledAt, c.NextPollAt, c.ConsecutiveFailures,
        c.LastError, c.LastWebhookAt, linkCount, c.CreatedAt, c.UpdatedAt);
}

/// <summary>Create or edit a connection. On edit a null secret keeps the stored one; an empty string removes it.</summary>
public sealed class UpsertTaskTrackerConnectionRequest
{
    /// <summary>
    /// Owning organization when a platform administrator creates the connection (tenant callers always get their own
    /// organization). Falls back to the <c>X-Organization-Id</c> the BFF derives from the session. Ignored on update.
    /// </summary>
    public string? OrganizationId { get; set; }
    public string? Name { get; set; }
    public string? Provider { get; set; }
    public bool? Enabled { get; set; }
    public string? BaseUrl { get; set; }
    public string? Deployment { get; set; }
    public string? Username { get; set; }
    public string? ApiToken { get; set; }
    public string? DefaultProjectKey { get; set; }
    public string? DefaultIssueType { get; set; }
    public string? SettingsJson { get; set; }
    public bool? AutoCloseTickets { get; set; }
    public int? PollIntervalSeconds { get; set; }
    public bool? WebhooksEnabled { get; set; }
}

/// <summary>The webhook secret, shown once after it was generated or rotated.</summary>
public sealed record TaskTrackerWebhookSecretDto(Guid ConnectionId, string WebhookPath, string Secret);

/// <summary>Result of a connection test (an optional issue key is fetched; else the credentials are checked).</summary>
public sealed record TaskTrackerConnectionTestDto(bool Success, string Message, ExternalTaskSnapshotDto? Task);

/// <summary>A task as read from a tracker.</summary>
public sealed record ExternalTaskSnapshotDto(string Key, string? ExternalId, string? Title, string? Status, string StatusCategory, string? Assignee, string? Url);
