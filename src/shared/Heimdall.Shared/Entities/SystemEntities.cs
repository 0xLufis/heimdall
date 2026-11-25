using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Heimdall.Shared.Entities;

/// <summary>
/// System-wide master settings and governance parameters.
/// </summary>
[Table("system_settings")]
public class SystemSetting
{
    [Key]
    [MaxLength(100)]
    public string Key { get; set; } = string.Empty; // e.g. "AgentMasterTemplate", "AuthPolicy", "OpcUaConfig"
    
    [Required]
    public string ValueJson { get; set; } = "{}";
    
    [MaxLength(50)]
    public string Category { get; set; } = "General"; // Auth, Integrations, Certificates, AgentMaster
    
    [MaxLength(100)]
    public string UpdatedBy { get; set; } = "system";
    
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Tracks database schema milestones and data definition versions.
/// </summary>
[Table("schema_version_manifest")]
public class SchemaVersionManifest
{
    public Guid Id { get; set; } = Guid.NewGuid();
    
    [Required, MaxLength(50)]
    public string SchemaVersion { get; set; } = "1.0.0";
    
    [Required, MaxLength(255)]
    public string MigrationName { get; set; } = string.Empty;
    
    public DateTimeOffset AppliedAt { get; set; } = DateTimeOffset.UtcNow;
    public string Description { get; set; } = string.Empty;
}

/// <summary>
/// Immutable audit log capturing user mutations, administrative actions, and configuration changes.
/// Satisfies TISAX ISA 5.1 and NIS2 Article 21 auditability requirements.
/// </summary>
[Table("audit_logs")]
public class AuditLog
{
    public Guid Id { get; set; } = Guid.NewGuid();
    
    /// <summary>User ID or system identity that performed the action.</summary>
    [Required, MaxLength(128)]
    public string UserId { get; set; } = "system";

    /// <summary>Username or display name of the actor.</summary>
    [MaxLength(255)]
    public string? UserName { get; set; }

    /// <summary>Action performed (e.g., "CREATE", "UPDATE", "DELETE", "CONFIG_CHANGE", "ROLE_ASSIGN").</summary>
    [Required, MaxLength(64)]
    public string Action { get; set; } = string.Empty;

    /// <summary>Target entity type or domain module (e.g., "InventoryItem", "SystemSetting", "ClientCertificate").</summary>
    [Required, MaxLength(128)]
    public string EntityType { get; set; } = string.Empty;

    /// <summary>Identifier of the targeted entity.</summary>
    [MaxLength(128)]
    public string? EntityId { get; set; }

    /// <summary>Previous state or payload diff before mutation (JSON).</summary>
    public string? OldValuesJson { get; set; }

    /// <summary>New state or payload after mutation (JSON).</summary>
    public string? NewValuesJson { get; set; }

    /// <summary>Client IP address or network origin.</summary>
    [MaxLength(64)]
    public string? IpAddress { get; set; }

    /// <summary>Optional organization or plant floor boundary.</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    /// <summary>UTC timestamp when the change occurred.</summary>
    public DateTimeOffset Timestamp { get; set; } = DateTimeOffset.UtcNow;
}
