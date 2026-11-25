using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Heimdall.Shared.Entities;

/// <summary>
/// A connection to an external task tracker (Jira, a generic REST tracker) for one organization
/// (<c>task_tracker_connections</c>). The built-in Heimdall task board needs no connection.
/// Secrets (<see cref="ApiToken"/>, <see cref="WebhookSecret"/>) are stored AES-GCM encrypted
/// (<see cref="Heimdall.Shared.Data.EncryptedStringConverter"/>) and never returned by the API.
/// </summary>
[Table("task_tracker_connections")]
public class TaskTrackerConnection
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Owning organization; null = platform scope (visible to platform administrators only).</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    [Required, MaxLength(128)]
    public string Name { get; set; } = string.Empty;

    /// <summary>Provider (<see cref="TaskTrackerProviders"/>): jira or generic.</summary>
    [Required, MaxLength(32)]
    public string Provider { get; set; } = TaskTrackerProviders.Jira;

    public bool Enabled { get; set; } = true;

    /// <summary>Tracker base URL (https://example.atlassian.net, https://jira.example.com).</summary>
    [MaxLength(512)]
    public string? BaseUrl { get; set; }

    /// <summary>Jira deployment (<see cref="JiraDeployments"/>): cloud (REST v3, e-mail + API token) or datacenter (REST v2, PAT).</summary>
    [MaxLength(32)]
    public string? Deployment { get; set; }

    /// <summary>Account e-mail for Jira Cloud basic authentication (with <see cref="ApiToken"/>).</summary>
    [MaxLength(255)]
    public string? Username { get; set; }

    /// <summary>API token (Jira Cloud), personal access token (Jira Data Center) or bearer token (generic). Encrypted.</summary>
    public string? ApiToken { get; set; }

    /// <summary>Shared secret of the inbound webhook (token or HMAC-SHA256 key). Encrypted; generated on create.</summary>
    public string? WebhookSecret { get; set; }

    /// <summary>Default project key for issues created from a ticket (Jira).</summary>
    [MaxLength(64)]
    public string? DefaultProjectKey { get; set; }

    /// <summary>Issue type for issues created from a ticket (Jira; default Task).</summary>
    [MaxLength(64)]
    public string? DefaultIssueType { get; set; }

    /// <summary>Provider-specific settings as JSON (generic provider: URL templates, field paths, done values).</summary>
    public string? SettingsJson { get; set; }

    /// <summary>Close a Resolved ticket automatically once its last blocking task of this connection is done.</summary>
    public bool AutoCloseTickets { get; set; } = true;

    /// <summary>Seconds between two status polls (minimum 60); with webhooks the poller runs at most every 30 minutes as a safety net.</summary>
    public int PollIntervalSeconds { get; set; } = 300;

    /// <summary>The tracker pushes status changes to the webhook endpoint.</summary>
    public bool WebhooksEnabled { get; set; }

    public DateTimeOffset? LastPolledAt { get; set; }
    public DateTimeOffset? NextPollAt { get; set; }
    public int ConsecutiveFailures { get; set; }

    [MaxLength(1024)]
    public string? LastError { get; set; }

    public DateTimeOffset? LastWebhookAt { get; set; }

    [MaxLength(255)]
    public string? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A task of the built-in Heimdall task board (<c>task_board_tasks</c>).</summary>
[Table("task_board_tasks")]
public class TaskBoardTask
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    /// <summary>Human-facing key, unique per organization (<c>TASK-000012</c>), assigned on first save.</summary>
    [MaxLength(32)]
    public string? TaskKey { get; set; }

    [Required, MaxLength(255)]
    public string Title { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Board column (<see cref="TaskBoardStatuses"/>): ToDo, InProgress, Done.</summary>
    [Required, MaxLength(32)]
    public string Status { get; set; } = TaskBoardStatuses.ToDo;

    /// <summary>Urgency (<see cref="TaskBoardPriorities"/>): Low, Medium, High, Critical; same vocabulary as ticket priority.</summary>
    [Required, MaxLength(16)]
    public string Priority { get; set; } = TaskBoardPriorities.Default;

    /// <summary>Impact (<see cref="TaskBoardSeverities"/>): Minor, Moderate, Major, Critical.</summary>
    [Required, MaxLength(16)]
    public string Severity { get; set; } = TaskBoardSeverities.Default;

    /// <summary>
    /// Who does the task, as shown: the user's name when <see cref="AssigneeUserId"/> is set, else free text (rows from
    /// before people were resolved, Lua <c>tasks.assign(id, "name")</c> with a name that is no user).
    /// </summary>
    [MaxLength(255)]
    public string? Assignee { get; set; }

    /// <summary>
    /// The assignee as a user (Better-Auth <c>auth.user.id</c>, like <see cref="DelegationRecipe.PrimaryUserId"/>), set
    /// when the assigned value named a user id or e-mail of a member of the task's organisation; null for free text.
    /// </summary>
    [MaxLength(128)]
    public string? AssigneeUserId { get; set; }

    public DateTimeOffset? DueAt { get; set; }

    /// <summary>Order within the column (ascending).</summary>
    public double SortOrder { get; set; }

    [MaxLength(255)]
    public string? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }
}

