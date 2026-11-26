using Heimdall.Backend.Api.Security.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;
using System.Security.Claims;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Contracts.Configuration;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Heimdall.Backend.Api.Security;

namespace Heimdall.Backend.Api.Controllers.V1;

[ApiController]
[Route("api/v1/[controller]")]
[PlatformModule(PlatformModuleId.Core)]
public partial class AuthController : ControllerBase
{
    private readonly BackendFeatureFlags _featureFlags;

    public AuthController(BackendFeatureFlags? featureFlags = null)
    {
        _featureFlags = featureFlags ?? new BackendFeatureFlags { EnableDevFeatures = true, EnableDebugFeatures = true };
    }

    [HttpGet("me")]
    [Authorize]
    public IActionResult GetMe()
    {
        var claims = User.Claims.Select(c => new { c.Type, c.Value });
        return Ok(new
        {
            IsAuthenticated = true,
            User = User.Identity?.Name,
            Roles = User.Claims.Where(c => c.Type == ClaimTypes.Role).Select(c => c.Value),
            Claims = claims
        });
    }

    /// <summary>
    /// Drops the caller's own cached session (see <see cref="Heimdall.Backend.Api.Security.BetterAuthHandler"/>).
    /// Better-Auth owns the <c>auth</c> schema, so a role, active-organization, membership or ban
    /// change is invisible to this API until the cached entry expires. The BFF calls this with the
    /// affected session's token right after such a change. A caller can only ever evict its own
    /// entry, which merely forces the next request to re-read the database. The session's SignalR connections on
    /// this instance are closed as well (<see cref="Heimdall.Backend.Api.Hubs.HubSessionRegistry"/>).
    /// </summary>
    [HttpPost("session/evict")]
    [Authorize]
    [EnableRateLimiting(RateLimitPolicies.Auth)]
    public async Task<IActionResult> EvictSessionCache([FromServices] Heimdall.Backend.Api.Services.ICacheService? cache = null,
        [FromServices] Heimdall.Backend.Api.Hubs.HubSessionRegistry? hubSessions = null)
    {
        var token = Heimdall.Backend.Api.Security.BetterAuthHandler.ResolveSessionToken(Request);
        if (token != null && cache != null)
        {
            await cache.RemoveAsync(Heimdall.Backend.Api.Security.BetterAuthHandler.SessionCacheKey(token));
        }
        // The session's hub connections keep the groups of the session as it was: close them, the client reconnects
        // (security review r10 C-4). Other instances close theirs on their next revalidation.
        hubSessions?.AbortSession(token);
        return NoContent();
    }

    /// <summary>
    /// User directory: id, name, e-mail, role and organizations of every user. Requires a signed-in
    /// caller (it used to be anonymous). The directory is global by owner decision: every signed-in
    /// user may list and look up all users across organizations. Changing users (role, ban,
    /// sessions) stays with the user administrators in the BFF.
    /// </summary>
    [HttpGet("users")]
    [Authorize]
    public async Task<IActionResult> GetUsers(
        [FromServices] Heimdall.Shared.Data.AppDbContext db,
        [FromServices] IAuthorizationService? authorization = null)
    {
        var users = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
            db.AuthUsers.OrderBy(u => u.Name).Select(u => new
            {
                id = u.Id,
                name = u.Name,
                email = u.Email,
                role = u.Role,
                organizations = u.Members
                    .OrderBy(m => m.OrganizationId)
                    .Select(m => new { id = m.OrganizationId, name = m.Organization.Name })
                    .ToList()
            }));
        return Ok(new { success = true, users });
    }
}

