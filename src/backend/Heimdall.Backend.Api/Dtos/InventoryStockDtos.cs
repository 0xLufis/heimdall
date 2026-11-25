namespace Heimdall.Backend.Api.Dtos;

using System;
using Heimdall.Infrastructure.Services;
using Heimdall.Shared.Entities;

/// <summary>Cost center of a stock movement (the BFF's nested <c>costCenter</c> object).</summary>
public sealed class InventoryCostCenterDto
{
    public string? ProdLine { get; set; }
    public string? Project { get; set; }
    public string? Department { get; set; }
    public string? Technician { get; set; }
    public string? Notes { get; set; }
}

/// <summary>
/// Body of the stock movement endpoints (<c>use</c>, <c>restock</c>, <c>serialize</c>, <c>lifecycle</c>
/// under <c>api/v1/inventory/{id}</c>). Cost center fields may be sent flat or as <c>costCenter</c>.
/// </summary>
public sealed class InventoryMovementRequestDto
{
    /// <summary>Units to take out / put back (default 1).</summary>
    public int Quantity { get; set; } = 1;
    public InventoryCostCenterDto? CostCenter { get; set; }
    public string? ProdLine { get; set; }
    public string? Project { get; set; }
    public string? Department { get; set; }
    public string? Technician { get; set; }
    public string? Notes { get; set; }
    public Guid? TicketId { get; set; }
    /// <summary>Machine the part goes into (use, serialize, lifecycle).</summary>
    public Guid? MachineId { get; set; }
    /// <summary>Serial number of the unit split off the bulk stock (serialize).</summary>
    public string? SerialNumber { get; set; }
    /// <summary>
    /// Name of the unit split off the bulk stock (serialize): the item identifier (<c>name</c> of
    /// <c>POST inventory</c>; the BFF's <c>customIdentifier</c>), at most 255 characters. Default: the bulk item's.
    /// </summary>
    public string? Name { get; set; }
    /// <summary>Display name of the unit split off the bulk stock (serialize). Default: the bulk item's.</summary>
    public string? DisplayName { get; set; }
    /// <summary>New lifecycle condition (lifecycle): New, Used, Refurbished, Donor, Obsolete, Scrap.</summary>
    public string? Condition { get; set; }
    /// <summary>Optional new equipment status (lifecycle).</summary>
    public string? EquipmentStatus { get; set; }

    public InventoryUsageContext ToContext(string performedBy) => new(
        performedBy,
        CostCenter?.ProdLine ?? ProdLine,
        CostCenter?.Project ?? Project,
        CostCenter?.Department ?? Department,
        CostCenter?.Technician ?? Technician,
        TicketId,
        MachineId,
        CostCenter?.Notes ?? Notes);
}

/// <summary>Result of a stock movement: the item afterwards, the ledger row and, for serialize, the new unit.</summary>
public sealed class InventoryMovementResultDto
{
    public BaseInventoryItem Item { get; init; } = null!;
    public InventoryUsageRecord Record { get; init; } = null!;
    public BaseInventoryItem? SerializedItem { get; init; }
}