/// <summary>
/// "<see cref="BlockedTaskId"/> is blocked by <see cref="BlockingTaskId"/>" (<c>task_board_task_dependencies</c>): the
/// blocked task cannot be moved to Done while the blocking one is not Done. Both tasks belong to the same organization
/// (<see cref="OrganizationId"/> is theirs); the graph has no cycles (<c>TaskBoardDependencyRules</c>). Rows go with
/// either task.
/// </summary>
[Table("task_board_task_dependencies")]
public class TaskBoardTaskDependency
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The organization of both tasks (null: shared tasks).</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    /// <summary>The task that waits.</summary>
    public Guid BlockedTaskId { get; set; }

    /// <summary>The task that has to be Done first.</summary>
    public Guid BlockingTaskId { get; set; }

    [MaxLength(255)]
    public string? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// A comment on a board task (<c>task_board_comments</c>); its body may carry mentions (<c>TaskMentions</c>), recorded
/// in <see cref="TaskBoardMention"/> with the comment's id. Deleted with the task.
/// </summary>
[Table("task_board_comments")]
public class TaskBoardComment
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The task's organization (copied on create, for tenant filtering).</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    public Guid TaskId { get; set; }

    /// <summary>Author (<c>auth.user.id</c>); null for comments written by a Lua script without a run-as user.</summary>
    [MaxLength(128)]
    public string? AuthorUserId { get; set; }

    /// <summary>Author's display name when the comment was written.</summary>
    [MaxLength(255)]
    public string? AuthorName { get; set; }

    [Required]
    public string Body { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Last edit; null when never edited.</summary>
    public DateTimeOffset? EditedAt { get; set; }
}

