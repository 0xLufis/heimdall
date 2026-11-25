namespace Heimdall.Backend.Api.Services.Inventory;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Backend.Api.Dtos;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

/// <inheritdoc />
public sealed class InventoryRegistryService : IInventoryRegistryService
{
    /// <summary>Rows per page without <c>limit</c>.</summary>
    public const int DefaultLimit = 100;
    /// <summary>Largest page a caller may ask for.</summary>
    public const int MaxLimit = 500;
    /// <summary>Longest search text used (longer input is cut).</summary>
    public const int MaxSearchLength = 200;

    /// <summary>Sort keys, in the BFF's vocabulary.</summary>
    public static readonly IReadOnlyList<string> SortKeys = new[] { "identifier", "name", "manufacturer", "location", "stock", "price" };

    private const string StatusInStorage = "InStorage";
    private const string StatusInMachine = "InMachine";
    private const string StatusUnderRepair = "UnderRepair";
    private const string StatusDecommissioned = "Decommissioned";
    private const string StatusScrapped = "Scrapped";

    /// <summary>Lower-case backend conditions (<c>InventoryConditions</c>); rows with another value read as new / used by status.</summary>
    private static readonly string[] KnownConditions = { "new", "used", "refurbished", "donor", "obsolete", "scrap" };

    // Reached through reflection so the keyset predicate is an expression tree EF translates
    // (string.Compare -> a < b in SQL with the column's collation, Guid.CompareTo -> uuid comparison);
    // the culture / ordinal analyzers do not apply to SQL comparisons.
    private static readonly MethodInfo StringCompare = typeof(string).GetMethod(nameof(string.Compare), new[] { typeof(string), typeof(string) })!;
    private static readonly MethodInfo GuidCompareTo = typeof(Guid).GetMethod(nameof(Guid.CompareTo), new[] { typeof(Guid) })!;

    private readonly AppDbContext _db;
    private readonly bool _isNpgsql;

    public InventoryRegistryService(AppDbContext db)
    {
        _db = db;
        _isNpgsql = db.Database.IsNpgsql();
    }

    /// <inheritdoc />
    public async Task<InventoryRegistryPageDto> GetPageAsync(InventoryRegistryQuery query, CancellationToken cancellationToken = default)
    {
        var sort = string.IsNullOrWhiteSpace(query.Sort) ? "identifier" : query.Sort.Trim().ToLowerInvariant();
        if (!SortKeys.Contains(sort)) throw new InventoryRegistryQueryException($"Unknown sort '{query.Sort}'.");
        var dir = string.IsNullOrWhiteSpace(query.Dir) ? "asc" : query.Dir.Trim().ToLowerInvariant();
        if (dir is not ("asc" or "desc")) throw new InventoryRegistryQueryException($"Unknown direction '{query.Dir}'.");
        var descending = dir == "desc";
        var limit = Math.Clamp(query.Limit ?? DefaultLimit, 1, MaxLimit);
        var cursor = string.IsNullOrWhiteSpace(query.Cursor) ? null : InventoryRegistryCursor.Decode(query.Cursor.Trim(), sort, descending);

        // Stations are inventory rows too, but they belong to the machines page.
        IQueryable<BaseInventoryItem> registry = _db.InventoryItems.AsNoTracking().Where(e => !(e is Machine));
        var withoutFacets = ApplySearch(ApplyFilters(registry, query), query.Q);
        var filtered = ApplyFacets(withoutFacets, query);

        var total = await filtered.CountAsync(cancellationToken);
        var rollups = await RollupsAsync(withoutFacets, cancellationToken);
        var kpis = await KpisAsync(registry, cancellationToken);

        var rows = await PageAsync(filtered, sort, descending, cursor, limit + 1, cancellationToken);
        string? nextCursor = null;
        if (rows.Count > limit)
        {
            rows.RemoveAt(rows.Count - 1);
            var last = rows[^1];
            nextCursor = new InventoryRegistryCursor(sort, descending, KeyOf(last, sort), last.Id).Encode();
        }

        return new InventoryRegistryPageDto { Items = rows, NextCursor = nextCursor, Total = total, Rollups = rollups, Kpis = kpis };
    }

