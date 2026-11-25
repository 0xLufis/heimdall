using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Heimdall.Contracts.Enums;

namespace Heimdall.Shared.Entities;

/// <summary>
/// Universal interface representing any grouping of machines across the industrial hierarchy:
/// Business Unit > Project > Line > Sub-Line > Machine.
/// </summary>
public interface IMachineGroup
{
    Guid Id { get; set; }
    string Name { get; set; }
    string? Description { get; set; }
    MachineGroupType GroupType { get; }
    Guid? ParentId { get; set; }
    List<Guid> GetMachineIds();
    bool MatchesMachine(Machine machine);
}

/// <summary>
/// Represents a Production Station or Operational Machine on the factory floor.
/// First-class Aggregate Root decoupled from inventory items.
/// Implements IMachineGroup to allow direct machine dedication in delegations.
/// </summary>
[Table("stations", Schema = "backend")]
public partial class Machine : BaseInventoryItem, IMachineGroup
{
    [NotMapped]
    public string? PlantId { get; set; }

    /// <summary>A custom, user-defined identifier for the station (e.g., "LINE-A-OP10").</summary>
    [Required, MaxLength(255)]
    public string CustomIdentifier { get; set; } = string.Empty;

    [NotMapped]
    public string? Barcode { get; set; }

    /// <summary>The functional technology / machine type (e.g. "Automatic Optical Inspection", "Gap Filler", "Screwing Station", "Soldering", "Milling", "Fitting", "Pressing", "Manipulator", "Tester Cell", "Painting").</summary>
    public string? MachineType { get; set; }

    /// <summary>Machine operational lifecycle status: active, inactive, maintenance, decommissioned, dismantled.</summary>
    [MaxLength(64)]
    public string Status { get; set; } = "active";

    [NotMapped]
    public string OperationalState { get; set; } = "Idle";

    [NotMapped]
    public string Criticality { get; set; } = "Tier2_Major";

    /// <summary>Documented user justification for decommissioning.</summary>
    public string? DecommissionReason { get; set; }

    /// <summary>Timestamp when the machine was decommissioned.</summary>
    public DateTimeOffset? DecommissionDate { get; set; }

    /// <summary>Disposition of installed parts on decommission (salvage_donor, scrap, retain).</summary>
    [MaxLength(64)]
    public string? DecommissionDisposition { get; set; }

    /// <summary>List of technologies defined by this machine (e.g. ["Welding", "Robotics", "Vision"]).</summary>
    public List<string>? Technologies { get; set; } = new();

    /// <summary>Single Point of Contact (SPOC) name or designated contact for this machine.</summary>
    [MaxLength(255)]
    [Column("spoc")]
    public string? Spoc { get; set; }

    /// <summary>Optional user ID for SPOC.</summary>
    [MaxLength(128)]
    [Column("spoc_user_id")]
    public string? SpocUserId { get; set; }

    /// <summary>Machine Owner (e.g. Lead, Department, or Person who owns this asset).</summary>
    [MaxLength(255)]
    [Column("owner")]
    public string? Owner { get; set; }

    /// <summary>Optional user ID for machine owner.</summary>
    [MaxLength(128)]
    [Column("owner_user_id")]
    public string? OwnerUserId { get; set; }

    /// <summary>Hierarchical group / line envelope identifier (legacy string).</summary>
    public string? GroupId { get; set; }

    /// <summary>Foreign key referencing the parent Sub-Line MachineGroup.</summary>
    [Column("sub_line_group_id")]
    public Guid? SubLineGroupId { get; set; }
    public MachineGroup? SubLineGroup { get; set; }

    /// <summary>Foreign key referencing the parent Line MachineGroup.</summary>
    [Column("line_group_id")]
    public Guid? LineGroupId { get; set; }
    public MachineGroup? LineGroup { get; set; }

    /// <summary>Foreign key referencing the parent Project MachineGroup.</summary>
    [Column("project_group_id")]
    public Guid? ProjectGroupId { get; set; }
    public MachineGroup? ProjectGroup { get; set; }

    /// <summary>Foreign key referencing the parent Business Unit MachineGroup.</summary>
    [Column("business_unit_group_id")]
    public Guid? BusinessUnitGroupId { get; set; }
    public MachineGroup? BusinessUnitGroup { get; set; }

