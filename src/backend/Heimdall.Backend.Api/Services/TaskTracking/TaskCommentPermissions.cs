using System.Security.Claims;
using Heimdall.Contracts.Security;
using Heimdall.Shared.Entities;

namespace Heimdall.Backend.Api.Services.TaskTracking;

/// <summary>
/// Who may edit or delete a task comment: its author, or a comment moderator. Moderators are the roles that manage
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

    /// <summary>Whether <paramref name="user"/> may change <paramref name="comment"/>.</summary>
    public static bool CanEdit(ClaimsPrincipal? user, TaskBoardComment comment)
    {
        var userId = user?.FindFirstValue(ClaimTypes.NameIdentifier);
        return (!string.IsNullOrEmpty(userId) && string.Equals(comment.AuthorUserId, userId, StringComparison.Ordinal)) || IsModerator(user);
    }
}