    private static IQueryable<BaseInventoryItem> ApplyFilters(IQueryable<BaseInventoryItem> items, InventoryRegistryQuery query)
    {
        switch (Normalize(query.Category))
        {
            case null: break;
            case "software": items = items.Where(e => e is SoftwareAsset); break;
            case "hardware": items = items.Where(e => !(e is SoftwareAsset)); break;
            default: throw new InventoryRegistryQueryException($"Unknown category '{query.Category}'.");
        }

        switch (Normalize(query.Condition))
        {
            case null: break;
            case "new":
                items = items.Where(e => e.Condition.ToLower() == "new"
                    || (!KnownConditions.Contains(e.Condition.ToLower()) && (e.EquipmentStatus == StatusInStorage || e.EquipmentStatus == "")));
                break;
            case "used":
                items = items.Where(e => e.Condition.ToLower() == "used" || e.Condition.ToLower() == "refurbished"
                    || (!KnownConditions.Contains(e.Condition.ToLower()) && e.EquipmentStatus != StatusInStorage && e.EquipmentStatus != ""));
                break;
            case "donor" or "obsolete" or "scrap":
                var condition = Normalize(query.Condition)!;
                items = items.Where(e => e.Condition.ToLower() == condition);
                break;
            default: throw new InventoryRegistryQueryException($"Unknown condition '{query.Condition}'.");
        }

        switch (Normalize(query.OperationalState))
        {
            case null: break;
            case "in_service": items = items.Where(e => e.EquipmentStatus == StatusUnderRepair); break;
            case "broken": items = items.Where(e => e.EquipmentStatus == StatusDecommissioned || e.EquipmentStatus == StatusScrapped); break;
            case "working":
                items = items.Where(e => e.EquipmentStatus != StatusUnderRepair && e.EquipmentStatus != StatusDecommissioned && e.EquipmentStatus != StatusScrapped);
                break;
            // The page has an "evaluation" state the backend does not model: nothing is in it.
            case "evaluation": items = items.Where(e => false); break;
            default: throw new InventoryRegistryQueryException($"Unknown operational state '{query.OperationalState}'.");
        }

        // An item linked to a machine is in that machine whatever its status says (seed and imported data
        // have InMachine rows without a machine and machine-linked rows under repair). An empty status reads
        // as storage, as for the condition above.
        switch (Normalize(query.Placement))
        {
            case null: break;
            case "in_stock":
                items = items.Where(e => e.MachineId == null && (e.EquipmentStatus == StatusInStorage || e.EquipmentStatus == ""));
                break;
            case "in_machine": items = items.Where(e => e.MachineId != null || e.EquipmentStatus == StatusInMachine); break;
            default: throw new InventoryRegistryQueryException($"Unknown placement '{query.Placement}'.");
        }
        return items;
    }

    /// <summary>The facets the rollup buttons stand for: tracking type and stock alert.</summary>
    private static IQueryable<BaseInventoryItem> ApplyFacets(IQueryable<BaseInventoryItem> items, InventoryRegistryQuery query)
    {
        switch (Normalize(query.TrackingType))
        {
            case null: break;
            case "bulk": items = items.Where(e => e.IsStockItem); break;
            case "serialized": items = items.Where(e => !e.IsStockItem); break;
            default: throw new InventoryRegistryQueryException($"Unknown tracking type '{query.TrackingType}'.");
        }

        switch (Normalize(query.StockAlert))
        {
            case null: break;
            case "out_of_stock": items = items.Where(e => e.IsStockItem && (e.StockQuantity ?? 0) <= 0); break;
            case "low_stock":
                items = items.Where(e => e.IsStockItem && (e.StockQuantity ?? 0) > 0 && (e.StockQuantity ?? 0) <= (e.MinStockThreshold ?? 0));
                break;
            case "optimal": items = items.Where(e => !e.IsStockItem || (e.StockQuantity ?? 0) > (e.MinStockThreshold ?? 0)); break;
            default: throw new InventoryRegistryQueryException($"Unknown stock alert '{query.StockAlert}'.");
        }
        return items;
    }

    private IQueryable<BaseInventoryItem> ApplySearch(IQueryable<BaseInventoryItem> items, string? q)
    {
        var text = (q ?? string.Empty).Trim();
        if (text.Length == 0) return items;
        text = Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(text, MaxSearchLength);

        if (_isNpgsql)
        {
            // ILIKE: served by the pg_trgm GIN indexes on name, display name, serial number and storage location.
            var pattern = "%" + text.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%";
            return items.Where(e =>
                EF.Functions.ILike(e.Name, pattern, "\\")
                || (e.DisplayName != null && EF.Functions.ILike(e.DisplayName, pattern, "\\"))
                || (e.SerialNumber != null && EF.Functions.ILike(e.SerialNumber, pattern, "\\"))
                || (e.StorageLocation != null && EF.Functions.ILike(e.StorageLocation, pattern, "\\"))
                || (e.Manufacturer != null && EF.Functions.ILike(e.Manufacturer.Name, pattern, "\\")));
        }

        // Other providers (the in-memory test provider): case-insensitive substring.
        var lower = text.ToLowerInvariant();
        return items.Where(e =>
            e.Name.ToLower().Contains(lower)
            || (e.DisplayName != null && e.DisplayName.ToLower().Contains(lower))
            || (e.SerialNumber != null && e.SerialNumber.ToLower().Contains(lower))
            || (e.StorageLocation != null && e.StorageLocation.ToLower().Contains(lower))
            || (e.Manufacturer != null && e.Manufacturer.Name.ToLower().Contains(lower)));
    }

