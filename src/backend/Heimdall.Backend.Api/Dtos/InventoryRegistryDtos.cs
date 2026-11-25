namespace Heimdall.Backend.Api.Dtos;

using System;
using System.Collections.Generic;

/// <summary>
/// Query of <c>GET /api/v1/inventory/registry</c>: one page of the parts registry (every inventory item
/// except stations), filtered and sorted in the database. Values are the BFF's page vocabulary.
/// </summary>
public sealed class InventoryRegistryQuery
{
    /// <summary>Rows per page, 1-500 (default 100).</summary>
    public int? Limit { get; set; }

    /// <summary>Opaque keyset cursor from the previous page's <c>nextCursor</c>; it is only valid with the same sort and direction.</summary>
    public string? Cursor { get; set; }

    /// <summary><c>identifier</c> (default), <c>name</c>, <c>manufacturer</c>, <c>location</c>, <c>stock</c> or <c>price</c>.</summary>
    public string? Sort { get; set; }

    /// <summary><c>asc</c> (default) or <c>desc</c>.</summary>
    public string? Dir { get; set; }

    /// <summary>Case-insensitive substring of name, display name, serial number, storage location or manufacturer.</summary>
    public string? Q { get; set; }

    /// <summary><c>hardware</c> or <c>software</c>.</summary>
    public string? Category { get; set; }

    /// <summary><c>serialized</c> or <c>bulk</c> (a facet: the rollups ignore it).</summary>
    public string? TrackingType { get; set; }

    /// <summary><c>optimal</c>, <c>low_stock</c> or <c>out_of_stock</c> (a facet: the rollups ignore it).</summary>
    public string? StockAlert { get; set; }

    /// <summary>Page condition: <c>new</c>, <c>used</c>, <c>donor</c>, <c>obsolete</c> or <c>scrap</c>.</summary>
    public string? Condition { get; set; }

    /// <summary><c>working</c>, <c>in_service</c> or <c>broken</c>.</summary>
    public string? OperationalState { get; set; }

    /// <summary>
    /// Where the item is: <c>in_stock</c> (in storage and not installed on a machine) or <c>in_machine</c>
    /// (installed on a machine, or marked InMachine). Empty: everything, including items under repair in
    /// the workshop, decommissioned or scrapped. A filter, not a facet: the rollups count within it.
    /// </summary>
    public string? Placement { get; set; }
}

/// <summary>One registry row: only what the registry table and cards show (the detail view reads the item).</summary>
public sealed class InventoryRegistryRowDto
{
    public Guid Id { get; set; }
    /// <summary>The item's identifier (<c>BaseInventoryItem.Name</c>).</summary>
    public string Name { get; set; } = string.Empty;
    public string? DisplayName { get; set; }
    /// <summary>Concrete type: HardwareComponent, SoftwareAsset, SoftwareComponent or PcHardware.</summary>
    public string ItemType { get; set; } = string.Empty;
    public bool IsStockItem { get; set; }
    public int? StockQuantity { get; set; }
    public int? MinStockThreshold { get; set; }
    public decimal? CostInHUF { get; set; }
    public string? ManufacturerName { get; set; }
    public string? StorageLocation { get; set; }
    public string? SerialNumber { get; set; }
    public string Condition { get; set; } = string.Empty;
    public string EquipmentStatus { get; set; } = string.Empty;
    public string? Technology { get; set; }
    public Guid? MachineId { get; set; }
    /// <summary>Custom identifier (or name) of the station the item is installed on.</summary>
    public string? MachineLabel { get; set; }
    public string? OrganizationId { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>Counts behind the registry's rollup buttons: the current filter without the stock-alert and tracking-type facets.</summary>
public sealed class InventoryRegistryRollupsDto
{
    public int All { get; set; }
    public int Optimal { get; set; }
    public int LowStock { get; set; }
    public int OutOfStock { get; set; }
    public int Serialized { get; set; }
    public int Bulk { get; set; }
}

/// <summary>Registry-wide figures (every registry item the caller sees, no filter).</summary>
public sealed class InventoryRegistryKpisDto
{
    public int TotalPartsCount { get; set; }
    public int BulkCount { get; set; }
    public int SerializedCount { get; set; }
    public int WorkingCount { get; set; }
    public int InServiceCount { get; set; }
    public int BrokenCount { get; set; }
    public int NewConditionCount { get; set; }
    public int UsedConditionCount { get; set; }
    public int DonorConditionCount { get; set; }
    public int ObsoleteConditionCount { get; set; }
    public int ScrapConditionCount { get; set; }
    public int LowStockAlertCount { get; set; }
    public int OutOfStockAlertCount { get; set; }
    /// <summary>Sum of cost x units on hand (bulk) or cost (serialized), in HUF.</summary>
    public decimal TotalValuationHuf { get; set; }
}

/// <summary>Answer of <c>GET /api/v1/inventory/registry</c>.</summary>
public sealed class InventoryRegistryPageDto
{
    public IReadOnlyList<InventoryRegistryRowDto> Items { get; set; } = Array.Empty<InventoryRegistryRowDto>();
    /// <summary>Cursor of the next page; null on the last page.</summary>
    public string? NextCursor { get; set; }
    /// <summary>Rows matching the whole filter (facets included).</summary>
    public int Total { get; set; }
    public InventoryRegistryRollupsDto Rollups { get; set; } = new();
    public InventoryRegistryKpisDto Kpis { get; set; } = new();
}
