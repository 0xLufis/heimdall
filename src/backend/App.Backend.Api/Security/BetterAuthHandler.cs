using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using App.Backend.Api.Services;
using App.Contracts.Configuration;
using App.Contracts.Security;
using App.Shared.Data;
using App.Shared.Entities;

namespace App.Backend.Api.Security;

public class CachedAuthSession
{
    public string UserId { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Role { get; set; }
    /// <summary>Explicit per-user permission grants, comma-separated (auth.user.permissions).</summary>
    public string? Permissions { get; set; }
    public string? OrgId { get; set; }
}

public class BetterAuthHandler : AuthenticationHandler<BetterAuthOptions>
{
    public const string SessionCookieName = "better-auth.session_token";

    /// <summary>
    /// Better-Auth's cookie name on HTTPS deployments (<c>useSecureCookies</c>: the <c>__Secure-</c>
    /// prefix). Browsers send it to the hub when it is reached directly.
    /// </summary>
    public const string SecureSessionCookieName = "__Secure-" + SessionCookieName;

    /// <summary>
    /// Removed: environment-configured automation keys used to authenticate as a system administrator.
    /// Only the name is kept so start-up can warn an operator who still sets it
    /// (<see cref="StartupSecurityPosture"/>). Use database-backed, scoped keys (<c>api/v1/automation-api-keys</c>).
    /// </summary>
    public const string LegacyAutomationApiKeysConfigKey = "HEIMDALL_AUTOMATION_API_KEYS";

    /// <summary>Prefix shared by every Heimdall API key; such a value is never a session token.</summary>
    public const string ApiKeyPrefix = "hmd_";

    public const string DevAdminUserId = "dev-admin-id";

    /// <summary>How long a resolved session (role, active organization) is cached before the database is asked again.</summary>
    public static readonly TimeSpan SessionCacheTtl = TimeSpan.FromMinutes(5);

    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly Microsoft.AspNetCore.Hosting.IWebHostEnvironment _environment;
    private readonly ICacheService? _cacheService;
    private readonly BackendFeatureFlags? _featureFlags;

    public BetterAuthHandler(
        IOptionsMonitor<BetterAuthOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        IDbContextFactory<AppDbContext> dbContextFactory,
        Microsoft.AspNetCore.Hosting.IWebHostEnvironment environment,
        ICacheService? cacheService = null,
        BackendFeatureFlags? featureFlags = null)
        : base(options, logger, encoder)
    {
        _dbContextFactory = dbContextFactory;
        _environment = environment;
        _cacheService = cacheService;
        _featureFlags = featureFlags;
    }

    /// <summary>Cache key under which a resolved session is stored (L1 memory + Redis).</summary>
    public static string SessionCacheKey(string token) => $"better-auth:session:{token}";

    /// <summary>
    /// Extracts the bare Better-Auth session token from the cookie (plain or <c>__Secure-</c> prefixed), the Authorization header or the
    /// SignalR <c>access_token</c> query parameter. Signed cookies are formatted as
    /// "&lt;token&gt;.&lt;signature&gt;"; the <c>auth.session</c> table stores only the raw token.
    /// </summary>
    public static string? ResolveSessionToken(HttpRequest request)
    {
        if (!request.Cookies.TryGetValue(SessionCookieName, out var token)
            && !request.Cookies.TryGetValue(SecureSessionCookieName, out token))
        {
            var authHeader = request.Headers["Authorization"].FirstOrDefault();
            if (authHeader != null && authHeader.StartsWith("Bearer ", StringComparison.Ordinal))
            {
                token = authHeader.Substring("Bearer ".Length);
            }
            else if (request.Query.TryGetValue("access_token", out var queryToken))
            {
                token = queryToken.FirstOrDefault();
            }
        }

        if (string.IsNullOrWhiteSpace(token)) return null;

        token = token.Trim();
        if (token.Contains('.'))
        {
            token = token.Split('.')[0];
        }
        return string.IsNullOrEmpty(token) ? null : token;
    }

    /// <summary>
    /// The anonymous "Dev Administrator" principal exists for local development and the test host
    /// only. In Development it additionally honours the <c>HEIMDALL_ENABLE_DEV=false</c> kill switch,
    /// like every other dev shortcut.
    /// </summary>
    private bool DevFallbackEnabled =>
        _environment.IsEnvironment("Test")
        || (_environment.IsDevelopment() && (_featureFlags?.EnableDevFeatures ?? true));

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // 1. API keys are not sessions. A database-backed automation key ("hmd_auto_...") is
        // authenticated by AutomationApiKeyHandler on the endpoints that accept it (scoped, no role);
        // everywhere else the request stays anonymous. Any other "hmd_" value is refused: the legacy
        // HEIMDALL_AUTOMATION_API_KEYS keys (system administrator principal) no longer exist.
        var apiKey = (Request.Headers["X-Api-Key"].FirstOrDefault()
            ?? Request.Headers["X-Extension-Key"].FirstOrDefault())?.Trim();
        if (!string.IsNullOrEmpty(apiKey) && apiKey.StartsWith(ApiKeyPrefix, StringComparison.Ordinal))
        {
            if (apiKey.StartsWith(AutomationApiKeyDefaults.KeyPrefix, StringComparison.Ordinal))
            {
                return AuthenticateResult.NoResult();
            }
            Logger.LogWarning("Rejected an API key that is not a database-backed automation key ({LegacyKey} is no longer supported).", LegacyAutomationApiKeysConfigKey);
            return AuthenticateResult.Fail("Invalid API key");
        }

