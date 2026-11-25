using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services.TaskTracking.Mentions;

/// <summary>The mentions of one text: those that resolved, and the tokens that stay plain text.</summary>
public sealed record TaskMentionResolution(IReadOnlyList<TaskMentionRef> Resolved, IReadOnlyList<TaskMentionToken> Unresolved);

/// <summary>
/// Mentions in task descriptions and comments (<see cref="TaskMentions"/> grammar). On every save of such a text the
/// tokens are parsed and each target is resolved through the registry (<see cref="ITaskMentionResolver"/>) in the
/// caller's tenant scope; the resolved ones replace the text's rows in <c>task_board_mentions</c>. A token whose kind is
/// unknown or whose target is unknown, invisible or of another organization stays plain text (it is reported as
/// unresolved, never as an error, and never says whether the target exists).
/// </summary>
public sealed class TaskMentionService
{
    private readonly AppDbContext _db;
    private readonly IReadOnlyDictionary<string, ITaskMentionResolver> _resolvers;

    public TaskMentionService(AppDbContext db, IEnumerable<ITaskMentionResolver>? resolvers = null)
    {
        _db = db;
        _resolvers = (resolvers ?? TaskMentionResolvers.Create(db)).ToDictionary(r => r.Kind, StringComparer.Ordinal);
    }

    /// <summary>The kinds the registry knows.</summary>
    public IReadOnlyCollection<string> Kinds => _resolvers.Keys.ToList();

    /// <summary>Resolves the tokens of <paramref name="text"/> for a task of <paramref name="taskOrganizationId"/> (one query per kind present).</summary>
    public async Task<TaskMentionResolution> ResolveAsync(string? text, string? taskOrganizationId, CancellationToken cancellationToken = default)
    {
        var tokens = TaskMentions.Parse(text);
        if (tokens.Count == 0) return new TaskMentionResolution(Array.Empty<TaskMentionRef>(), Array.Empty<TaskMentionToken>());

        var found = new Dictionary<(string Kind, string Id), TaskMentionTarget>();
        foreach (var group in tokens.Where(t => t.Kind != null && _resolvers.ContainsKey(t.Kind)).GroupBy(t => t.Kind!))
        {
            var ids = group.Select(t => TaskMentions.NormalizeId(group.Key, t.Id)).OfType<string>().Distinct(StringComparer.Ordinal).ToList();
            if (ids.Count == 0) continue;
            foreach (var (id, target) in await _resolvers[group.Key].ResolveAsync(ids, taskOrganizationId, cancellationToken))
            {
                found[(group.Key, id)] = target;
            }
        }

        var resolved = new List<TaskMentionRef>();
        var unresolved = new List<TaskMentionToken>();
        var seen = new HashSet<(string, string)>();
        foreach (var token in tokens)
        {
            var id = token.Kind == null ? null : TaskMentions.NormalizeId(token.Kind, token.Id);
            if (token.Kind != null && id != null && found.TryGetValue((token.Kind, id), out var target))
            {
                if (seen.Add((token.Kind, id))) resolved.Add(new TaskMentionRef(token.Kind, target.Id, target.Label, target.Url));
            }
            else
            {
                unresolved.Add(token);
            }
        }
        return new TaskMentionResolution(resolved, unresolved);
    }

    /// <summary>
    /// Replaces the mention rows of the task's description (<paramref name="commentId"/> null) or of one comment with the
    /// resolved mentions of <paramref name="text"/>. Changes are tracked, not saved: the caller saves them with the text.
    /// </summary>
    public async Task<TaskMentionResolution> RewriteAsync(TaskBoardTask task, Guid? commentId, string? text, CancellationToken cancellationToken = default)
    {
        var resolution = await ResolveAsync(text, task.OrganizationId, cancellationToken);
        var existing = await _db.TaskBoardMentions.Where(m => m.TaskId == task.Id && m.CommentId == commentId).ToListAsync(cancellationToken);
        _db.TaskBoardMentions.RemoveRange(existing);
        foreach (var mention in resolution.Resolved)
        {
            _db.TaskBoardMentions.Add(new TaskBoardMention
            {
                OrganizationId = task.OrganizationId,
                TaskId = task.Id,
                CommentId = commentId,
                Kind = mention.Kind,
                TargetId = mention.Id,
                Label = mention.Label
            });
        }
        return resolution;
    }

    /// <summary>
    /// The stored mentions of the descriptions of <paramref name="taskIds"/> (<paramref name="comments"/>: of their
    /// comments instead), per task, in stored order.
    /// </summary>
    public async Task<Dictionary<Guid, List<TaskBoardMention>>> StoredAsync(IReadOnlyCollection<Guid> taskIds, bool comments, CancellationToken cancellationToken = default)
    {
        if (taskIds.Count == 0) return new Dictionary<Guid, List<TaskBoardMention>>();
        var rows = await _db.TaskBoardMentions.AsNoTracking()
            .Where(m => taskIds.Contains(m.TaskId) && (comments ? m.CommentId != null : m.CommentId == null))
            .OrderBy(m => m.CreatedAt).ThenBy(m => m.Id)
            .ToListAsync(cancellationToken);
        return rows.GroupBy(m => m.TaskId).ToDictionary(g => g.Key, g => g.ToList());
    }

    /// <summary>The tokens of <paramref name="text"/> that have no stored mention (plain text for the reader).</summary>
    public static IReadOnlyList<TaskMentionToken> Unresolved(string? text, IEnumerable<TaskBoardMention>? stored)
    {
        var tokens = TaskMentions.Parse(text);
        if (tokens.Count == 0) return tokens;
        var known = new HashSet<(string, string)>((stored ?? Enumerable.Empty<TaskBoardMention>()).Select(m => (m.Kind, m.TargetId)));
        return tokens.Where(t => t.Kind == null || TaskMentions.NormalizeId(t.Kind, t.Id) is not { } id || !known.Contains((t.Kind, id))).ToList();
    }

    /// <summary>A stored mention as the API returns it.</summary>
    public static TaskMentionRef ToRef(TaskBoardMention m) =>
        new(m.Kind, m.TargetId, m.Label, TaskMentions.Url(m.Kind, m.TargetId), m.CommentId);

    /// <summary>
    /// Picker candidates for <paramref name="query"/> over <paramref name="kinds"/> (null / empty: every kind), at most
    /// <paramref name="limitPerKind"/> per kind, in the caller's tenant scope.
    /// </summary>
    public async Task<IReadOnlyList<TaskMentionCandidate>> SearchAsync(string query, IReadOnlyCollection<string>? kinds, int limitPerKind,
        CancellationToken cancellationToken = default)
    {
        var result = new List<TaskMentionCandidate>();
        foreach (var kind in TaskMentionKinds.All.Where(k => _resolvers.ContainsKey(k) && (kinds == null || kinds.Count == 0 || kinds.Contains(k))))
        {
            result.AddRange(await _resolvers[kind].SearchAsync(query, limitPerKind, cancellationToken));
        }
        return result;
    }
}
