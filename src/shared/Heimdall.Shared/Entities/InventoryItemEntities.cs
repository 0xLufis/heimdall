using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;
using Heimdall.Contracts.Enums;

namespace Heimdall.Shared.Entities;

/// <summary>
/// Represents an engineering team responsible for certain assets.
/// </summary>
public partial class ResponsibleTeam
{
    public Guid Id { get; set; }
    [Required, MaxLength(255)]
    public string Name { get; set; } = string.Empty; // Mechanical, Controls, Vision, Dispensing
    public string? Description { get; set; }
    
    public List<BaseInventoryItem> ManagedItems { get; set; } = new();
}

/// <summary>
/// The base class for all inventory items, following an Object-Oriented Programming (OOP) approach.
/// Provides common attributes such as identity, financial data, and hierarchical relationships.
/// </summary>
public abstract partial class BaseInventoryItem
{
    /// <summary>Unique identifier for the inventory item.</summary>
    public Guid Id { get; set; }

    /// <summary>The name of the asset.</summary>
    [Required, MaxLength(255)]
    public string Name { get; set; } = string.Empty;

    /// <summary>Optional user-friendly display name.</summary>
    public string? DisplayName { get; set; }
    
    /// <summary>Identifier for the organization unit that owns this asset.</summary>
    public string? OrganizationId { get; set; }
    
    /// <summary>The financial cost of the asset in Hungarian Forint (HUF).</summary>
    public decimal? CostInHUF { get; set; }

    /// <summary>The date when the asset was purchased.</summary>
    public DateTimeOffset? PurchaseDate { get; set; }

    /// <summary>The hardware or license serial number.</summary>
    public string? SerialNumber { get; set; }

    /// <summary>The ID of the manufacturer of the asset.</summary>
    public Guid? ManufacturerId { get; set; }
    /// <summary>Navigation property for the manufacturer.</summary>
    public Manufacturer? Manufacturer { get; set; }

    /// <summary>The ID of the supplier of the asset.</summary>
    public Guid? SupplierId { get; set; }
    /// <summary>Navigation property for the supplier.</summary>
    public Supplier? Supplier { get; set; }

    /// <summary>The ID of the Client PC this asset is associated with (e.g., if it is a component of a PC).</summary>
    public Guid? ClientPcId { get; set; }
    /// <summary>Navigation property for the associated Client PC.</summary>
    public ClientPc? ClientPc { get; set; }

    /// <summary>List of engineering teams responsible for this specific asset.</summary>
    public List<ResponsibleTeam> ResponsibleTeams { get; set; } = new();

    /// <summary>The ID of the parent inventory item (for hierarchical tree structures).</summary>
    public Guid? ParentId { get; set; }
    /// <summary>Navigation property for the parent item.</summary>
    public BaseInventoryItem? Parent { get; set; }
    /// <summary>List of child items nested under this asset.</summary>
    public List<BaseInventoryItem> Children { get; set; } = new();

    /// <summary>Flexible JSONB metadata for storing domain-specific attributes (e.g., CPU, RAM, Version).</summary>
    public JsonDocument? Metadata { get; set; }

    /// <summary>Storage shelf, cabinet, or warehouse bin location (e.g. "Shelf B3").</summary>
    [MaxLength(255)]
    public string? StorageLocation { get; set; }

    /// <summary>Equipment lifecycle status: InStorage (spare part in storage), InMachine (installed on a station), UnderRepair, Decommissioned.</summary>
    [MaxLength(50)]
    public string EquipmentStatus { get; set; } = "InStorage";

    /// <summary>The ID of the Machine / Station this piece of equipment is installed on (if EquipmentStatus == InMachine).</summary>
    public Guid? MachineId { get; set; }
    /// <summary>Navigation property to the Machine where this component is installed.</summary>
    public Machine? Machine { get; set; }

    /// <summary>Quantity on hand for bulk stock items (e.g. 9 parts in stock). Null for discrete one-of serialized assets.</summary>
    public int? StockQuantity { get; set; }

    /// <summary>Minimum stock threshold for reorder alerts.</summary>
    public int? MinStockThreshold { get; set; }

    /// <summary>Whether this is a bulk quantity-tracked stock item (true) or a high-value discrete serialized asset (false).</summary>
    public bool IsStockItem { get; set; } = false;

    /// <summary>Industrial technology domain (e.g. Assembly, Test, SMT, Welding, Dispensing, Fastening, Robotics).</summary>
    [MaxLength(100)]
    public string? Technology { get; set; }

    /// <summary>
    /// Lifecycle condition (<c>InventoryConditions</c>: New, Used, Refurbished, Donor, Obsolete, Scrap),
    /// independent of where the part is (<see cref="EquipmentStatus"/>).
    /// </summary>
    [MaxLength(32)]
    public string Condition { get; set; } = "New";

    /// <summary>
    /// Identifier of the item in the system it was imported from (ERP equipment number, BOM position),
    /// the idempotency key of <c>POST inventory/machine-import</c>: unique per organisation for
    /// machines, per machine for their parts. Null for items created in Heimdall.
    /// </summary>
    [MaxLength(200)]
    public string? ExternalId { get; set; }

