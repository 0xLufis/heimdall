namespace Heimdall.Infrastructure.Repositories;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Data;
using Microsoft.EntityFrameworkCore;

/// <summary>
/// Who a ticket may be assigned to, the one rule for every path that sets an assignee (REST create and update, Lua
/// <c>tickets.create</c>; review r9 A-7, r10 A3-6): an existing user (matched by id, name or e-mail) who, for a ticket of an
/// organisation, is a member of it. A blank value and <see cref="Unassigned"/> name nobody and are always allowed.
/// </summary>
public static class TicketAssignees
{
    /// <summary>The stored placeholder of a ticket without an assignee (machine-raised and script tickets).</summary>
    public const string Unassigned = "Unassigned";

    /// <summary>True when <paramref name="assignee"/> names nobody.</summary>
    public static bool IsNobody(string? assignee) =>
        string.IsNullOrWhiteSpace(assignee) || string.Equals(assignee.Trim(), Unassigned, StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether <paramref name="assignee"/> may be the assignee of a ticket of <paramref name="organizationId"/>.</summary>
    public static async Task<bool> MayBeAssignedAsync(AppDbContext db, string? assignee, string? organizationId, CancellationToken cancellationToken = default)
    {
        if (IsNobody(assignee)) return true;
        var value = assignee!.Trim();
        var ids = db.AuthUsers.AsNoTracking().Where(u => u.Id == value || u.Name == value || u.Email == value).Select(u => u.Id);
        return string.IsNullOrEmpty(organizationId)
            ? await ids.AnyAsync(cancellationToken)
            : await db.AuthMembers.AsNoTracking().AnyAsync(m => m.OrganizationId == organizationId && ids.Contains(m.UserId), cancellationToken);
    }
}
