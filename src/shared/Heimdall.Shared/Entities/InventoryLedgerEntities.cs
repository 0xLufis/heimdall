namespace Heimdall.Shared.Entities;

using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

/// <summary>
/// One stock movement or lifecycle change of an inventory item (the inventory usage ledger): who took
/// how much, for which cost center, ticket or machine, and the stock level afterwards. Written by
/// <c>InventoryStockService</c> together with the change itself; never updated.
/// </summary>
[Table("inventory_usage_records")]
public class InventoryUsageRecord
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The item whose stock or lifecycle changed.</summary>
    public Guid InventoryItemId { get; set; }

    /// <summary>Organization of the item at the time of the movement (tenant filter).</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    /// <summary><c>InventoryMovementKinds</c>: Consume, Restock, Adjust, Serialize, Lifecycle.</summary>
    [Required, MaxLength(32)]
    public string Kind { get; set; } = string.Empty;

    /// <summary>Signed stock change (negative = taken out); 0 for lifecycle changes of serialized parts.</summary>
    public int QuantityDelta { get; set; }

    /// <summary>Stock level after the movement; null for serialized parts.</summary>
    public int? QuantityAfter { get; set; }

    /// <summary>For a serialize movement: the serialized item split off the bulk stock.</summary>
    public Guid? SerializedItemId { get; set; }

    /// <summary>Condition after a lifecycle change.</summary>
    [MaxLength(32)]
    public string? Condition { get; set; }

    [MaxLength(128)]
    public string? ProductionLine { get; set; }

    [MaxLength(128)]
    public string? Project { get; set; }

    [MaxLength(128)]
    public string? Department { get; set; }

    /// <summary>Technician named by the caller (who physically took the part).</summary>
    [MaxLength(255)]
    public string? Technician { get; set; }

    public Guid? TicketId { get; set; }

    public Guid? MachineId { get; set; }

    [MaxLength(1000)]
    public string? Notes { get; set; }

    /// <summary>Authenticated user who recorded the movement.</summary>
    [Required, MaxLength(255)]
    public string PerformedBy { get; set; } = "system";

    public DateTimeOffset PerformedAt { get; set; } = DateTimeOffset.UtcNow;
}
