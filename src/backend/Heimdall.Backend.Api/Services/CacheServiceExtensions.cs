namespace Heimdall.Backend.Api.Services;

using Heimdall.Backend.Api.Security;
using Microsoft.AspNetCore.Http;

/// <summary>Key helpers combining cache namespaces with the caller's tenant scope.</summary>
public static class CacheServiceExtensions
{
    /// <summary>
    /// Key for a result of a tenant-filtered query: namespaced (invalidated with the namespace) and
    /// qualified with the request's tenant scope, so one tenant is never served another's rows.
    /// </summary>
    public static Task<string> TenantKeyAsync(this ICacheService cache, HttpContext? context, string cacheNamespace, string key)
        => cache.NamespacedKeyAsync(cacheNamespace, TenantScopeMiddleware.ScopedCacheKey(context, key));
}
