using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;

namespace Heimdall.Backend.Api.Services;

/// <summary>
/// Hybrid L1 (Memory) + L2 (Redis Distributed) caching service with graceful offline fallback.
/// Group invalidation uses namespace generations (<see cref="NamespacedKeyAsync"/>): a generation
/// token per namespace lives in L2 (and briefly in L1), and invalidating a namespace writes a new
/// token, so every instance stops reading the old entries without scanning Redis for keys.
/// </summary>
public class CacheService : ICacheService
{
    private readonly IDistributedCache _distributedCache;
    private readonly IMemoryCache _memoryCache;
    private readonly ILogger<CacheService> _logger;

    /// <summary>Prefix of the generation-token entries.</summary>
    private const string NamespaceTokenPrefix = "cache-ns:";

    /// <summary>
    /// How long an instance trusts its L1 copy of a namespace token. Bounds how long another instance
    /// may serve entries of a namespace this instance invalidated.
    /// </summary>
    private static readonly TimeSpan NamespaceTokenL1Lifetime = TimeSpan.FromSeconds(2);

    /// <summary>Lifetime of a token in L2; longer than any entry TTL, renewed on every invalidation.</summary>
    private static readonly TimeSpan NamespaceTokenL2Lifetime = TimeSpan.FromDays(1);

    /// <summary>Last token this process knew per namespace: the generation used while L2 is unreachable.</summary>
    private static readonly ConcurrentDictionary<string, string> LocalNamespaceTokens = new();

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        ReferenceHandler = ReferenceHandler.IgnoreCycles,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public CacheService(
        IDistributedCache distributedCache,
        IMemoryCache memoryCache,
        ILogger<CacheService> logger)
    {
        _distributedCache = distributedCache;
        _memoryCache = memoryCache;
        _logger = logger;
    }

    public async Task<T?> GetAsync<T>(string key)
    {
        if (string.IsNullOrEmpty(key)) return default;

        // 1. Try L1 Memory Cache
        if (_memoryCache.TryGetValue(key, out var cachedVal))
        {
            if (cachedVal is T typedVal) return typedVal;
            if (cachedVal is string strVal)
            {
                try
                {
                    return JsonSerializer.Deserialize<T>(strVal, JsonOptions);
                }
                catch (JsonException)
                {
                    // A stale entry of another shape: treated as a miss, the L2/source value replaces it.
                }
            }
        }

        // 2. Try L2 Distributed Cache (Redis)
        try
        {
            var data = await _distributedCache.GetStringAsync(key);
            if (!string.IsNullOrEmpty(data))
            {
                var deserialized = JsonSerializer.Deserialize<T>(data, JsonOptions);
                if (deserialized != null)
                {
                    // Populate L1 cache with short sliding window
                    _memoryCache.Set(key, deserialized, TimeSpan.FromMinutes(1));
                    return deserialized;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Redis L2 Cache unavailable for key '{Key}': {Message}. Continuing with L1 fallback.", key, ex.Message);
        }

        return default;
    }

    // Track payload hashes for Redis write diffing (STAB-003)
    private static readonly ConcurrentDictionary<string, string> PayloadHashes = new();

    public async Task SetAsync<T>(string key, T value, TimeSpan? absoluteExpiration = null, TimeSpan? slidingExpiration = null)
    {
        if (string.IsNullOrEmpty(key) || value == null) return;

        var absExp = absoluteExpiration ?? TimeSpan.FromMinutes(15);

        // 1. Set L1 Memory Cache
        var memOptions = new MemoryCacheEntryOptions
        {
            AbsoluteExpirationRelativeToNow = absExp,
            SlidingExpiration = slidingExpiration
        };
        _memoryCache.Set(key, value, memOptions);

        // 2. Set L2 Distributed Cache (Redis) with SHA-256 write diffing (STAB-003)
        try
        {
            var json = JsonSerializer.Serialize(value, JsonOptions);
            using var sha = System.Security.Cryptography.SHA256.Create();
            var hashBytes = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(json));
            var hash = Convert.ToHexString(hashBytes);

            if (PayloadHashes.TryGetValue(key, out var prevHash) && prevHash == hash)
            {
                // Payload hash is unchanged; skip redundant Redis serialization and network write
                return;
            }

            var distOptions = new DistributedCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = absExp,
                SlidingExpiration = slidingExpiration
            };
            await _distributedCache.SetStringAsync(key, json, distOptions);
            PayloadHashes[key] = hash;
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Redis L2 Cache unavailable to store key '{Key}': {Message}. Retained in L1.", key, ex.Message);
        }
    }