    /// <summary>
    /// The catalogue template the item was logged from (<see cref="InventoryAssetTemplate.Id"/>, restricted
    /// foreign key): a shared template or one of the item's organisation. A unit serialized off a bulk item
    /// inherits it and is numbered from it. Null for items not logged from a template.
    /// </summary>
    public Guid? TemplateId { get; set; }

    /// <summary>When the item was registered (set by the backend).</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Last change of the item, including stock movements (set by the backend).</summary>
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Helper property for identifying the concrete class name in UI layers.</summary>
    [NotMapped]
    public virtual string ItemType => this.GetType().Name;
}

/// <summary>
/// Represents station-level physical equipment (e.g., Valves, Sensors, Motors).
/// </summary>
[Table("hardware_assets")]
public partial class HardwareComponent : BaseInventoryItem
{
    /// <summary>The hardware revision version.</summary>
    public string? Revision { get; set; }
    /// <summary>The specific manufacturer model number.</summary>
    public string? ModelNumber { get; set; }

    /// <summary>List of software/firmware components associated with this hardware.</summary>
    public List<SoftwareAsset> Firmware { get; set; } = new();
}

/// <summary>
/// Represents logical assets such as PLC Programs, Software Licenses, or Firmware.
/// Contains encrypted sensitive properties such as LicenseKey and discriminator for specialized SW assets.
/// </summary>
[Table("software_assets")]
public partial class SoftwareAsset : BaseInventoryItem
{
    /// <summary>Software asset discriminator: Binary, Runtime, Config, Program, Recipe.</summary>
    public SoftwareAssetType SoftwareType { get; set; } = SoftwareAssetType.Binary;

    /// <summary>The software version string or commit SHA.</summary>
    public string? Version { get; set; }

    /// <summary>Author, engineer, or team responsible for the software asset.</summary>
    [MaxLength(255)]
    public string? Author { get; set; }

    /// <summary>Cryptographic SHA-256 digest of the binary, configuration, or recipe payload.</summary>
    [MaxLength(64)]
    public string? ChecksumSha256 { get; set; }

    /// <summary>Deployment lifecycle status: Active, Staged, Deprecated, Draft.</summary>
    [MaxLength(64)]
    public string Status { get; set; } = "Active";

    /// <summary>The encrypted license key or activation code.</summary>
    public string? LicenseKey { get; set; }

    /// <summary>Type-specific payload JSON for binaries, runtimes, configs, programs, and recipes.</summary>
    public string? SpecificDataJson { get; set; }
}

/// <summary>
/// Subclass / Alias entity for SoftwareAsset for backward compatibility.
/// </summary>
[Table("software_components")]
public partial class SoftwareComponent : SoftwareAsset
{
}

/// <summary>
/// Represents internal components of a Client PC (e.g., RAM sticks, CPUs, Storage Drives).
/// </summary>
[Table("pc_hardware")]
public partial class PcHardware : BaseInventoryItem
{
    /// <summary>The capacity of the component (e.g., "16GB", "1TB").</summary>
    public string? Capacity { get; set; }
    /// <summary>The specific type/standard (e.g., "DDR4", "NVMe").</summary>
    public string? Type { get; set; }
}

/// <summary>
/// Represents a graph edge / connectivity link between two equipment / inventory items.
/// Maps physical or logical network interconnectivity (e.g., OPC UA, EtherNet/IP, PROFINET, Modbus).
/// </summary>
[Table("equipment_interconnects")]
public partial class EquipmentInterconnect
{
    /// <summary>Unique identifier for the interconnect link.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The ID of the source inventory item / equipment.</summary>
    public Guid SourceEquipmentId { get; set; }
    /// <summary>Navigation property for the source equipment.</summary>
    public BaseInventoryItem? SourceEquipment { get; set; }

    /// <summary>The ID of the target inventory item / equipment.</summary>
    public Guid TargetEquipmentId { get; set; }
    /// <summary>Navigation property for the target equipment.</summary>
    public BaseInventoryItem? TargetEquipment { get; set; }

    /// <summary>The interconnection type (e.g., "OPC UA", "PROFINET", "Modbus", "EtherNet/IP", "Serial").</summary>
    public string InterconnectType { get; set; } = "Ethernet";

    /// <summary>Optional connection string or endpoint URL.</summary>
    public string? ConnectionString { get; set; }

    /// <summary>Physical port, tag path, or IP address information.</summary>
    public string? PortOrAddress { get; set; }

    /// <summary>Communication protocol identifier.</summary>
    public string? Protocol { get; set; }

    /// <summary>Operational status of the connection (e.g., "Active", "Inactive", "Degraded").</summary>
    public string? Status { get; set; }

    /// <summary>Flexible JSONB metadata for custom edge properties.</summary>
    public JsonDocument? Metadata { get; set; }

    /// <summary>Timestamp when the interconnect was created.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
