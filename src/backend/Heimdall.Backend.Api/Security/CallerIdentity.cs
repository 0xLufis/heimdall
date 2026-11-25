namespace Heimdall.Backend.Api.Security;

using System.Security.Claims;

/// <summary>
/// Who the caller is, for history, audit and "created by" fields. Not an authorization decision: policies and
/// tenant scope read their own claims.
/// </summary>
public static class CallerIdentity
{
    /// <summary>Short display-name claim some identity providers send next to <see cref="ClaimTypes.Name"/>.</summary>
    public const string ShortNameClaimType = "name";

    /// <summary>
    /// The caller's display name: <see cref="ClaimTypes.Name"/>, else the <c>name</c> claim, else
    /// <see cref="ClaimTypes.NameIdentifier"/> (the user id); null for an anonymous or claim-less principal.
    /// </summary>
    public static string? DisplayNameOrId(this ClaimsPrincipal? user) =>
        user?.FindFirst(ClaimTypes.Name)?.Value
        ?? user?.FindFirst(ShortNameClaimType)?.Value
        ?? user?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
}
