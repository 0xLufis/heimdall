namespace Heimdall.Backend.Api.Dtos;

using System;
using System.Collections.Generic;
using Heimdall.Infrastructure.Security;
using Heimdall.Shared.Entities;

/// <summary>Body of <c>POST api/v1/automation-api-keys</c>.</summary>
public sealed class CreateAutomationApiKeyDto
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    /// <summary>Jira, ServiceNow, Ansible, PowerAutomate or Custom.</summary>
    public string? SystemType { get; set; }
    /// <summary>Requested scopes; empty grants <c>AutomationApiScopes.Default</c> (read, evaluate).</summary>
    public List<string>? Scopes { get; set; }
    /// <summary>
    /// Organization the key acts for. Platform administrators may leave it empty for a key over every
    /// organization; other callers' keys are always bound to their active organization.
    /// </summary>
    public string? OrganizationId { get; set; }
    /// <summary>Lifetime in days; null never expires.</summary>
    public int? ExpiresInDays { get; set; }
}

/// <summary>An automation key without its hash.</summary>
public sealed class AutomationApiKeyDto
{
    public Guid Id { get; init; }
    public string Name { get; init; } = string.Empty;
    public string? Description { get; init; }
    public string SystemType { get; init; } = string.Empty;
    public string KeyPrefix { get; init; } = string.Empty;
    public IReadOnlyList<string> Scopes { get; init; } = Array.Empty<string>();
    public string? OrganizationId { get; init; }
    public string CreatedBy { get; init; } = string.Empty;
    public DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public DateTimeOffset? LastUsedAt { get; init; }
    public DateTimeOffset? RevokedAt { get; init; }
    public string? RevokedBy { get; init; }
    public bool IsActive { get; init; }

    public static AutomationApiKeyDto From(AutomationApiKey key, DateTimeOffset now) => new()
    {
        Id = key.Id,
        Name = key.Name,
        Description = key.Description,
        SystemType = key.SystemType,
        KeyPrefix = key.KeyPrefix,
        Scopes = AutomationApiKeyService.ParseScopes(key.Scopes),
        OrganizationId = key.OrganizationId,
        CreatedBy = key.CreatedBy,
        CreatedAt = key.CreatedAt,
        ExpiresAt = key.ExpiresAt,
        LastUsedAt = key.LastUsedAt,
        RevokedAt = key.RevokedAt,
        RevokedBy = key.RevokedBy,
        IsActive = key.IsActiveAt(now)
    };
}

/// <summary>Response of <c>POST api/v1/automation-api-keys</c>: the raw key is returned this once.</summary>
public sealed class CreatedAutomationApiKeyDto
{
    public AutomationApiKeyDto ApiKey { get; init; } = new();
    public string RawKey { get; init; } = string.Empty;
}

/// <summary>Body of <c>POST api/v1/automation-api-keys/verify</c>.</summary>
public sealed class VerifyAutomationApiKeyDto
{
    public string RawKey { get; set; } = string.Empty;
    public string? RequiredScope { get; set; }
}

/// <summary>Response of <c>POST api/v1/automation-api-keys/verify</c>.</summary>
public sealed class AutomationApiKeyVerificationDto
{
    public bool Valid { get; init; }
    public string Message { get; init; } = string.Empty;
    public AutomationApiKeyDto? Key { get; init; }
}
