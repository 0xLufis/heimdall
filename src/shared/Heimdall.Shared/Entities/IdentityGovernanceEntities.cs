using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Heimdall.Shared.Entities;

/// <summary>
/// Maps Active Directory and Microsoft Entra ID Security Groups to Heimdall roles and tenant boundaries.
/// </summary>
[Table("security_group_mappings")]
public class SecurityGroupMapping
{
    public Guid Id { get; set; } = Guid.NewGuid();
    
    /// <summary>Identity provider identifier (EntraID, ActiveDirectory, LDAP, OIDC).</summary>
    [Required, MaxLength(100)]
    public string IdentityProvider { get; set; } = "EntraID";
    
    /// <summary>Group Object ID, SID, or Distinguished Name.</summary>
    [Required, MaxLength(255)]
    public string GroupIdentifier { get; set; } = string.Empty;
    
    /// <summary>Human-readable display name (e.g., "OT Controls Engineers").</summary>
    [Required, MaxLength(255)]
    public string DisplayName { get; set; } = string.Empty;
    
    /// <summary>Mapped Heimdall role (admin, system_admin, lead_engineer, engineer, technician, operator).</summary>
    [Required, MaxLength(100)]
    public string MappedRole { get; set; } = "engineer";
    
    /// <summary>Optional organization/plant floor assignment.</summary>
    public string? OrganizationId { get; set; }
    
    /// <summary>Whether this mapping rule is active.</summary>
    public bool IsEnabled { get; set; } = true;

    /// <summary>Change or request ticket that authorised the mapping (e.g. "CHG0030192", "JIRA-4819").</summary>
    [MaxLength(128)]
    public string? SourceTicketId { get; set; }

    /// <summary>System the mapping came from ("Heimdall UI", "ServiceNow", the automation key's system type).</summary>
    [MaxLength(64)]
    public string? SourceSystem { get; set; }

    /// <summary>Who requested the mapping (as reported by the source system).</summary>
    [MaxLength(255)]
    public string? RequestedBy { get; set; }

    /// <summary>Who approved the mapping (as reported by the source system).</summary>
    [MaxLength(255)]
    public string? ApprovedBy { get; set; }

    /// <summary>Business justification.</summary>
    [MaxLength(1000)]
    public string? Reason { get; set; }
    
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Organizational Unit governance rule approved by IT Administrators.
/// Governs whether an Active Directory / Entra OU is approved for read-only discovery or read-write ingestion in Heimdall.
/// </summary>
[Table("ad_ou_governances")]
public class AdOuGovernance
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    [Column("ou_path")]
    [MaxLength(256)]
    public string OuPath { get; set; } = string.Empty;

    /// <summary>
    /// Organization the approval belongs to; null = a global approval by a platform administrator. A tenant's own
    /// approval of the same OU takes precedence over the global one for that tenant.
    /// </summary>
    [Column("organization_id")]
    [MaxLength(255)]
    public string? OrganizationId { get; set; }

    [Required]
    [Column("access_level")]
    [MaxLength(32)]
    public string AccessLevel { get; set; } = "read_only"; // "read_write", "read_only", "unapproved"

    [Column("is_approved")]
    public bool IsApproved { get; set; } = false;

    [Column("approved_by")]
    [MaxLength(128)]
    public string? ApprovedBy { get; set; }

    [Column("approved_at")]
    public DateTimeOffset? ApprovedAt { get; set; }

    [Column("notes")]
    [MaxLength(512)]
    public string? Notes { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