/// <summary>
/// A resolved mention (<c>@[label](kind:id)</c>) in a task's description (<see cref="CommentId"/> null) or in one of
/// its comments (<c>task_board_mentions</c>), for reverse lookup ("tasks mentioning station X"). Rewritten on every
/// save of the text; only targets visible to the writer and compatible with the task's organization are stored.
/// </summary>
[Table("task_board_mentions")]
public class TaskBoardMention
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The task's organization (for tenant filtering).</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    public Guid TaskId { get; set; }

    /// <summary>The comment whose body holds the mention; null for the task's description.</summary>
    public Guid? CommentId { get; set; }

    /// <summary>Target kind (<c>TaskMentionKinds</c>): user, ticket, machine, part, task, client, machine-group, personnel-group.</summary>
    [Required, MaxLength(32)]
    public string Kind { get; set; } = string.Empty;

    /// <summary>Target id as the token names it (a GUID, or a user id).</summary>
    [Required, MaxLength(128)]
    public string TargetId { get; set; } = string.Empty;

    /// <summary>The target's name as the server resolved it at save time (not the token's label).</summary>
    [Required, MaxLength(255)]
    public string Label { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// A link between a maintenance (SLA) ticket and a task: a native board task, a Jira issue or an issue of a
/// generic tracker (<c>ticket_task_links</c>). The cached status is refreshed by webhooks, the poller, a manual
/// refresh, or instantly for native tasks. While a link with <see cref="BlocksClosure"/> is not done the ticket
/// cannot be closed (<c>TicketClosureGate</c>).
/// </summary>
[Table("ticket_task_links")]
public class TicketTaskLink
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid MaintenanceTicketId { get; set; }
    public MaintenanceTicket? MaintenanceTicket { get; set; }

    /// <summary>The ticket's organization (copied on create, for tenant filtering).</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    /// <summary>Provider (<see cref="TaskTrackerProviders"/>).</summary>
    [Required, MaxLength(32)]
    public string Provider { get; set; } = TaskTrackerProviders.Heimdall;

    /// <summary>External connection; null for native board tasks.</summary>
    public Guid? ConnectionId { get; set; }
    public TaskTrackerConnection? Connection { get; set; }

    /// <summary>Key shown to users (PROJ-123, TASK-000012, #42).</summary>
    [Required, MaxLength(255)]
    public string ExternalKey { get; set; } = string.Empty;

    /// <summary>Tracker-internal id (Jira issue id, native task id).</summary>
    [MaxLength(255)]
    public string? ExternalId { get; set; }

    [MaxLength(1024)]
    public string? Url { get; set; }

    [MaxLength(512)]
    public string? Title { get; set; }

    /// <summary>Status name as the tracker shows it (e.g. "Code Review").</summary>
    [MaxLength(128)]
    public string? Status { get; set; }

    /// <summary>Normalized status (<see cref="TaskStatusCategories"/>); Unknown blocks closure like an open task.</summary>
    [Required, MaxLength(32)]
    public string StatusCategory { get; set; } = TaskStatusCategories.Unknown;

    [MaxLength(255)]
    public string? Assignee { get; set; }

    public DateTimeOffset? LastSyncedAt { get; set; }

    [MaxLength(1024)]
    public string? LastSyncError { get; set; }

    /// <summary>The ticket may only be closed once this task is done.</summary>
    public bool BlocksClosure { get; set; } = true;

    [MaxLength(255)]
    public string? CreatedBy { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>Values of <see cref="TicketTaskLink.Provider"/> and <see cref="TaskTrackerConnection.Provider"/>.</summary>
public static class TaskTrackerProviders
{
    public const string Heimdall = "heimdall";
    public const string Jira = "jira";
    public const string Generic = "generic";
    /// <summary>Providers that need a connection.</summary>
    public static readonly IReadOnlyList<string> External = new[] { Jira, Generic };
}

/// <summary>Values of <see cref="TaskTrackerConnection.Deployment"/>.</summary>
public static class JiraDeployments
{
    public const string Cloud = "cloud";
    public const string DataCenter = "datacenter";
}

/// <summary>Columns of the native board (<see cref="TaskBoardTask.Status"/>).</summary>
public static class TaskBoardStatuses
{
    public const string ToDo = "ToDo";
    public const string InProgress = "InProgress";
    public const string Done = "Done";
    public static readonly IReadOnlyList<string> All = new[] { ToDo, InProgress, Done };

    /// <summary>The canonical status for a client value (case-insensitive; "todo", "to do", "in_progress" ...), or null.</summary>
    public static string? Normalize(string? value)
    {
        var compact = (value ?? string.Empty).Replace(" ", string.Empty).Replace("_", string.Empty).Replace("-", string.Empty);
        return All.FirstOrDefault(s => string.Equals(s, compact, StringComparison.OrdinalIgnoreCase));
    }
}

/// <summary>
/// Urgency of a board task (<see cref="TaskBoardTask.Priority"/>): how soon it has to be done. Same vocabulary as
/// <see cref="MaintenanceTicket.Priority"/>, so a task created from a ticket inherits the ticket's priority.
/// </summary>
public static class TaskBoardPriorities
{
    public const string Low = "Low";
    public const string Medium = "Medium";
    public const string High = "High";
    public const string Critical = "Critical";
    /// <summary>Lowest to highest.</summary>
    public static readonly IReadOnlyList<string> All = new[] { Low, Medium, High, Critical };
    /// <summary>New tasks and rows that existed before priorities.</summary>
    public const string Default = Medium;

    /// <summary>The canonical priority for a client value (case-insensitive), or null.</summary>
    public static string? Normalize(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        return All.FirstOrDefault(p => string.Equals(p, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The canonical priority, or <see cref="Default"/> for an unknown value (ticket priorities outside the scale).</summary>
    public static string NormalizeOrDefault(string? value) => Normalize(value) ?? Default;

    /// <summary>1 (Low) .. 4 (Critical); 0 for an unknown value.</summary>
    public static int Rank(string? value) => Normalize(value) is { } p ? Array.IndexOf((string[])All, p) + 1 : 0;
}

/// <summary>
/// Impact of a board task (<see cref="TaskBoardTask.Severity"/>): how bad it is if the work is not done, as opposed to
/// <see cref="TaskBoardPriorities"/> (how urgent it is). Minor: cosmetic / no effect on output. Moderate: degraded
/// operation or a workaround exists. Major: a station or quality is significantly affected. Critical: production
/// stopped or a safety risk.
/// </summary>
public static class TaskBoardSeverities
{
    public const string Minor = "Minor";
    public const string Moderate = "Moderate";
    public const string Major = "Major";
    public const string Critical = "Critical";
    /// <summary>Lowest to highest.</summary>
    public static readonly IReadOnlyList<string> All = new[] { Minor, Moderate, Major, Critical };
    /// <summary>New tasks and rows that existed before severities (impact not assessed: the neutral middle).</summary>
    public const string Default = Moderate;

    /// <summary>The canonical severity for a client value (case-insensitive), or null.</summary>
    public static string? Normalize(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        return All.FirstOrDefault(p => string.Equals(p, trimmed, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>1 (Minor) .. 4 (Critical); 0 for an unknown value.</summary>
    public static int Rank(string? value) => Normalize(value) is { } s ? Array.IndexOf((string[])All, s) + 1 : 0;
}

/// <summary>Values of <see cref="TicketTaskLink.StatusCategory"/>.</summary>
public static class TaskStatusCategories
{
    public const string ToDo = "ToDo";
    public const string InProgress = "InProgress";
    public const string Done = "Done";
    /// <summary>Not known yet, or the task could not be found / read: treated as not done.</summary>
    public const string Unknown = "Unknown";
}

/// <summary>Format of <see cref="TaskBoardTask.TaskKey"/>.</summary>
public static class TaskKeys
{
    public const string Prefix = "TASK-";

    public static string Format(long sequence) => Prefix + sequence.ToString("D" + TicketNumbers.MinDigits, System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Counter key in <c>ticket_number_counters</c> (shares the table with ticket numbers, prefixed).</summary>
    public static string CounterKey(string? organizationId) => "task:" + (organizationId ?? string.Empty);
}
