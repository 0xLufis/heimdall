using App.Contracts.Errors;
using App.Infrastructure.Repositories;
using App.Shared.Entities;
using App.Shared.Lua.Bridge;

namespace App.Backend.Api.Dtos;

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
    IReadOnlyList<LinkedTicketRefDto> LinkedTickets)
{
    public static TaskBoardTaskDto From(TaskBoardTask t, IReadOnlyList<LuaTaskTicketRef>? tickets = null) => new(
        t.Id, t.TaskKey, t.Title, t.Description, t.Status, t.Priority, t.Severity, t.Assignee, t.DueAt, t.SortOrder, t.OrganizationId,
        t.CreatedBy, t.CreatedAt, t.UpdatedAt, t.CompletedAt,
        tickets?.Select(r => new LinkedTicketRefDto(r.TicketId, r.TicketNumber, r.Title, r.Status, r.BlocksClosure)).ToList()
        ?? (IReadOnlyList<LinkedTicketRefDto>)Array.Empty<LinkedTicketRefDto>());
}

/// <summary>A ticket a task is linked to.</summary>
public sealed record LinkedTicketRefDto(Guid TicketId, string? TicketNumber, string Title, string Status, bool BlocksClosure);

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
    /// <summary>Empty removes the assignee on edit.</summary>
    public string? Assignee { get; set; }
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
