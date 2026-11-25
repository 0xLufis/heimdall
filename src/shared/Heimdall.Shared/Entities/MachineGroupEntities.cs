using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using Heimdall.Contracts.Enums;

namespace Heimdall.Shared.Entities;

/// <summary>
/// Machine Group entity representing line assignments, functional groups, and plant clusters.
/// Implements IMachineGroup across the industrial hierarchy:
/// Business Unit > Project > Line > Sub-Line > Machine.
/// </summary>
[Table("machine_groups", Schema = "backend")]
public class MachineGroup : IMachineGroup
{
    [Key]
    [Column("id")]
    public Guid Id { get; set; } = Guid.NewGuid();

    [Required]
    [MaxLength(255)]
    [Column("name")]
    public string Name { get; set; } = string.Empty;

    [MaxLength(1000)]
    [Column("description")]
    public string? Description { get; set; }

    [Column("parent_id")]
    public Guid? ParentId { get; set; }

    public MachineGroup? Parent { get; set; }
    public List<MachineGroup> Children { get; set; } = new();

    [MaxLength(64)]
    [Column("color")]
    public string? Color { get; set; }

    [MaxLength(64)]
    [Column("icon")]
    public string? Icon { get; set; }

    [MaxLength(128)]
    [Column("lead_engineer_id")]
    public string? LeadEngineerId { get; set; }

    [MaxLength(255)]
    [Column("lead_engineer_name")]
    public string? LeadEngineerName { get; set; }

    /// <summary>JSON array of machine IDs belonging to this group</summary>
    [Column("machine_ids_json")]
    public string MachineIdsJson { get; set; } = "[]";

    /// <summary>JSON array of machine types</summary>
    [Column("machine_types_json")]
    public string? MachineTypesJson { get; set; }

    /// <summary>Type of machine grouping: BusinessUnit, Project, Line, SubLine, Machine, Technological, Customer, Manual.</summary>
    [Column("group_type")]
    public MachineGroupType GroupType { get; set; } = MachineGroupType.Manual;

    /// <summary>Interface contract identifier for Line interfaces (e.g. "CustomerLineInterface", "SubLineInterface").</summary>
    [MaxLength(255)]
    [Column("interface_contract")]
    public string? InterfaceContract { get; set; }

    /// <summary>Target technology key for dynamic technological groups (e.g. "Laser", "Welding", "Robotics").</summary>
    [MaxLength(128)]
    [Column("technology_key")]
    public string? TechnologyKey { get; set; }

    /// <summary>
    /// Organization (Better-Auth <c>auth.organization.id</c>) that owns the group and may change it.
    /// Null: platform-managed (business units, projects, technology fleets spanning organizations).
    /// Scopes writes only - every signed-in user reads every group (no query filter).
    /// </summary>
    [MaxLength(128)]
    [Column("organization_id")]
    public string? OrganizationId { get; set; }

    [Column("created_at")]
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    [Column("updated_at")]
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Explicit memberships for manual machine groups.</summary>
    public List<MachineGroupMembership> Memberships { get; set; } = new();

    /// <summary>Machines directly attached to this line group.</summary>
    [NotMapped]
    public List<Machine> Machines { get; set; } = new();

    public virtual List<Guid> GetMachineIds()
    {
        var result = new List<Guid>();
        if (!string.IsNullOrWhiteSpace(MachineIdsJson))
        {
            try
            {
                result = JsonSerializer.Deserialize<List<Guid>>(MachineIdsJson) ?? new();
            }
            catch (JsonException)
            {
                // Unreadable legacy column: only the membership rows below count.
            }
        }
        if (Memberships != null && Memberships.Count > 0)
        {
            foreach (var m in Memberships)
            {
                if (!result.Contains(m.MachineId))
                    result.Add(m.MachineId);
            }
        }
        return result;
    }

    public virtual bool MatchesMachine(Machine machine)
    {
        if (GetMachineIds().Contains(machine.Id)) return true;
        if (machine.SubLineGroupId == Id) return true;
        if (machine.LineGroupId == Id) return true;
        if (machine.ProjectGroupId == Id) return true;
        if (machine.BusinessUnitGroupId == Id) return true;
        if (GroupType == MachineGroupType.Technological && !string.IsNullOrWhiteSpace(TechnologyKey))
        {
            if (string.Equals(machine.MachineType, TechnologyKey, StringComparison.OrdinalIgnoreCase))
                return true;
            if (machine.Technologies != null && machine.Technologies.Any(t => string.Equals(t, TechnologyKey, StringComparison.OrdinalIgnoreCase)))
                return true;
        }
        return false;
    }
}

/// <summary>
/// Level 1 in hierarchy: Business Unit grouping.
/// Root envelope for a plant operational or market business unit (e.g. Battery Systems, Powertrain, Electronics).
/// Implements IMachineGroup.
/// </summary>
[NotMapped]
public class BusinessUnitMachineGroup : MachineGroup, IMachineGroup
{
    public BusinessUnitMachineGroup()
    {
        GroupType = MachineGroupType.BusinessUnit;
    }

    public string? BusinessUnitCode { get; set; }
    public string? HeadOfBusinessUnit { get; set; }
}

/// <summary>
/// Level 2 in hierarchy: Project grouping.
/// Extends BusinessUnitMachineGroup (extends the previous grouping type).
/// Represents a customer vehicle program or product platform (e.g. Audi PPE, BMW Gen6).
/// </summary>
[NotMapped]
public class ProjectMachineGroup : BusinessUnitMachineGroup
{
    public ProjectMachineGroup()
    {
        GroupType = MachineGroupType.Project;
    }

    public Guid? BusinessUnitId
    {
        get => ParentId;
        set => ParentId = value;
    }

    public string? ProjectCode { get; set; }
    public string? CustomerName { get; set; }
    public DateTimeOffset? SopDate { get; set; }
}

/// <summary>
/// Level 3 in hierarchy: Line grouping.
/// Extends ProjectMachineGroup (extends the previous grouping type).
/// Represents an automated manufacturing assembly line (e.g. Line 06 Module Assembly).
/// </summary>
[NotMapped]
public class LineMachineGroup : ProjectMachineGroup
{
    public LineMachineGroup()
    {
        GroupType = MachineGroupType.Line;
    }

    public Guid? ProjectId
    {
        get => ParentId;
        set => ParentId = value;
    }

    public string? LineCode { get; set; }
    public double? TargetTaktTimeSeconds { get; set; }
}

/// <summary>
/// Level 4 in hierarchy: Sub-Line grouping.
/// Extends LineMachineGroup (extends the previous grouping type).
/// Represents a production stage, automation segment, or cell cluster inside a Line (e.g. Sub-Line A - Cell Infeed & Stacking).
/// </summary>
[NotMapped]
public class SubLineMachineGroup : LineMachineGroup
{
    public SubLineMachineGroup()
    {
        GroupType = MachineGroupType.SubLine;
    }

    public Guid? LineId
    {
        get => ParentId;
        set => ParentId = value;
    }

    public string? SubLineCode { get; set; }
    public int StageSequence { get; set; } = 1;
}

/// <summary>
/// Level 5 in hierarchy: Machine Unit grouping node.
/// Extends SubLineMachineGroup (extends the previous grouping type).
/// Represents a dedicated machine or workstation node inside a Sub-Line.
/// </summary>
[NotMapped]
public class MachineUnitGroup : SubLineMachineGroup
{
    public MachineUnitGroup()
    {
        GroupType = MachineGroupType.Machine;
    }

    public Guid? SubLineId
    {
        get => ParentId;
        set => ParentId = value;
    }

    public Guid? TargetMachineId { get; set; }
}
