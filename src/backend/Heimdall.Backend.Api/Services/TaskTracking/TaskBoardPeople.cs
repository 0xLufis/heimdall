using Heimdall.Shared.Data;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services.TaskTracking;

/// <summary>A user as the task board refers to it (assignee, mention, overview person).</summary>
public sealed record TaskBoardPerson(string UserId, string Name, string Email);

/// <summary>
/// People of the task board: which users a task of an organization may name (assignee, mentions). The user directory
/// (<c>auth.user</c>) is global, but a task only stores users who are members of its organization, so nothing on a
/// task names a person outside its tenant. A task without an organization (shared task) may name any user. Suspended
/// users (<c>banned</c>) are never resolved.
/// </summary>
public sealed class TaskBoardPeople
{
    private readonly AppDbContext _db;

    public TaskBoardPeople(AppDbContext db)
    {
        _db = db;
    }

    /// <summary>
    /// The organization whose members a task may name: the task's own, else the caller's tenant scope (a tenant's comment
    /// on a shared task; tenants do not change shared tasks themselves), else none (null: any user).
    /// </summary>
    public string? PeopleScope(string? taskOrganizationId) =>
        !string.IsNullOrEmpty(taskOrganizationId) ? taskOrganizationId : _db.CurrentOrganizationId;

    /// <summary>A user by id or e-mail (case-insensitive) who may be named on a task of <paramref name="organizationId"/>, or null.</summary>
    public async Task<TaskBoardPerson?> FindAsync(string? idOrEmail, string? organizationId, CancellationToken cancellationToken = default)
    {
        var value = idOrEmail?.Trim();
        if (string.IsNullOrEmpty(value) || value.Length > 320) return null;
        var lowered = value.ToLowerInvariant();
        var users = Users(organizationId);
        return await users.Where(u => u.Id == value).Select(u => new TaskBoardPerson(u.Id, u.Name, u.Email)).FirstOrDefaultAsync(cancellationToken)
               ?? (value.Contains('@', StringComparison.Ordinal)
                   ? await users.Where(u => u.Email.ToLower() == lowered).OrderBy(u => u.Id)
                       .Select(u => new TaskBoardPerson(u.Id, u.Name, u.Email)).FirstOrDefaultAsync(cancellationToken)
                   : null);
    }

    /// <summary>The users of <paramref name="userIds"/> who may be named on a task of <paramref name="organizationId"/>.</summary>
    public async Task<Dictionary<string, TaskBoardPerson>> FindManyAsync(IReadOnlyCollection<string> userIds, string? organizationId,
        CancellationToken cancellationToken = default)
    {
        var ids = userIds.Where(i => !string.IsNullOrWhiteSpace(i)).Distinct(StringComparer.Ordinal).ToList();
        if (ids.Count == 0) return new Dictionary<string, TaskBoardPerson>(StringComparer.Ordinal);
        var found = await Users(organizationId).Where(u => ids.Contains(u.Id))
            .Select(u => new TaskBoardPerson(u.Id, u.Name, u.Email)).ToListAsync(cancellationToken);
        return found.ToDictionary(p => p.UserId, StringComparer.Ordinal);
    }

    /// <summary>
    /// Users a task of <paramref name="organizationId"/> may name: members of that organization (null: everyone), not
    /// suspended. The tenant sentinel of a caller without an organization matches no membership, so such a caller names
    /// nobody.
    /// </summary>
    public IQueryable<Heimdall.Shared.Entities.AuthUser> Users(string? organizationId)
    {
        var users = _db.AuthUsers.AsNoTracking().Where(u => u.Banned != true);
        return string.IsNullOrEmpty(organizationId)
            ? users
            : users.Where(u => u.Members.Any(m => m.OrganizationId == organizationId));
    }
}