    /// <summary>Hierarchical parent machine ID if this station is part of a larger super-machine, cell, or roundtable.</summary>
    [Column("parent_machine_id")]
    public Guid? ParentMachineId { get; set; }
    public Machine? ParentMachine { get; set; }

    /// <summary>Sub-machines nested under this multi-machine cell or roundtable.</summary>
    public List<Machine> SubMachines { get; set; } = new();

    /// <summary>Station slot index or angular position on a roundtable/dial table (e.g. 1, 2, 3...).</summary>
    [Column("sub_machine_index")]
    public int? SubMachineIndex { get; set; }

    /// <summary>Cell classification: Standard, MultiMachineCell, Roundtable.</summary>
    [MaxLength(64)]
    [Column("cell_type")]
    public string? CellType { get; set; }

    /// <summary>Returns true if this machine is a sub-machine within a cell or roundtable.</summary>
    [NotMapped]
    public bool IsSubMachine => ParentMachineId.HasValue;

    /// <summary>Returns true if this machine is a multi-machine cell or roundtable with child stations.</summary>
    [NotMapped]
    public bool IsCellOrRoundtable => SubMachines.Count > 0 || string.Equals(CellType, "Roundtable", StringComparison.OrdinalIgnoreCase) || string.Equals(CellType, "MultiMachineCell", StringComparison.OrdinalIgnoreCase);

    // IMachineGroup Implementation
    MachineGroupType IMachineGroup.GroupType => MachineGroupType.Machine;
    string? IMachineGroup.Description { get => DisplayName; set => DisplayName = value; }
    Guid? IMachineGroup.ParentId
    {
        get => SubLineGroupId ?? LineGroupId ?? ParentMachineId;
        set => SubLineGroupId = value;
    }
    List<Guid> IMachineGroup.GetMachineIds() => new List<Guid> { Id };
    bool IMachineGroup.MatchesMachine(Machine machine) => machine.Id == Id;

    /// <summary>Foreign key to the active floor plan DXF/SVG.</summary>
    [NotMapped]
    public Guid? FloorPlanId { get; set; }


    /// <summary>The CAD/DXF object handle for mapping this station to a spatial layout.</summary>
    public string? PinnedObjectHandle { get; set; }

    /// <summary>Spatial bounding box and coordinates (JSON).</summary>
    [NotMapped]
    public string? SpatialTransformJson { get; set; }

    /// <summary>Automated system classification tags.</summary>
    [NotMapped]
    public List<string> SystemTags { get; set; } = new();

    /// <summary>User-managed operational tags.</summary>
    [NotMapped]
    public List<string> UserTags { get; set; } = new();

    /// <summary>Dynamic user custom fields (JSON).</summary>
    [NotMapped]
    public string? CustomFieldsJson { get; set; }

    [NotMapped]
    public DateTimeOffset? CommissionedAt { get; set; }
    [NotMapped]
    public DateTimeOffset? DecommissionedAt { get; set; }
    [NotMapped]
    public DateTimeOffset? LastHeartbeatAt { get; set; }
    [NotMapped]
    public DateTimeOffset? LastAuditAt { get; set; }
    [NotMapped]
    public int SchemaVersion { get; set; } = 2;

    /// <summary>Optional identifier for dedicated preferred technician.</summary>
    public string? PreferredTechnicianId { get; set; }

    /// <summary>Optional name of dedicated preferred technician.</summary>
    public string? PreferredTechnicianName { get; set; }

    /// <summary>List of operational component slots installed on this machine.</summary>
    public List<MachineComponent> Components { get; set; } = new();

    /// <summary>List of Client PCs that control or monitor this station.</summary>
    public List<ClientPc> Controllers { get; set; } = new();

    /// <summary>List of StationController junction entries for graph relationships.</summary>
    public List<StationController> StationControllers { get; set; } = new();

    /// <summary>Multiple delegation recipe bindings governing responsibilities across disciplines.</summary>
    public List<MachineDelegationBinding> DelegationBindings { get; set; } = new();

    /// <summary>Maintenance tickets associated with this machine.</summary>
    public List<MaintenanceTicket> MaintenanceTickets { get; set; } = new();

    /// <summary>Operational journal service logs.</summary>
    public List<MachineServiceLog> ServiceLogs { get; set; } = new();
}
