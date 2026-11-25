namespace Heimdall.Backend.Api.Security;

using System.Security.Claims;

/// <summary>
/// Supplies the principal of a request that presents no valid Better-Auth session (no token, an unknown or
/// expired one, or a failed session lookup). Without one such a request stays anonymous or fails, which is what a
/// release build does: it contains no implementation. Dev builds (<c>HEIMDALL_DEV</c>) use
/// <c>DevAdministratorFallback</c> (the "Dev Administrator" in Development with dev features on, and in the Test
/// environment); the backend test host registers its own in builds without dev features.
/// </summary>
public interface IAnonymousPrincipalFallback
{
    /// <summary>
    /// Claims of the principal to authenticate the request as, or null to leave it unauthenticated.
    /// <paramref name="ensureProfile"/> is false when the session lookup itself failed (database unavailable).
    /// </summary>
    Task<IReadOnlyList<Claim>?> ResolveAsync(bool ensureProfile, CancellationToken cancellationToken);
}
