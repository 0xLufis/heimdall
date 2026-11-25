namespace Heimdall.Shared.Entities;

using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

/// <summary>
/// API key of an outside IT system (ServiceNow, Jira Service Management, Ansible, ...) calling the
/// automation endpoints (<c>api/v1/automation/*</c>). Only the SHA-256 hash of the key is stored; the
/// raw key is shown once when it is created. Keys are scoped (<see cref="Scopes"/>) and, unless a
/// platform administrator created them without one, bound to one organization.
/// </summary>
[Table("automation_api_keys")]
public class AutomationApiKey
{
    public const int NameMaxLength = 128;
    public const int ScopesMaxLength = 512;

    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Display name, e.g. "ServiceNow ITSM - Access Request Automation".</summary>
    [Required, MaxLength(NameMaxLength)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(1000)]
    public string? Description { get; set; }

    /// <summary>Calling system (Jira, ServiceNow, Ansible, PowerAutomate, Custom); informational.</summary>
    [Required, MaxLength(32)]
    public string SystemType { get; set; } = "Custom";

    /// <summary>Non-secret start and end of the key for recognising it in lists ("hmd_auto_9a2f1c...3b2c").</summary>
    [Required, MaxLength(32)]
    public string KeyPrefix { get; set; } = string.Empty;

    /// <summary>Lower-case hex SHA-256 of the raw key (unique).</summary>
    [Required, MaxLength(64)]
    public string KeyHash { get; set; } = string.Empty;

    /// <summary>Space-separated granted scopes (<c>AutomationApiScopes</c>).</summary>
    [Required, MaxLength(ScopesMaxLength)]
    public string Scopes { get; set; } = string.Empty;

    /// <summary>Organization the key acts for; null only for keys created by a platform administrator.</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    /// <summary>User id of the administrator who created the key.</summary>
    [Required, MaxLength(128)]
    public string CreatedBy { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>After this instant the key is rejected; null never expires.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>Last successful authentication (updated at most once per minute).</summary>
    public DateTimeOffset? LastUsedAt { get; set; }

    /// <summary>Set when the key was revoked; a revoked key is rejected and cannot be reactivated.</summary>
    public DateTimeOffset? RevokedAt { get; set; }

    [MaxLength(128)]
    public string? RevokedBy { get; set; }

    /// <summary>True while the key is neither revoked nor expired at <paramref name="now"/>.</summary>
    public bool IsActiveAt(DateTimeOffset now) => RevokedAt == null && (ExpiresAt == null || ExpiresAt > now);
}
