using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services.TaskTracking;

/// <summary>Who asks for an overview (the REST caller, or a Lua run's run-as user); null for a run without one.</summary>
public sealed record TaskBoardOverviewCaller(string UserId, string? Name, string? Email);

/// <summary>
/// The organisational overview of the task board (<c>GET /api/v1/tasks/overview</c>, Lua <c>tasks.overview</c>).
/// <para>
/// Hierarchy model: Heimdall has no reporting line. Superiors are a role (<c>group_leader</c>, <c>shift_leader</c>,
/// <c>manager</c>, ...), and teams are personnel groups (<c>personnel_groups</c> / <c>personnel_group_members</c>), which
/// carry no leader. So the scopes are:
/// <list type="bullet">
///   <item><c>mine</c>: tasks assigned to the caller;</item>
///   <item><c>team</c>: tasks assigned to the caller or to anyone who shares a personnel group (visible in the caller's
///   tenant scope) with the caller, which covers a leader's crew and a member's colleagues alike;</item>
///   <item><c>organization</c>: every task the caller can see.</item>
/// </list>
/// A task is someone's when <see cref="TaskBoardTask.AssigneeUserId"/> is their id, or (tasks assigned as free text)
/// when the assignee text equals their name or e-mail (case-insensitive). The tenant scope always applies (the request's
/// context), and every scope only shows tasks the caller could list on the board anyway, so no extra role is required.
/// </para>
/// </summary>
public sealed class TaskBoardOverviewService
{
    private readonly AppDbContext _db;
    private readonly TimeProvider _clock;

