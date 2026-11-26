using System.Security.Claims;
using Heimdall.Contracts.Errors;
using Heimdall.Shared.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Security;

/// <summary>
/// The one check every endpoint that dedicates people runs (technician rules, machine dedications of the delegation
/// API; review r9 C-2, C-3): the people exist, belong to the organisation the dedication is for, and the caller may
/// dedicate them (<see cref="DedicationGovernance"/>).
/// </summary>
public static class DedicationChecks
{
    /// <summary>
    /// Null when <paramref name="caller"/> may dedicate <paramref name="people"/> (field name and user id; blank ids
    /// are skipped) to a scope of <paramref name="scopeType"/>, else the answer: 400 for an unknown user, or one who is
    /// not a member of <paramref name="organizationId"/> (when given; null = no membership required: a platform
    /// administrator's global dedication); 403 for a governance violation.
    /// </summary>
    /// <param name="checkUsersExist">False to judge a stored dedication whose user may have been deleted since.</param>
    public static async Task<ObjectResult?> CheckAsync(
        AppDbContext db,
        ClaimsPrincipal caller,
        string? scopeType,
        IEnumerable<(string Field, string? Id)> people,
        string? organizationId,
        bool checkUsersExist = true,
        CancellationToken cancellationToken = default)
    {
        var dedicated = new List<(string Id, string? Role)>();
        foreach (var (field, id) in people)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            var user = await db.AuthUsers.AsNoTracking().Where(u => u.Id == id).Select(u => new { u.Id, u.Role }).FirstOrDefaultAsync(cancellationToken);
            if (user == null && checkUsersExist)
            {
                return new BadRequestObjectResult(new ApiError(ErrorCode.InvalidInput, $"{field} '{id}' is not a known user."));
            }
            if (user != null && checkUsersExist && organizationId != null
                && !await db.AuthMembers.AsNoTracking().AnyAsync(m => m.UserId == id && m.OrganizationId == organizationId, cancellationToken))
            {
                return new BadRequestObjectResult(new ApiError(ErrorCode.InvalidInput, $"{field} '{id}' is not a member of the organisation."));
            }
            dedicated.Add((id, user?.Role));
        }

        var violation = DedicationGovernance.Check(DedicationGovernance.TierOf(caller), caller.FindFirst(ClaimTypes.NameIdentifier)?.Value, scopeType, dedicated);
        return violation == null
            ? null
            : new ObjectResult(new ApiError(ErrorCode.AccessDenied, violation)) { StatusCode = StatusCodes.Status403Forbidden };
    }

    /// <summary>
    /// Null when every named user (field name and user id; blank ids are skipped) exists and, when
    /// <paramref name="organizationId"/> is given, is a member of it; else 400. The membership half of <see cref="CheckAsync"/>,
    /// for people a row names without dedicating them (a station's SPOC and owner; security review r10 A3-3).
    /// </summary>
    public static async Task<ObjectResult?> CheckMembersAsync(
        AppDbContext db,
        IEnumerable<(string Field, string? Id)> people,
        string? organizationId,
        CancellationToken cancellationToken = default)
    {
        foreach (var (field, id) in people)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            if (!await db.AuthUsers.AsNoTracking().AnyAsync(u => u.Id == id, cancellationToken))
            {
                return new BadRequestObjectResult(new ApiError(ErrorCode.InvalidInput, $"{field} '{id}' is not a known user."));
            }
            if (organizationId != null
                && !await db.AuthMembers.AsNoTracking().AnyAsync(m => m.UserId == id && m.OrganizationId == organizationId, cancellationToken))
            {
                return new BadRequestObjectResult(new ApiError(ErrorCode.InvalidInput, $"{field} '{id}' is not a member of the organisation."));
            }
        }
        return null;
    }

    /// <summary>
    /// The organisation whose members a dedication may name: the tenant's own (request scope), or for a platform
    /// administrator the organisation of what is dedicated (<paramref name="targetOrganizationId"/>, null for a global
    /// target).
    /// </summary>
    public static string? MemberOrganization(string? requestScope, string? targetOrganizationId) =>
        requestScope ?? targetOrganizationId;
}
