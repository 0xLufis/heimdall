using System.Security.Cryptography;
using System.Text;
using App.Contracts.Security;
using App.Shared.Data;
using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace App.Infrastructure.Security;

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
