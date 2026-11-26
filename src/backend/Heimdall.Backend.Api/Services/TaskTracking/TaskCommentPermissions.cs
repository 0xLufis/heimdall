using System.Security.Claims;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Entities;

namespace Heimdall.Backend.Api.Services.TaskTracking;

/// <summary>
/// Who may edit or delete a task comment: its author, or a comment moderator (on a shared task: a moderator of the
/// author's organisation, or a platform administrator). Moderators are the roles that manage
/// people (<see cref="OrganizationManagementRules.Roles"/>: Heimdall administrators, the plant director, engineering
/// administration and management, group leaders, managers) plus shift leaders, the first-line supervisors of a crew.
/// Comments written by a script without a run-as user have no author and are moderated only.
/// </summary>
public static class TaskCommentPermissions
{
    public static readonly IReadOnlyList<string> ModeratorRoles =
        OrganizationManagementRules.Roles.Append(HeimdallRoles.ShiftLeader).Distinct(StringComparer.Ordinal).ToArray();

    /// <summary>Whether <paramref name="user"/> moderates task comments.</summary>
    public static bool IsModerator(ClaimsPrincipal? user) => user != null && ModeratorRoles.Any(user.IsInRole);

    /// <summary>
    /// Whether <paramref name="user"/> may change <paramref name="comment"/>: its author always; a moderator in the
    /// platform scope (<paramref name="callerScope"/> null) always; a tenant moderator on a task of its organisation
    /// (the only organisation-owned comments it can see), and on a shared task (no organisation) only when the author
    /// is a member of the moderator's organisation (<paramref name="isColleague"/>). A tenant's moderators never edit
    /// or delete another organisation's people's comments on a shared task, nor authorless (script) comments there.
    /// </summary>
    public static bool CanEdit(ClaimsPrincipal? user, TaskBoardComment comment, string? callerScope, Func<string, bool> isColleague)
    {
        var userId = user?.FindFirstValue(ClaimTypes.NameIdentifier);
        if (!string.IsNullOrEmpty(userId) && string.Equals(comment.AuthorUserId, userId, StringComparison.Ordinal)) return true;
        if (!IsModerator(user)) return false;
        if (callerScope == null) return true;
        if (!string.IsNullOrEmpty(comment.OrganizationId)) return string.Equals(comment.OrganizationId, callerScope, StringComparison.Ordinal);
        return comment.AuthorUserId != null && isColleague(comment.AuthorUserId);
    }
}