    private static async Task<InventoryRegistryRollupsDto> RollupsAsync(IQueryable<BaseInventoryItem> items, CancellationToken cancellationToken)
    {
        var counts = await items
            .GroupBy(e => 1)
            .Select(g => new InventoryRegistryRollupsDto
            {
                All = g.Count(),
                Optimal = g.Count(e => !e.IsStockItem || (e.StockQuantity ?? 0) > (e.MinStockThreshold ?? 0)),
                LowStock = g.Count(e => e.IsStockItem && (e.StockQuantity ?? 0) > 0 && (e.StockQuantity ?? 0) <= (e.MinStockThreshold ?? 0)),
                OutOfStock = g.Count(e => e.IsStockItem && (e.StockQuantity ?? 0) <= 0),
                Serialized = g.Count(e => !e.IsStockItem),
                Bulk = g.Count(e => e.IsStockItem)
            })
            .FirstOrDefaultAsync(cancellationToken);
        return counts ?? new InventoryRegistryRollupsDto();
    }

    private static async Task<InventoryRegistryKpisDto> KpisAsync(IQueryable<BaseInventoryItem> items, CancellationToken cancellationToken)
    {
        var kpis = await items
            .GroupBy(e => 1)
            .Select(g => new InventoryRegistryKpisDto
            {
                TotalPartsCount = g.Count(),
                BulkCount = g.Count(e => e.IsStockItem),
                SerializedCount = g.Count(e => !e.IsStockItem),
                WorkingCount = g.Count(e => e.EquipmentStatus != StatusUnderRepair && e.EquipmentStatus != StatusDecommissioned && e.EquipmentStatus != StatusScrapped),
                InServiceCount = g.Count(e => e.EquipmentStatus == StatusUnderRepair),
                BrokenCount = g.Count(e => e.EquipmentStatus == StatusDecommissioned || e.EquipmentStatus == StatusScrapped),
                NewConditionCount = g.Count(e => e.Condition.ToLower() == "new"
                    || (!KnownConditions.Contains(e.Condition.ToLower()) && (e.EquipmentStatus == StatusInStorage || e.EquipmentStatus == ""))),
                UsedConditionCount = g.Count(e => e.Condition.ToLower() == "used" || e.Condition.ToLower() == "refurbished"
                    || (!KnownConditions.Contains(e.Condition.ToLower()) && e.EquipmentStatus != StatusInStorage && e.EquipmentStatus != "")),
                DonorConditionCount = g.Count(e => e.Condition.ToLower() == "donor"),
                ObsoleteConditionCount = g.Count(e => e.Condition.ToLower() == "obsolete"),
                ScrapConditionCount = g.Count(e => e.Condition.ToLower() == "scrap"),
                LowStockAlertCount = g.Count(e => e.IsStockItem && (e.StockQuantity ?? 0) > 0 && (e.StockQuantity ?? 0) <= (e.MinStockThreshold ?? 0)),
                OutOfStockAlertCount = g.Count(e => e.IsStockItem && (e.StockQuantity ?? 0) <= 0),
                TotalValuationHuf = g.Sum(e => e.IsStockItem
                    ? (e.CostInHUF ?? 0m) * ((e.StockQuantity ?? 0) > 0 ? (e.StockQuantity ?? 0) : 0)
                    : (e.CostInHUF ?? 0m))
            })
            .FirstOrDefaultAsync(cancellationToken);
        return kpis ?? new InventoryRegistryKpisDto();
    }

    private static Task<List<InventoryRegistryRowDto>> PageAsync(
        IQueryable<BaseInventoryItem> items, string sort, bool descending, InventoryRegistryCursor? cursor, int take, CancellationToken cancellationToken) =>
        sort switch
        {
            "name" => PageByAsync(items, e => e.DisplayName ?? e.Name, descending, cursor?.Key, cursor, take, cancellationToken),
            "manufacturer" => PageByAsync(items, e => e.Manufacturer == null ? "" : e.Manufacturer.Name, descending, cursor?.Key, cursor, take, cancellationToken),
            "location" => PageByAsync(items, e => e.StorageLocation ?? "", descending, cursor?.Key, cursor, take, cancellationToken),
            "stock" => PageByAsync(items, e => e.IsStockItem ? (e.StockQuantity ?? 0) : 1, descending, cursor is null ? 0 : ParseInt(cursor.Key), cursor, take, cancellationToken),
            "price" => PageByAsync(items, e => e.CostInHUF ?? 0m, descending, cursor is null ? 0m : ParseDecimal(cursor.Key), cursor, take, cancellationToken),
            _ => PageByAsync(items, e => e.Name, descending, cursor?.Key, cursor, take, cancellationToken)
        };

