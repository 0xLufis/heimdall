using System.ComponentModel.DataAnnotations;

namespace Heimdall.Shared.Entities;

/// <summary>
/// A parts supplier of the parts-inventory catalogue (<c>inventory_suppliers</c>), formerly a BFF in-process store.
/// Organization-scoped; null = shared by every organization. <see cref="Key"/> is the catalogue identifier the UI
/// uses (e.g. <c>supp-siemens</c>), unique per organization.
/// </summary>
public class InventorySupplier : ITenantCatalogueEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(255)]
    public string? OrganizationId { get; set; }

    [MaxLength(64)]
    public string Key { get; set; } = string.Empty;

    [MaxLength(255)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(500)]
    public string? Website { get; set; }

    [MaxLength(255)]
    public string? ContactPerson { get; set; }

    [MaxLength(255)]
    public string? Email { get; set; }

    [MaxLength(64)]
    public string? PhoneNumber { get; set; }

    /// <summary>Typical delivery lead time in days.</summary>
    public int? LeadTimeDays { get; set; }

    [MaxLength(500)]
    public string? Address { get; set; }

    [MaxLength(2000)]
    public string? Notes { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// An asset template of the parts inventory (<c>inventory_asset_templates</c>): fixed fields shared by every part
/// instantiated from it, the schema of per-instance fields and the identifier pattern; templates inherit through
/// <see cref="ExtendsTemplateKey"/>. Organization-scoped; null = shared. Distinct from the generic template engine
/// (<see cref="GenericTemplate"/>).
/// </summary>
public class InventoryAssetTemplate : ITenantCatalogueEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(255)]
    public string? OrganizationId { get; set; }

    /// <summary>Catalogue identifier (e.g. <c>tmpl-ipc-controller</c>), unique per organization.</summary>
    [MaxLength(128)]
    public string Key { get; set; } = string.Empty;

    [MaxLength(255)]
    public string Name { get; set; } = string.Empty;

    /// <summary>Hardware or Software.</summary>
    [MaxLength(16)]
    public string TopLevelCategory { get; set; } = "Hardware";

    /// <summary>Key of the parent template in the same organization or the shared catalogue.</summary>
    [MaxLength(128)]
    public string? ExtendsTemplateKey { get; set; }

    /// <summary>Identifier pattern of new instances, e.g. <c>IPC-{number}</c> or <c>{uuid}</c>.</summary>
    [MaxLength(128)]
    public string IdentifierPattern { get; set; } = "AST-{number}";

    public int SequentialCounter { get; set; } = 100;

    [MaxLength(2000)]
    public string Description { get; set; } = string.Empty;

    [MaxLength(64)]
    public string? Icon { get; set; }

    /// <summary>Fixed fields (manufacturer, supplier, category, basePriceEur, specs, defaultOwner) as a JSON object.</summary>
    public string FixedFieldsJson { get; set; } = "{}";

    /// <summary>Per-instance field definitions (key, label, type, unit, options, required ...) as a JSON array.</summary>
    public string InstanceFieldsSchemaJson { get; set; } = "[]";

    public List<string> Tags { get; set; } = new();

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// A machine spare-part policy (<c>inventory_spare_part_policies</c>): how many spares of a part to hold for a
/// machine type, as a fraction of the machines in production with an optional scaled minimum and hard upper bounds
/// (quantity, cost). Organization-scoped; null = shared. On-hand stock and coverage come from the parts inventory.
/// </summary>
public class SparePartPolicy : ITenantCatalogueEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();

    [MaxLength(255)]
    public string? OrganizationId { get; set; }

    /// <summary>Catalogue identifier (e.g. <c>sp-101</c>), unique per organization.</summary>
    [MaxLength(64)]
    public string Key { get; set; } = string.Empty;

    [MaxLength(128)]
    public string MachineId { get; set; } = string.Empty;

    [MaxLength(255)]
    public string MachineName { get; set; } = string.Empty;

    /// <summary>Parts-inventory part the policy stocks.</summary>
    [MaxLength(128)]
    public string PartId { get; set; } = string.Empty;

    [MaxLength(255)]
    public string PartName { get; set; } = string.Empty;

    [MaxLength(128)]
    public string? CustomIdentifier { get; set; }

    /// <summary>Units of the part installed per machine.</summary>
    public int UnitsPerMachine { get; set; } = 1;

    /// <summary>Spares per machine in production (e.g. 0.3333 = one spare per three machines).</summary>
    public double FractionalRatio { get; set; }

    /// <summary>Optional base minimum spare quantity.</summary>
    public double? MinQuantity { get; set; }

    /// <summary>Safety multiplier of <see cref="MinQuantity"/> (default 1.0).</summary>
    public double? MinQuantityScalar { get; set; }

    public int? UpperBoundQuantity { get; set; }

    public decimal? UpperBoundCostEur { get; set; }

    public int ActiveMachinesInProduction { get; set; }

    public decimal UnitPriceEur { get; set; }

    /// <summary>Parts that may replace the part.</summary>
    public List<string> AlternatePartIds { get; set; } = new();

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
