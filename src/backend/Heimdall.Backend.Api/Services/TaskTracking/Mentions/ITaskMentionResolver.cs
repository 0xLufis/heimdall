namespace Heimdall.Backend.Api.Services.TaskTracking.Mentions;

/// <summary>A mention target as a resolver found it: its id in stored form, its current name and a web path when known.</summary>
public sealed record TaskMentionTarget(string Id, string Label, string? Url = null);

/// <summary>A candidate of the mention picker (<c>GET /api/v1/tasks/mention-targets</c>).</summary>
public sealed record TaskMentionCandidate(string Kind, string Id, string Label, string? Detail, string? Url, double Score);

/// <summary>
/// One kind of mention target (<see cref="Heimdall.Shared.Data.TaskMentionKinds"/>): resolves ids to names for the caller and
/// searches candidates for the picker. Adding a kind means adding one implementation to the registry
/// (<see cref="TaskMentionResolvers.Create"/>). Resolvers read through the request's tenant-scoped context, so a target
/// the caller cannot see is simply not found; they never say whether an invisible target exists.
/// </summary>
public interface ITaskMentionResolver
{
    /// <summary>The canonical kind this resolver handles.</summary>
    string Kind { get; }

    /// <summary>
    /// The targets among <paramref name="ids"/> (stored form, <see cref="Heimdall.Shared.Data.TaskMentions.NormalizeId"/>)
    /// the caller can see and a task of <paramref name="taskOrganizationId"/> may name: rows of that organization or
    /// without one (a shared task: only rows without one); users: members of that organization (shared task: any).
    /// </summary>
    Task<IReadOnlyDictionary<string, TaskMentionTarget>> ResolveAsync(IReadOnlyCollection<string> ids, string? taskOrganizationId,
        CancellationToken cancellationToken = default);

    /// <summary>Candidates matching <paramref name="query"/> the caller can see, best first, at most <paramref name="limit"/>.</summary>
    Task<IReadOnlyList<TaskMentionCandidate>> SearchAsync(string query, int limit, CancellationToken cancellationToken = default);
}
