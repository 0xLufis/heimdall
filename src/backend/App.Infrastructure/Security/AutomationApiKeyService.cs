namespace App.Infrastructure.Security;

using System.Security.Cryptography;
using System.Text;
using App.Contracts.Security;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;

/// <summary>Input for <see cref="IAutomationApiKeyService.CreateAsync"/>.</summary>
public sealed record AutomationApiKeyCreateRequest(
    string Name,
    string? Description,
    string? SystemType,
    IReadOnlyCollection<string>? Scopes,
    string? OrganizationId,
    DateTimeOffset? ExpiresAt,
    string CreatedBy);

/// <summary>A freshly created key: the stored record and the raw key, which is never retrievable again.</summary>
public sealed record CreatedAutomationApiKey(AutomationApiKey Key, string RawKey);

/// <summary>Issues, lists, revokes and validates outside IT automation API keys (<see cref="AutomationApiKey"/>).</summary>
public interface IAutomationApiKeyService
{
    /// <summary>Creates a key. Throws <see cref="ArgumentException"/> on an empty name or an unknown scope.</summary>
    Task<CreatedAutomationApiKey> CreateAsync(AutomationApiKeyCreateRequest request, CancellationToken cancellationToken = default);

    /// <summary>
    /// Keys visible in <paramref name="organizationScope"/> (null: every key; otherwise that
    /// organization's keys only), newest first, revoked ones included.
    /// </summary>
    Task<IReadOnlyList<AutomationApiKey>> ListAsync(string? organizationScope, CancellationToken cancellationToken = default);

    /// <summary>Revokes a key visible in <paramref name="organizationScope"/>; false when there is none.</summary>
    Task<bool> RevokeAsync(Guid id, string revokedBy, string? organizationScope, CancellationToken cancellationToken = default);

    /// <summary>
    /// The active key matching <paramref name="rawKey"/>, or null. Records the use (throttled to
    /// <see cref="AutomationApiKeyService.LastUsedResolution"/>).
    /// </summary>
    Task<AutomationApiKey?> ValidateAsync(string rawKey, CancellationToken cancellationToken = default);
}

/// <inheritdoc cref="IAutomationApiKeyService"/>
public sealed class AutomationApiKeyService : IAutomationApiKeyService
{
    /// <summary>Random bytes per key (hex encoded after <see cref="AutomationApiKeyDefaults.KeyPrefix"/>): 192 bits.</summary>
    public const int SecretBytes = 24;
    /// <summary>Characters of the key kept at either end of <see cref="AutomationApiKey.KeyPrefix"/>.</summary>
    private const int DisplayHeadLength = 16;
    private const int DisplayTailLength = 4;
    /// <summary><see cref="AutomationApiKey.LastUsedAt"/> is written at most this often per key.</summary>
    public static readonly TimeSpan LastUsedResolution = TimeSpan.FromMinutes(1);

    private readonly IDbContextFactory<AppDbContext> _dbContextFactory;
    private readonly TimeProvider _clock;

    public AutomationApiKeyService(IDbContextFactory<AppDbContext> dbContextFactory, TimeProvider? clock = null)
    {
        _dbContextFactory = dbContextFactory;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>Lower-case hex SHA-256 of the trimmed key; keys carry 192 random bits, so a fast hash suffices.</summary>
    public static string HashKey(string rawKey) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(rawKey.Trim())));

    /// <summary>Splits a stored space-separated scope string.</summary>
    public static IReadOnlyList<string> ParseScopes(string? scopes) =>
        (scopes ?? string.Empty).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    public async Task<CreatedAutomationApiKey> CreateAsync(AutomationApiKeyCreateRequest request, CancellationToken cancellationToken = default)
    {
        var name = request.Name?.Trim() ?? string.Empty;
        if (name.Length == 0 || name.Length > AutomationApiKey.NameMaxLength)
        {
            throw new ArgumentException($"Name is required (at most {AutomationApiKey.NameMaxLength} characters).", nameof(request));
        }

        var scopes = (request.Scopes is { Count: > 0 } ? request.Scopes : AutomationApiScopes.Default)
            .Select(s => s.Trim().ToLowerInvariant())
            .Where(s => s.Length > 0)
            .Distinct()
            .ToList();
        var unknown = scopes.Where(s => !AutomationApiScopes.All.Contains(s)).ToList();
        if (unknown.Count > 0)
        {
            throw new ArgumentException($"Unknown scope(s): {string.Join(", ", unknown)}. Valid: {string.Join(", ", AutomationApiScopes.All)}.", nameof(request));
        }

        var now = _clock.GetUtcNow();
        if (request.ExpiresAt is { } expiresAt && expiresAt <= now)
        {
            throw new ArgumentException("ExpiresAt must lie in the future.", nameof(request));
        }

        var rawKey = AutomationApiKeyDefaults.KeyPrefix + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(SecretBytes));
        var key = new AutomationApiKey
        {
            Name = name,
            Description = string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim(),
            SystemType = string.IsNullOrWhiteSpace(request.SystemType) ? "Custom" : request.SystemType.Trim(),
            KeyPrefix = $"{rawKey[..DisplayHeadLength]}...{rawKey[^DisplayTailLength..]}",
            KeyHash = HashKey(rawKey),
            Scopes = string.Join(' ', scopes),
            OrganizationId = string.IsNullOrWhiteSpace(request.OrganizationId) ? null : request.OrganizationId,
            CreatedBy = request.CreatedBy,
            CreatedAt = now,
            ExpiresAt = request.ExpiresAt
        };

        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        db.AutomationApiKeys.Add(key);
        await db.SaveChangesAsync(cancellationToken);
        return new CreatedAutomationApiKey(key, rawKey);
    }

    public async Task<IReadOnlyList<AutomationApiKey>> ListAsync(string? organizationScope, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        return await Visible(db, organizationScope).AsNoTracking()
            .OrderByDescending(k => k.CreatedAt)
            .ToListAsync(cancellationToken);
    }

    public async Task<bool> RevokeAsync(Guid id, string revokedBy, string? organizationScope, CancellationToken cancellationToken = default)
    {
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var key = await Visible(db, organizationScope).FirstOrDefaultAsync(k => k.Id == id, cancellationToken);
        if (key == null) return false;
        if (key.RevokedAt == null)
        {
            key.RevokedAt = _clock.GetUtcNow();
            key.RevokedBy = revokedBy;
            await db.SaveChangesAsync(cancellationToken);
        }
        return true;
    }

    public async Task<AutomationApiKey?> ValidateAsync(string rawKey, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(rawKey) || !rawKey.Trim().StartsWith(AutomationApiKeyDefaults.KeyPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var hash = HashKey(rawKey);
        await using var db = await _dbContextFactory.CreateDbContextAsync(cancellationToken);
        var key = await db.AutomationApiKeys.FirstOrDefaultAsync(k => k.KeyHash == hash, cancellationToken);
        var now = _clock.GetUtcNow();
        if (key == null || !key.IsActiveAt(now)) return null;

        if (key.LastUsedAt == null || now - key.LastUsedAt.Value >= LastUsedResolution)
        {
            key.LastUsedAt = now;
            await db.SaveChangesAsync(cancellationToken);
        }
        return key;
    }

    private static IQueryable<AutomationApiKey> Visible(AppDbContext db, string? organizationScope) =>
        organizationScope == null
            ? db.AutomationApiKeys
            : db.AutomationApiKeys.Where(k => k.OrganizationId == organizationScope);
}