    public async Task<T> GetOrSetAsync<T>(string key, Func<Task<T>> factory, TimeSpan? expiration = null)
    {
        var existing = await GetAsync<T>(key);
        if (existing != null && !EqualityComparer<T>.Default.Equals(existing, default))
        {
            return existing;
        }

        var result = await factory();
        if (result != null)
        {
            await SetAsync(key, result, expiration);
        }
        return result;
    }

    public async Task RemoveAsync(string key)
    {
        if (string.IsNullOrEmpty(key)) return;

        _memoryCache.Remove(key);
        PayloadHashes.TryRemove(key, out _);

        try
        {
            await _distributedCache.RemoveAsync(key);
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Redis L2 Cache unavailable to remove key '{Key}': {Message}", key, ex.Message);
        }
    }

    public async Task<string> NamespacedKeyAsync(string cacheNamespace, string key)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheNamespace);
        string token = await GetNamespaceTokenAsync(cacheNamespace);
        return $"{cacheNamespace}@{token}:{key}";
    }

    public async Task InvalidateNamespaceAsync(string cacheNamespace)
    {
        ArgumentException.ThrowIfNullOrEmpty(cacheNamespace);
        await WriteNamespaceTokenAsync(cacheNamespace, NewToken());
    }

    private static string NewToken() => Guid.NewGuid().ToString("N")[..12];

    private async Task<string> GetNamespaceTokenAsync(string cacheNamespace)
    {
        string tokenKey = NamespaceTokenPrefix + cacheNamespace;
        if (_memoryCache.TryGetValue(tokenKey, out string? cached) && !string.IsNullOrEmpty(cached))
        {
            return cached;
        }

        try
        {
            string? stored = await _distributedCache.GetStringAsync(tokenKey);
            if (!string.IsNullOrEmpty(stored))
            {
                _memoryCache.Set(tokenKey, stored, NamespaceTokenL1Lifetime);
                return stored;
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Redis L2 Cache unavailable for namespace '{Namespace}': {Message}. Using the local generation.", cacheNamespace, ex.Message);
            string local = LocalNamespaceTokens.GetOrAdd(cacheNamespace, _ => NewToken());
            _memoryCache.Set(tokenKey, local, NamespaceTokenL1Lifetime);
            return local;
        }

        // No generation yet (or L2 down): start one. Two instances racing here only cost a cache miss.
        string token = NewToken();
        await WriteNamespaceTokenAsync(cacheNamespace, token);
        return token;
    }

    private async Task WriteNamespaceTokenAsync(string cacheNamespace, string token)
    {
        string tokenKey = NamespaceTokenPrefix + cacheNamespace;
        LocalNamespaceTokens[cacheNamespace] = token;
        _memoryCache.Set(tokenKey, token, NamespaceTokenL1Lifetime);
        try
        {
            await _distributedCache.SetStringAsync(tokenKey, token,
                new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = NamespaceTokenL2Lifetime });
        }
        catch (Exception ex)
        {
            _logger.LogWarning("Redis L2 Cache unavailable to store namespace '{Namespace}' generation: {Message}. Invalidation is local to this instance.", cacheNamespace, ex.Message);
        }
    }
}
