using System.Text.Json;
using System.Text.RegularExpressions;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services.TaskTracking;

/// <summary>
/// The built-in task board (<see cref="TaskBoardTask"/>): no connection, read through the request's (tenant-scoped)
/// database context. Status changes of native tasks reach their links instantly (<see cref="TicketTaskLinkService.OnNativeTaskChangedAsync"/>),
/// so this provider is never polled and has no webhooks.
/// </summary>
public sealed partial class HeimdallTaskBoardProvider : ITaskTrackerProvider
{
    private readonly AppDbContext _db;

    public HeimdallTaskBoardProvider(AppDbContext db)
    {
        _db = db;
    }

    public string Provider => TaskTrackerProviders.Heimdall;
    public bool CanCreate => true;

    [GeneratedRegex(@"TASK-\d+", RegexOptions.IgnoreCase)]
    private static partial Regex TaskKeyPattern();

    public string? ParseKey(TaskTrackerConnection? connection, string keyOrUrl)
    {
        var value = (keyOrUrl ?? string.Empty).Trim();
        var match = TaskKeyPattern().Match(value);
        if (match.Success) return match.Value.ToUpperInvariant();
        return Guid.TryParse(value, out var id) ? id.ToString() : null;
    }

    public async Task<ExternalTaskSnapshot?> GetTaskAsync(TaskTrackerConnection? connection, string key, CancellationToken cancellationToken = default)
    {
        var task = await FindAsync(key, cancellationToken);
        return task == null ? null : Snapshot(task);
    }

    /// <summary>A native task by key (TASK-000012) or id, within the caller's scope.</summary>
    public async Task<TaskBoardTask?> FindAsync(string key, CancellationToken cancellationToken = default)
    {
        if (Guid.TryParse(key, out var id))
        {
            return await _db.TaskBoardTasks.FirstOrDefaultAsync(t => t.Id == id, cancellationToken);
        }
        var normalized = key.Trim().ToUpperInvariant();
        return await _db.TaskBoardTasks.FirstOrDefaultAsync(t => t.TaskKey == normalized, cancellationToken);
    }

    public async Task<ExternalTaskSnapshot> CreateTaskAsync(TaskTrackerConnection? connection, NewExternalTask task, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var maxOrder = await _db.TaskBoardTasks.Where(t => t.Status == TaskBoardStatuses.ToDo)
            .Select(t => (double?)t.SortOrder).MaxAsync(cancellationToken) ?? 0;
        // An assignee naming a member of the ticket's organization (id or e-mail) is stored as that user, as on the board.
        var people = new TaskBoardPeople(_db);
        var person = string.IsNullOrWhiteSpace(task.Assignee) ? null
            : await people.FindAsync(task.Assignee, people.PeopleScope(task.OrganizationId), cancellationToken);
        var entity = new TaskBoardTask
        {
            OrganizationId = task.OrganizationId,
            Title = Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(task.Title, 255),
            Description = task.Description,
            Assignee = person != null ? (string.IsNullOrWhiteSpace(person.Name) ? person.Email : person.Name.Trim())
                : string.IsNullOrWhiteSpace(task.Assignee) ? null : task.Assignee.Trim(),
            AssigneeUserId = person?.UserId,
            DueAt = task.DueAt,
            Priority = TaskBoardPriorities.NormalizeOrDefault(task.Priority),
            Severity = TaskBoardSeverities.Normalize(task.Severity) ?? TaskBoardSeverities.Default,
            Status = TaskBoardStatuses.ToDo,
            SortOrder = maxOrder + 1,
            CreatedBy = task.CreatedBy,
            CreatedAt = now,
            UpdatedAt = now
        };
        _db.TaskBoardTasks.Add(entity);
        await new Mentions.TaskMentionService(_db).RewriteAsync(entity, null, entity.Description, cancellationToken);
        await _db.SaveChangesAsync(cancellationToken);
        return Snapshot(entity);
    }

    public Task<string> TestAsync(TaskTrackerConnection connection, CancellationToken cancellationToken = default)
        => Task.FromResult("The built-in task board needs no connection.");

    public IReadOnlyList<ExternalTaskSnapshot> ParseWebhook(TaskTrackerConnection connection, JsonElement payload)
        => Array.Empty<ExternalTaskSnapshot>();

    /// <summary>A native task as a snapshot: key, id, title, status (the column is the category).</summary>
    public static ExternalTaskSnapshot Snapshot(TaskBoardTask task) => new(
        task.TaskKey ?? task.Id.ToString(),
        task.Id.ToString(),
        task.Title,
        DisplayStatus(task.Status),
        TaskBoardStatuses.Normalize(task.Status) ?? TaskStatusCategories.Unknown,
        task.Assignee,
        $"/dashboard/tasks?task={Uri.EscapeDataString(task.TaskKey ?? task.Id.ToString())}");

    /// <summary>"To do", "In progress", "Done".</summary>
    public static string DisplayStatus(string status) => TaskBoardStatuses.Normalize(status) switch
    {
        TaskBoardStatuses.ToDo => "To do",
        TaskBoardStatuses.InProgress => "In progress",
        TaskBoardStatuses.Done => "Done",
        _ => status
    };
}