    public TaskBoardOverviewService(AppDbContext db, TimeProvider? clock = null)
    {
        _db = db;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>
    /// The overview for <paramref name="caller"/>. <paramref name="request"/> holds canonical values (the caller
    /// normalizes and refuses unknown ones); mine / team without a caller is an <see cref="ArgumentException"/>.
    /// </summary>
    public async Task<TaskBoardOverview> BuildAsync(TaskBoardOverviewRequest request, TaskBoardOverviewCaller? caller, CancellationToken cancellationToken = default)
    {
        var scope = request.Scope ?? TaskBoardOverviewScopes.Organization;
        var groupBy = request.GroupBy ?? TaskBoardOverviewGroupings.Assignee;
        var (dueSoonDays, openTasksPerGroup) = TaskBoardOverviewBuilder.Limits(request);
        if (scope != TaskBoardOverviewScopes.Organization && caller == null)
        {
            throw new ArgumentException($"The {scope} overview needs a person.", nameof(caller));
        }

        // The people of the scope (mine / team), with their names and e-mails for free-text assignees.
        var people = scope switch
        {
            TaskBoardOverviewScopes.Mine => await PeopleAsync(new[] { caller!.UserId }, caller, cancellationToken),
            TaskBoardOverviewScopes.Team => await PeopleAsync(await TeamUserIdsAsync(caller!.UserId, cancellationToken), caller, cancellationToken),
            _ => new List<Person>()
        };

        var tasks = _db.TaskBoardTasks.AsNoTracking();
        if (scope != TaskBoardOverviewScopes.Organization)
        {
            var ids = people.Select(p => p.UserId).ToList();
            var names = people.SelectMany(p => new[] { p.Name, p.Email }).Where(n => !string.IsNullOrWhiteSpace(n))
                .Select(n => n!.Trim().ToLower()).Distinct().ToList();
            tasks = tasks.Where(t => (t.AssigneeUserId != null && ids.Contains(t.AssigneeUserId))
                                     || (t.AssigneeUserId == null && t.Assignee != null && names.Contains(t.Assignee.ToLower())));
        }
        var loaded = await tasks.OrderByDescending(t => t.CreatedAt).ThenBy(t => t.Id)
            .Take(TaskBoardOverviewBuilder.MaxTasks + 1).ToListAsync(cancellationToken);
        var truncated = loaded.Count > TaskBoardOverviewBuilder.MaxTasks;
        if (truncated) loaded.RemoveAt(loaded.Count - 1);

        var blocked = await BlockedTaskIdsAsync(cancellationToken);

        // Assignees of the loaded tasks: names for user ids, and user ids for free-text assignees that name someone.
        var assigneeIds = loaded.Select(t => t.AssigneeUserId).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
        var known = people.ToDictionary(p => p.UserId, StringComparer.Ordinal);
        foreach (var person in await PeopleAsync(assigneeIds.Where(i => !known.ContainsKey(i)).ToList(), null, cancellationToken)) known[person.UserId] = person;
        var byText = BuildTextIndex(known.Values);

        Func<TaskBoardTask, IReadOnlyList<TaskBoardOverviewKey>> groupsOf = _ => Array.Empty<TaskBoardOverviewKey>();
        if (groupBy == TaskBoardOverviewGroupings.Assignee)
        {
            groupsOf = t => PersonOf(t, known, byText) is { } person
                ? new[] { new TaskBoardOverviewKey(person.UserId, person.Label) }
                : t.Assignee != null
                    ? new[] { new TaskBoardOverviewKey("name:" + t.Assignee.Trim().ToLowerInvariant(), t.Assignee.Trim()) }
                    : Array.Empty<TaskBoardOverviewKey>();
        }
        else if (groupBy == TaskBoardOverviewGroupings.PersonnelGroup)
        {
            var userIds = loaded.Select(t => PersonOf(t, known, byText)?.UserId).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            var memberships = await GroupsOfAsync(userIds, cancellationToken);
            groupsOf = t => PersonOf(t, known, byText) is { } person && memberships.TryGetValue(person.UserId, out var groups)
                ? groups
                : Array.Empty<TaskBoardOverviewKey>();
        }

        var overview = TaskBoardOverviewBuilder.Build(loaded, blocked, scope, groupBy, groupsOf, _clock.GetUtcNow(), dueSoonDays, openTasksPerGroup);
        overview.Truncated = truncated;
        overview.People = people.Select(p => new TaskBoardOverviewPerson(p.UserId, p.Label)).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return overview;
    }

    /// <summary>
    /// The caller and every user sharing a personnel group with the caller (groups visible in the tenant scope).
    /// </summary>
    public async Task<List<string>> TeamUserIdsAsync(string userId, CancellationToken cancellationToken = default)
    {
        var groupIds = _db.PersonnelGroupMembers.AsNoTracking()
            .Where(m => m.UserId == userId && _db.PersonnelGroups.Any(g => g.Id == m.PersonnelGroupId))
            .Select(m => m.PersonnelGroupId);
        var members = await _db.PersonnelGroupMembers.AsNoTracking()
            .Where(m => groupIds.Contains(m.PersonnelGroupId))
            .Select(m => m.UserId).Distinct().ToListAsync(cancellationToken);
        if (!members.Contains(userId)) members.Add(userId);
        return members;
    }

    /// <summary>Ids of visible tasks with a blocker that is not Done.</summary>
    private async Task<IReadOnlySet<Guid>> BlockedTaskIdsAsync(CancellationToken cancellationToken)
    {
        var tasks = _db.TaskBoardTasks.AsNoTracking();
        var ids = await _db.TaskBoardTaskDependencies.AsNoTracking()
            .Where(d => tasks.Any(b => b.Id == d.BlockingTaskId && b.Status != TaskBoardStatuses.Done))
            .Select(d => d.BlockedTaskId).Distinct().ToListAsync(cancellationToken);
        return ids.ToHashSet();
    }

    /// <summary>The visible personnel groups of each user.</summary>
    private async Task<Dictionary<string, IReadOnlyList<TaskBoardOverviewKey>>> GroupsOfAsync(IReadOnlyCollection<string> userIds, CancellationToken cancellationToken)
    {
        if (userIds.Count == 0) return new Dictionary<string, IReadOnlyList<TaskBoardOverviewKey>>(StringComparer.Ordinal);
        var ids = userIds.ToList();
        var rows = await (from m in _db.PersonnelGroupMembers.AsNoTracking()
                          join g in _db.PersonnelGroups.AsNoTracking() on m.PersonnelGroupId equals g.Id
                          where ids.Contains(m.UserId)
                          select new { m.UserId, g.Id, g.Name })
                         .ToListAsync(cancellationToken);
        return rows.GroupBy(r => r.UserId, StringComparer.Ordinal).ToDictionary(g => g.Key,
            g => (IReadOnlyList<TaskBoardOverviewKey>)g.Select(r => new TaskBoardOverviewKey(r.Id.ToString("D"), r.Name)).DistinctBy(k => k.Key).ToList(),
            StringComparer.Ordinal);
    }

    /// <summary>
    /// Names and e-mails of <paramref name="userIds"/> from the user directory (a user missing there keeps the name of a
    /// personnel-group membership, else the id). The caller's own claims fill in for the caller.
    /// </summary>
    private async Task<List<Person>> PeopleAsync(IReadOnlyCollection<string> userIds, TaskBoardOverviewCaller? caller, CancellationToken cancellationToken)
    {
        var ids = userIds.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return new List<Person>();
        var users = await _db.AuthUsers.AsNoTracking().Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.Name, u.Email }).ToDictionaryAsync(u => u.Id, StringComparer.Ordinal, cancellationToken);
        var memberNames = await _db.PersonnelGroupMembers.AsNoTracking().Where(m => ids.Contains(m.UserId) && m.UserName != null)
            .Select(m => new { m.UserId, m.UserName }).ToListAsync(cancellationToken);
        return ids.Select(id =>
        {
            users.TryGetValue(id, out var user);
            var name = user?.Name;
            var email = user?.Email;
            if (caller != null && id == caller.UserId)
            {
                name ??= caller.Name;
                email ??= caller.Email;
            }
            name ??= memberNames.FirstOrDefault(m => m.UserId == id)?.UserName;
            return new Person(id, name, email);
        }).ToList();
    }

    private static Dictionary<string, Person> BuildTextIndex(IEnumerable<Person> people)
    {
        var index = new Dictionary<string, Person>(StringComparer.OrdinalIgnoreCase);
        foreach (var person in people)
        {
            foreach (var text in new[] { person.Name, person.Email })
            {
                if (!string.IsNullOrWhiteSpace(text)) index.TryAdd(text.Trim(), person);
            }
        }
        return index;
    }

    private static Person? PersonOf(TaskBoardTask task, Dictionary<string, Person> byId, Dictionary<string, Person> byText)
    {
        if (task.AssigneeUserId != null)
        {
            return byId.TryGetValue(task.AssigneeUserId, out var person) ? person : new Person(task.AssigneeUserId, task.Assignee, null);
        }
        return task.Assignee != null && byText.TryGetValue(task.Assignee.Trim(), out var named) ? named : null;
    }

    private sealed record Person(string UserId, string? Name, string? Email)
    {
        public string Label => !string.IsNullOrWhiteSpace(Name) ? Name.Trim() : !string.IsNullOrWhiteSpace(Email) ? Email.Trim() : UserId;
    }
}