        // 2. Session token from Cookie, Authorization header, or SignalR access_token query parameter.
        // A database-backed automation key ("Bearer hmd_auto_...") is not a session: it is
        // authenticated by AutomationApiKeyHandler on the endpoints that accept it, and must not fall
        // through to the Development administrator here.
        var token = ResolveSessionToken(Request);
        if (token != null && token.StartsWith(AutomationApiKeyDefaults.KeyPrefix, StringComparison.Ordinal))
        {
            return AuthenticateResult.NoResult();
        }
        if (token == null)
        {
            return DevFallbackEnabled ? await DevAdminAsync() : AuthenticateResult.NoResult();
        }

        try
        {
            // 3. Check cache first to prevent per-request database hits (MID-03)
            var cacheKey = SessionCacheKey(token);
            CachedAuthSession? session = null;

            if (_cacheService != null)
            {
                try
                {
                    session = await _cacheService.GetAsync<CachedAuthSession>(cacheKey);
                }
                catch (Exception ex)
                {
                    Logger.LogWarning(ex, "Failed to read session from cache, falling back to DB.");
                }
            }

            if (session == null)
            {
                await using var dbContext = await _dbContextFactory.CreateDbContextAsync();
                session = await dbContext.AuthSessions
                    .Where(s => s.Token == token && s.ExpiresAt > DateTimeOffset.UtcNow)
                    .Select(s => new CachedAuthSession
                    {
                        UserId = s.UserId,
                        Email = s.User.Email,
                        Name = s.User.Name,
                        Role = s.User.Role,
                        Permissions = s.User.Permissions,
                        // The active organization is a session attribute and can outlive the membership
                        // (member removed, organization deleted, row written outside Better-Auth). Only
                        // honour it while the user is still a member, otherwise the tenant scope fails closed.
                        OrgId = s.ActiveOrganizationId != null
                                && dbContext.AuthMembers.Any(m => m.UserId == s.UserId && m.OrganizationId == s.ActiveOrganizationId)
                            ? s.ActiveOrganizationId
                            : null
                    })
                    .FirstOrDefaultAsync();

                if (session != null && _cacheService != null)
                {
                    try
                    {
                        await _cacheService.SetAsync(cacheKey, session, SessionCacheTtl);
                    }
                    catch (Exception ex)
                    {
                        Logger.LogWarning(ex, "Failed to write session to cache.");
                    }
                }
            }

            if (session == null)
            {
                return DevFallbackEnabled
                    ? await DevAdminAsync()
                    : AuthenticateResult.Fail("Invalid or expired session");
            }

            // 4. Create claims
            var claims = new List<Claim>
            {
                new(ClaimTypes.NameIdentifier, session.UserId),
                new(ClaimTypes.Email, session.Email),
                new(ClaimTypes.Name, session.Name),
                new(ClaimTypes.Role, session.Role ?? HeimdallRoles.User)
            };

            if (!string.IsNullOrEmpty(session.OrgId))
            {
                claims.Add(new Claim(TenantScopeMiddleware.OrgClaimType, session.OrgId));
            }

            claims.AddRange(PermissionClaims(session.Permissions));

            return Success(claims);
        }
        catch (Exception ex)
        {
            Logger.LogError(ex, "Error validating session token");
            return DevFallbackEnabled
                ? await DevAdminAsync(ensureProfile: false)
                : AuthenticateResult.Fail("Error validating session token");
        }
    }

    /// <summary>
    /// One <see cref="HeimdallClaimTypes.Permission"/> claim per explicit grant stored (comma-separated)
    /// in <c>auth.user.permissions</c>, e.g. "organizations.manage" for the OrganizationManagement policy.
    /// </summary>
    public static IEnumerable<Claim> PermissionClaims(string? permissions) =>
        (permissions ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.ToLowerInvariant())
            .Distinct()
            .Select(p => new Claim(HeimdallClaimTypes.Permission, p));

    private AuthenticateResult Success(IEnumerable<Claim> claims)
    {
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        return AuthenticateResult.Success(new AuthenticationTicket(principal, Scheme.Name));
    }

    /// <summary>Full-privilege principal used when no valid session is presented in Development / Test.</summary>
    private async Task<AuthenticateResult> DevAdminAsync(bool ensureProfile = true)
    {
        if (ensureProfile)
        {
            try
            {
                await using var dbContext = await _dbContextFactory.CreateDbContextAsync();
                var devUser = await dbContext.AuthUsers.FindAsync(DevAdminUserId);
                if (devUser == null)
                {
                    dbContext.AuthUsers.Add(new AuthUser
                    {
                        Id = DevAdminUserId,
                        Name = "Dev Administrator",
                        Email = "admin@heimdall.local",
                        Role = HeimdallRoles.SystemAdmin
                    });
                    await dbContext.SaveChangesAsync();
                }
            }
            catch (Exception ex)
            {
                // Dev bypass only: authentication still succeeds; FK-bound writes by the dev admin may fail later.
                Logger.LogWarning(ex, "Could not ensure the dev admin user row exists");
            }
        }

        return Success(new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, DevAdminUserId),
            new(ClaimTypes.Email, "admin@heimdall.local"),
            new(ClaimTypes.Name, "Dev Administrator"),
            new(ClaimTypes.Role, HeimdallRoles.Admin),
            new(ClaimTypes.Role, HeimdallRoles.SystemAdmin),
            new(ClaimTypes.Role, HeimdallRoles.Technician),
            new(ClaimTypes.Role, HeimdallRoles.Engineer),
            new(ClaimTypes.Role, HeimdallRoles.LeadEngineer),
            new(ClaimTypes.Role, HeimdallRoles.ControlsEngineer),
            new(TenantScopeMiddleware.OrgClaimType, "Heimdall Root")
        });
    }
}
