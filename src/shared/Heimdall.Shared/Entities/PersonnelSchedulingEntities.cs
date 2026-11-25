using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Heimdall.Shared.Entities;

/// <summary>
/// Technician assignment and routing rule entity.
/// Replaces in-memory shadow store.
/// </summary>
[Table("technician_rules", Schema = "backend")]
[Microsoft.EntityFrameworkCore.Index(nameof(OrganizationId))]
public class TechnicianRule
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Owning organisation; null = global (platform-owned, read-only for tenants).</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    [Required]
    [MaxLength(255)]
    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [Required]
    [MaxLength(128)]
    [Column("technician_id")]
    public string TechnicianId { get; set; } = string.Empty;

    [Required]
    [MaxLength(255)]
    [Column("technician_name")]
    public string TechnicianName { get; set; } = string.Empty;

    [MaxLength(255)]
    [Column("technician_email")]
    public string? TechnicianEmail { get; set; }

    [Required]
    [MaxLength(64)]
    [Column("scope_type")]
    public string ScopeType { get; set; } = "technology";

    [Required]
    [MaxLength(128)]
    [Column("target_id")]
    public string TargetId { get; set; } = string.Empty;

    [MaxLength(128)]
    [Column("category_filter")]
    public string? CategoryFilter { get; set; }

    [MaxLength(128)]
    [Column("backup_technician_id")]
    public string? BackupTechnicianId { get; set; }

    [MaxLength(255)]
    [Column("backup_technician_name")]
    public string? BackupTechnicianName { get; set; }

    [MaxLength(64)]
    [Column("assigned_by_role")]
    public string? AssignedByRole { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Shift absence record for technician availability tracking.
/// Replaces in-memory shadow store.
/// </summary>
[Table("shift_absences", Schema = "backend")]
[Microsoft.EntityFrameworkCore.Index(nameof(OrganizationId))]
public class ShiftAbsence
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Owning organisation; null = global (platform-owned, read-only for tenants).</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    [Required]
    [MaxLength(128)]
    [Column("technician_id")]
    public string TechnicianId { get; set; } = string.Empty;

    [Required]
    [MaxLength(255)]
    [Column("technician_name")]
    public string TechnicianName { get; set; } = string.Empty;

    [Required]
    [MaxLength(64)]
    [Column("reason")]
    public string Reason { get; set; } = "Sick";

    [Column("start_date")]
    public DateTimeOffset StartDate { get; set; }

    [Column("end_date")]
    public DateTimeOffset EndDate { get; set; }

    [MaxLength(255)]
    [Column("marked_by")]
    public string MarkedBy { get; set; } = "System";

    [MaxLength(128)]
    [Column("backup_technician_id")]
    public string? BackupTechnicianId { get; set; }

    [MaxLength(255)]
    [Column("backup_technician_name")]
    public string? BackupTechnicianName { get; set; }

    [Column("active")]
    public bool Active { get; set; } = true;
}