    /// <summary>Ordered by <paramref name="key"/> then id (both in the page's direction), after the cursor's (key, id).</summary>
    private static Task<List<InventoryRegistryRowDto>> PageByAsync<TKey>(
        IQueryable<BaseInventoryItem> items,
        Expression<Func<BaseInventoryItem, TKey>> key,
        bool descending,
        TKey? cursorKey,
        InventoryRegistryCursor? cursor,
        int take,
        CancellationToken cancellationToken)
    {
        if (cursor is not null) items = items.Where(After(key, cursorKey!, cursor.Id, descending));
        var ordered = descending
            ? items.OrderByDescending(key).ThenByDescending(e => e.Id)
            : items.OrderBy(key).ThenBy(e => e.Id);
        return ordered.Take(take).Select(e => new InventoryRegistryRowDto
        {
            Id = e.Id,
            Name = e.Name,
            DisplayName = e.DisplayName,
            ItemType = e is SoftwareComponent ? nameof(SoftwareComponent)
                : e is SoftwareAsset ? nameof(SoftwareAsset)
                : e is PcHardware ? nameof(PcHardware)
                : nameof(HardwareComponent),
            IsStockItem = e.IsStockItem,
            StockQuantity = e.StockQuantity,
            MinStockThreshold = e.MinStockThreshold,
            CostInHUF = e.CostInHUF,
            ManufacturerName = e.Manufacturer == null ? null : e.Manufacturer.Name,
            StorageLocation = e.StorageLocation,
            SerialNumber = e.SerialNumber,
            Condition = e.Condition,
            EquipmentStatus = e.EquipmentStatus,
            Technology = e.Technology,
            MachineId = e.MachineId,
            MachineLabel = e.Machine == null ? null : (e.Machine.CustomIdentifier != "" ? e.Machine.CustomIdentifier : e.Machine.Name),
            OrganizationId = e.OrganizationId,
            CreatedAt = e.CreatedAt,
            UpdatedAt = e.UpdatedAt
        }).ToListAsync(cancellationToken);
    }

    /// <summary><c>key &gt; k OR (key = k AND id &gt; id)</c> (reversed for descending), with k and id as SQL parameters.</summary>
    private static Expression<Func<BaseInventoryItem, bool>> After<TKey>(Expression<Func<BaseInventoryItem, TKey>> key, TKey value, Guid id, bool descending)
    {
        var item = key.Parameters[0];
        // Captured values (member access on a constant closure) become query parameters, so every cursor
        // shares one compiled query instead of one per key value.
        Expression keyValue = Expression.Property(Expression.Constant(new Captured<TKey>(value)), nameof(Captured<TKey>.Value));
        Expression idValue = Expression.Property(Expression.Constant(new Captured<Guid>(id)), nameof(Captured<Guid>.Value));
        var zero = Expression.Constant(0);

        Expression beyond = typeof(TKey) == typeof(string)
            ? Compare(Expression.Call(StringCompare, key.Body, keyValue), zero, descending)
            : Compare(key.Body, keyValue, descending);
        var sameKey = Expression.Equal(key.Body, keyValue);
        var beyondId = Compare(Expression.Call(Expression.Property(item, nameof(BaseInventoryItem.Id)), GuidCompareTo, idValue), zero, descending);
        return Expression.Lambda<Func<BaseInventoryItem, bool>>(Expression.OrElse(beyond, Expression.AndAlso(sameKey, beyondId)), item);
    }

    private static BinaryExpression Compare(Expression left, Expression right, bool descending) =>
        descending ? Expression.LessThan(left, right) : Expression.GreaterThan(left, right);

    /// <summary>The row's sort key, as the matching expression in <see cref="PageAsync"/> computes it.</summary>
    private static string KeyOf(InventoryRegistryRowDto row, string sort) => sort switch
    {
        "name" => row.DisplayName ?? row.Name,
        "manufacturer" => row.ManufacturerName ?? string.Empty,
        "location" => row.StorageLocation ?? string.Empty,
        "stock" => (row.IsStockItem ? row.StockQuantity ?? 0 : 1).ToString(CultureInfo.InvariantCulture),
        "price" => (row.CostInHUF ?? 0m).ToString(CultureInfo.InvariantCulture),
        _ => row.Name
    };

    private static int ParseInt(string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : throw new InventoryRegistryQueryException("The cursor is not valid.");

    private static decimal ParseDecimal(string value) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var parsed) ? parsed : throw new InventoryRegistryQueryException("The cursor is not valid.");

    private static string? Normalize(string? value) =>
        string.IsNullOrWhiteSpace(value) || string.Equals(value.Trim(), "all", StringComparison.OrdinalIgnoreCase) ? null : value.Trim().ToLowerInvariant();

    private sealed class Captured<T>(T value)
    {
        public T Value { get; } = value;
    }
}
