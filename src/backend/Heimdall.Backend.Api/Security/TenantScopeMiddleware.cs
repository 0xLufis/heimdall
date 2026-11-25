using Heimdall.Contracts.Security;
using Heimdall.Shared.Data;
using Microsoft.AspNetCore.Authorization;

namespace Heimdall.Backend.Api.Security;

/// <summary>
/// Activates the multi-tenant EF Core global query filters for every authenticated request by
/// setting <see cref="AppDbContext.CurrentOrganizationId"/> on the request-scoped context.
///
/// Before this middleware existed the property was never assigned, so every
/// <c>HasQueryFilter(... CurrentOrganizationId == null || ...)</c> evaluated to "no filter" and
/// all tenants' tickets, inventory, client PCs, audit logs, etc. were visible to every user.
///
/// Rules:
/// <list type="bullet">
///   <item>Platform administrators and the plant director (<see cref="AuthorizationPolicies.PlantWideAccess"/>) stay unscoped.</item>
///   <item>Other authenticated callers are scoped to their <c>OrgId</c> claim.</item>
///   <item>Authenticated non-admins with no <c>OrgId</c> fail closed: they only see global
///   (organization-less) rows, via a sentinel that never matches a real organization.</item>
///   <item>Anonymous requests are left untouched; [Authorize] rejects them before data access,
///   and machine-to-machine endpoints apply their own credential checks.</item>
/// </list>
/// Contexts created through <c>IDbContextFactory&lt;AppDbContext&gt;</c> are NOT covered and must
/// set the property explicitly.
/// </summary>
public sealed class TenantScopeMiddleware
{
    public const string OrgClaimType = "OrgId";
    public const string NoOrganizationSentinel = Heimdall.Shared.Data.TenantWriteScope.NoOrganizationScope;

    /// <summary><see cref="HttpContext.Items"/> key holding the tenant scope resolved for the request.</summary>
    public const string ScopeItemKey = "Heimdall.TenantScope";
    /// <summary>Cache scope of unscoped (platform administrator) requests.</summary>
    public const string UnscopedCacheScope = "all";

    private readonly RequestDelegate _next;

    public TenantScopeMiddleware(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context, AppDbContext db, IAuthorizationService authorization)
    {
        var user = context.User;
        if (user.Identity?.IsAuthenticated == true)
        {
            var scope = await ResolveScopeAsync(user, authorization);
            db.CurrentOrganizationId = scope;
            context.Items[ScopeItemKey] = scope ?? UnscopedCacheScope;
        }

        await _next(context);
    }

    /// <summary>
    /// Qualifies a cache key with the caller's tenant scope. Results of tenant-filtered queries
    /// must be cached per scope: under a shared key the first caller's rows (for example a platform
    /// administrator's unfiltered list) are served to every other tenant until the entry expires.
    /// </summary>
    public static string ScopedCacheKey(HttpContext? context, string key) =>
        $"{key}:tenant:{(context?.Items[ScopeItemKey] as string) ?? UnscopedCacheScope}";

    public static async Task<string?> ResolveScopeAsync(
        System.Security.Claims.ClaimsPrincipal user, IAuthorizationService authorization)
    {
        var isPlatformAdmin =
            (await authorization.AuthorizeAsync(user, AuthorizationPolicies.PlantWideAccess)).Succeeded;
        if (isPlatformAdmin) return null;

        var orgId = user.FindFirst(OrgClaimType)?.Value;
        return string.IsNullOrWhiteSpace(orgId) ? NoOrganizationSentinel : orgId;
    }

    /// <summary>
    /// The session's active organization (the <see cref="OrgClaimType"/> claim the Better-Auth handler sets only while
    /// the user is a member of it), or null. For a platform administrator, who is unscoped, this is the organization
    /// the web app has selected: the value the BFF used to send as <c>X-Organization-Id</c>, which is no longer read.
    /// </summary>
    public static string? SessionOrganization(System.Security.Claims.ClaimsPrincipal? user) =>
        user?.FindFirst(OrgClaimType)?.Value is { } org && !string.IsNullOrWhiteSpace(org) ? org.Trim() : null;

    /// <summary>
    /// The tenant scope this middleware resolved for the request: null for platform administrators and
    /// for requests it did not scope (anonymous), otherwise the organization id or <see cref="NoOrganizationSentinel"/>.
    /// </summary>
    public static string? RequestScope(HttpContext? context) =>
        context?.Items[ScopeItemKey] is string scope && scope != UnscopedCacheScope ? scope : null;
}

/// <summary>
/// Tenant scoping for contexts created through <see cref="IDbContextFactory{TContext}"/> in request code,
/// which <see cref="TenantScopeMiddleware"/> does not reach.
/// </summary>
public static class TenantScopedDbContextFactoryExtensions
{
    /// <summary>
    /// Creates a context whose organization query filters use the request's tenant scope
    /// (<see cref="TenantScopeMiddleware.RequestScope"/>), like the request-scoped <see cref="AppDbContext"/>.
    /// </summary>
    public static async Task<AppDbContext> CreateTenantScopedDbContextAsync(
        this Microsoft.EntityFrameworkCore.IDbContextFactory<AppDbContext> factory, HttpContext? context, CancellationToken cancellationToken = default)
    {
        var db = await factory.CreateDbContextAsync(cancellationToken);
        db.CurrentOrganizationId = TenantScopeMiddleware.RequestScope(context);
        return db;
    }
}
