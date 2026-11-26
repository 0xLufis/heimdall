namespace Heimdall.Infrastructure.Services;

using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

/// <summary>Lifecycle conditions of an inventory item (<see cref="BaseInventoryItem.Condition"/>).</summary>
public static class InventoryConditions
{
    public const string New = "New";
    public const string Used = "Used";
    public const string Refurbished = "Refurbished";
    public const string Donor = "Donor";
    public const string Obsolete = "Obsolete";
    public const string Scrap = "Scrap";

    public static readonly string[] All = { New, Used, Refurbished, Donor, Obsolete, Scrap };

    /// <summary>The canonical spelling of <paramref name="value"/>, or null when it is no condition.</summary>
    public static string? Normalize(string? value) =>
        All.FirstOrDefault(c => string.Equals(c, value?.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>Kinds of <see cref="InventoryUsageRecord"/>.</summary>
public static class InventoryMovementKinds
{
    public const string Consume = "Consume";
    public const string Restock = "Restock";
    public const string Adjust = "Adjust";
    public const string Serialize = "Serialize";
    public const string Lifecycle = "Lifecycle";
}

/// <summary>Equipment statuses the stock service writes.</summary>
public static class InventoryEquipmentStatuses
{
    public const string InStorage = "InStorage";
    public const string InMachine = "InMachine";
    public const string Consumed = "Consumed";
    public const string Decommissioned = "Decommissioned";
}

/// <summary>Who / what a movement is booked against (all optional except the performer).</summary>
public sealed record InventoryUsageContext(
    string PerformedBy,
    string? ProductionLine = null,
    string? Project = null,
    string? Department = null,
    string? Technician = null,
    Guid? TicketId = null,
    Guid? MachineId = null,
    string? Notes = null);

/// <summary>
/// The unit split off a bulk item by <see cref="IInventoryStockService.SerializeAsync"/>: its serial number
/// and, optionally, its name (the item identifier, e.g. <c>IPC-0042</c>) and display name. Without them the
/// unit takes the bulk item's.
/// </summary>
public sealed record SerializedUnitRequest(string SerialNumber, string? Name = null, string? DisplayName = null)
{
    /// <summary>Longest serial number, name and display name.</summary>
    public const int MaxTextLength = 255;
}

/// <summary>Outcome of a stock operation.</summary>
public enum StockOperationStatus
{
    Succeeded,
    NotFound,
    InsufficientStock,
    InvalidRequest
}

/// <summary>Result of an <see cref="IInventoryStockService"/> operation.</summary>
public sealed record StockOperationResult(
    StockOperationStatus Status,
    string? Message = null,
    BaseInventoryItem? Item = null,
    InventoryUsageRecord? Record = null,
    BaseInventoryItem? SerializedItem = null)
{
    public bool Succeeded => Status == StockOperationStatus.Succeeded;
}

/// <inheritdoc cref="IInventoryStockService"/>
public sealed class InventoryStockService : IInventoryStockService
{
    /// <summary>Largest quantity one movement may move.</summary>
    public const int MaxQuantityPerMovement = 1_000_000;

    /// <summary>Longest ledger page.</summary>
    public const int MaxLedgerPage = 1000;

    /// <summary>Serializes read-modify-write on providers without SQL (the in-memory test provider).</summary>
    private static readonly SemaphoreSlim NonRelationalGate = new(1, 1);

    private readonly AppDbContext _context;
    private readonly TimeProvider _clock;
    private readonly IAssetTemplateNumbering _numbering;

    public InventoryStockService(AppDbContext context, TimeProvider? clock = null, IAssetTemplateNumbering? numbering = null)
    {
        _context = context;
        _clock = clock ?? TimeProvider.System;
        _numbering = numbering ?? new AssetTemplateNumbering(context);
    }

    public async Task<StockOperationResult> ConsumeAsync(Guid itemId, int quantity, InventoryUsageContext context, CancellationToken cancellationToken = default)
    {
        if (quantity < 1 || quantity > MaxQuantityPerMovement)
        {
            return new StockOperationResult(StockOperationStatus.InvalidRequest, $"quantity must be between 1 and {MaxQuantityPerMovement}.");
        }
        var item = await _context.InventoryItems.FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);
        if (item == null || item is Machine) return new StockOperationResult(StockOperationStatus.NotFound, "Inventory item not found.");
        // Global (organisation-less) stock is read-only for tenants (review r9 A-5).
        Heimdall.Shared.Data.TenantWriteScope.EnsureMayChange(_context, item.OrganizationId);

        if (!item.IsStockItem)
        {
            if (quantity != 1) return new StockOperationResult(StockOperationStatus.InvalidRequest, "A serialized part is used one at a time.");
            if (item.EquipmentStatus is InventoryEquipmentStatuses.Consumed or InventoryEquipmentStatuses.Decommissioned
                || item.Condition == InventoryConditions.Scrap)
            {
                return new StockOperationResult(StockOperationStatus.InsufficientStock, $"The part is not available (status {item.EquipmentStatus}, condition {item.Condition}).");
            }
            var now = _clock.GetUtcNow();
            item.Condition = InventoryConditions.Used;
            item.EquipmentStatus = context.MachineId.HasValue ? InventoryEquipmentStatuses.InMachine : InventoryEquipmentStatuses.Consumed;
            if (context.MachineId.HasValue) item.MachineId = context.MachineId;
            item.UpdatedAt = now;
            var record = Record(item, InventoryMovementKinds.Consume, -1, null, context, now);
            record.Condition = item.Condition;
            _context.InventoryUsageRecords.Add(record);
            await _context.SaveChangesAsync(cancellationToken);
            return new StockOperationResult(StockOperationStatus.Succeeded, Item: item, Record: record);
        }

        return await MoveBulkAsync(item, -quantity, InventoryMovementKinds.Consume, context, null, cancellationToken);
    }

    public async Task<StockOperationResult> RestockAsync(Guid itemId, int quantity, InventoryUsageContext context, CancellationToken cancellationToken = default)
    {
        if (quantity < 1 || quantity > MaxQuantityPerMovement)
        {
            return new StockOperationResult(StockOperationStatus.InvalidRequest, $"quantity must be between 1 and {MaxQuantityPerMovement}.");
        }
        var item = await _context.InventoryItems.FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);
        if (item == null || item is Machine) return new StockOperationResult(StockOperationStatus.NotFound, "Inventory item not found.");
        // Global (organisation-less) stock is read-only for tenants (review r9 A-5).
        Heimdall.Shared.Data.TenantWriteScope.EnsureMayChange(_context, item.OrganizationId);
        if (!item.IsStockItem) return new StockOperationResult(StockOperationStatus.InvalidRequest, "Only bulk stock items can be restocked.");
        return await MoveBulkAsync(item, quantity, InventoryMovementKinds.Restock, context, null, cancellationToken);
    }

    public async Task<StockOperationResult> SerializeAsync(Guid bulkItemId, SerializedUnitRequest request, InventoryUsageContext context, CancellationToken cancellationToken = default)
    {
        var serialNumber = request.SerialNumber?.Trim() ?? string.Empty;
        if (serialNumber.Length == 0 || serialNumber.Length > SerializedUnitRequest.MaxTextLength)
        {
            return new StockOperationResult(StockOperationStatus.InvalidRequest, $"serialNumber is required (at most {SerializedUnitRequest.MaxTextLength} characters).");
        }
        var name = OptionalText(request.Name);
        var displayName = OptionalText(request.DisplayName);
        if (name is { Length: > SerializedUnitRequest.MaxTextLength } || displayName is { Length: > SerializedUnitRequest.MaxTextLength })
        {
            return new StockOperationResult(StockOperationStatus.InvalidRequest, $"name and displayName are at most {SerializedUnitRequest.MaxTextLength} characters.");
        }
        if ((name ?? string.Empty).Any(char.IsControl) || (displayName ?? string.Empty).Any(char.IsControl))
        {
            return new StockOperationResult(StockOperationStatus.InvalidRequest, "name and displayName must not contain control characters.");
        }
        var bulk = await _context.InventoryItems.FirstOrDefaultAsync(i => i.Id == bulkItemId, cancellationToken);
        if (bulk == null || bulk is Machine) return new StockOperationResult(StockOperationStatus.NotFound, "Inventory item not found.");
        // Global (organisation-less) stock is read-only for tenants (review r9 A-5).
        Heimdall.Shared.Data.TenantWriteScope.EnsureMayChange(_context, bulk.OrganizationId);
        if (!bulk.IsStockItem) return new StockOperationResult(StockOperationStatus.InvalidRequest, "Only bulk stock items can be serialized.");

        var now = _clock.GetUtcNow();
        var unit = CloneAsSerialized(bulk, serialNumber, context, now);
        if (unit == null) return new StockOperationResult(StockOperationStatus.InvalidRequest, $"Items of type {bulk.ItemType} cannot be serialized.");
        // Named in the same insert as the split: no follow-up rename that could fail on its own.
        if (name != null) unit.Name = name;
        if (displayName != null) unit.DisplayName = displayName;
        _context.InventoryItems.Add(unit);
        // A unit of a template-linked bulk item without its own name gets the template's next identifier,
        // reserved inside the split's transaction once the stock is taken (no gap when the stock is short).
        Func<CancellationToken, Task>? numberUnit = name == null && unit.TemplateId is { } templateId
            ? async ct => { if (await _numbering.ReserveAsync(templateId, ct) is { } reserved) unit.Name = reserved.Identifier; }
        : null;
        return await MoveBulkAsync(bulk, -1, InventoryMovementKinds.Serialize, context, unit, cancellationToken, numberUnit);
    }

    public async Task<StockOperationResult> ChangeLifecycleAsync(Guid itemId, string condition, string? equipmentStatus, InventoryUsageContext context, CancellationToken cancellationToken = default)
    {
        var normalized = InventoryConditions.Normalize(condition);
        if (normalized == null)
        {
            return new StockOperationResult(StockOperationStatus.InvalidRequest, $"condition must be one of {string.Join(", ", InventoryConditions.All)}.");
        }
        if (equipmentStatus != null && (equipmentStatus.Trim().Length == 0 || equipmentStatus.Length > 50))
        {
            return new StockOperationResult(StockOperationStatus.InvalidRequest, "equipmentStatus must be 1-50 characters.");
        }
        var item = await _context.InventoryItems.FirstOrDefaultAsync(i => i.Id == itemId, cancellationToken);
        if (item == null || item is Machine) return new StockOperationResult(StockOperationStatus.NotFound, "Inventory item not found.");
        // Global (organisation-less) stock is read-only for tenants (review r9 A-5).
        Heimdall.Shared.Data.TenantWriteScope.EnsureMayChange(_context, item.OrganizationId);

        var now = _clock.GetUtcNow();
        item.Condition = normalized;
        if (equipmentStatus != null) item.EquipmentStatus = equipmentStatus.Trim();
        else if (normalized is InventoryConditions.Scrap or InventoryConditions.Obsolete) item.EquipmentStatus = InventoryEquipmentStatuses.Decommissioned;
        if (context.MachineId.HasValue) item.MachineId = context.MachineId;
        item.UpdatedAt = now;
        var record = Record(item, InventoryMovementKinds.Lifecycle, 0, item.IsStockItem ? item.StockQuantity : null, context, now);
        record.Condition = normalized;
        _context.InventoryUsageRecords.Add(record);
        await _context.SaveChangesAsync(cancellationToken);
        return new StockOperationResult(StockOperationStatus.Succeeded, Item: item, Record: record);
    }

    public void RecordAdjustment(BaseInventoryItem item, int previousQuantity, InventoryUsageContext context)
    {
        var now = _clock.GetUtcNow();
        _context.InventoryUsageRecords.Add(Record(item, InventoryMovementKinds.Adjust, (item.StockQuantity ?? 0) - previousQuantity, item.StockQuantity, context, now));
    }

    public async Task<List<InventoryUsageRecord>> GetLedgerAsync(Guid? itemId, DateTimeOffset? from, DateTimeOffset? to, int limit, CancellationToken cancellationToken = default)
    {
        var query = _context.InventoryUsageRecords.AsNoTracking();
        if (itemId.HasValue) query = query.Where(r => r.InventoryItemId == itemId.Value);
        if (from.HasValue) query = query.Where(r => r.PerformedAt >= from.Value);
        if (to.HasValue) query = query.Where(r => r.PerformedAt < to.Value);
        return await query.OrderByDescending(r => r.PerformedAt).Take(Math.Clamp(limit, 1, MaxLedgerPage)).ToListAsync(cancellationToken);
    }

    /// <summary>
    /// Applies <paramref name="delta"/> to a bulk item's stock and writes the ledger row (and a
    /// serialized unit, when given) in one transaction. A take that would go below zero changes nothing.
    /// </summary>
    private async Task<StockOperationResult> MoveBulkAsync(BaseInventoryItem item, int delta, string kind, InventoryUsageContext context,
        BaseInventoryItem? serializedUnit, CancellationToken cancellationToken, Func<CancellationToken, Task>? beforeSave = null)
    {
        var now = _clock.GetUtcNow();
        int? after;
        if (_context.Database.IsRelational())
        {
            await using var transaction = await _context.Database.BeginTransactionAsync(cancellationToken);
            after = await ApplyDeltaSqlAsync(item.Id, delta, now, cancellationToken);
            if (after == null)
            {
                await transaction.RollbackAsync(cancellationToken);
                if (serializedUnit != null) _context.Entry(serializedUnit).State = EntityState.Detached;
                return Insufficient(item);
            }
            // The row was changed in SQL: refresh the tracked copy without marking it modified.
            var entry = _context.Entry(item);
            entry.Property(i => i.StockQuantity).CurrentValue = after;
            entry.Property(i => i.StockQuantity).OriginalValue = after;
            entry.Property(i => i.UpdatedAt).CurrentValue = now;
            entry.Property(i => i.UpdatedAt).OriginalValue = now;

            if (beforeSave != null) await beforeSave(cancellationToken);
            var record = Record(item, kind, delta, after, context, now);
            record.SerializedItemId = serializedUnit?.Id;
            _context.InventoryUsageRecords.Add(record);
            await _context.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return new StockOperationResult(StockOperationStatus.Succeeded, Item: item, Record: record, SerializedItem: serializedUnit);
        }

        await NonRelationalGate.WaitAsync(cancellationToken);
        try
        {
            await _context.Entry(item).ReloadAsync(cancellationToken);
            var current = item.StockQuantity ?? 0;
            if (current + delta < 0)
            {
                if (serializedUnit != null) _context.Entry(serializedUnit).State = EntityState.Detached;
                return Insufficient(item);
            }
            after = current + delta;
            item.StockQuantity = after;
            item.UpdatedAt = now;
            if (beforeSave != null) await beforeSave(cancellationToken);
            var record = Record(item, kind, delta, after, context, now);
            record.SerializedItemId = serializedUnit?.Id;
            _context.InventoryUsageRecords.Add(record);
            await _context.SaveChangesAsync(cancellationToken);
            return new StockOperationResult(StockOperationStatus.Succeeded, Item: item, Record: record, SerializedItem: serializedUnit);
        }
        finally
        {
            NonRelationalGate.Release();
        }
    }

    private static StockOperationResult Insufficient(BaseInventoryItem item) =>
        new(StockOperationStatus.InsufficientStock, $"Not enough stock of '{item.DisplayName ?? item.Name}'.", item);

    /// <summary>
    /// The single conditional UPDATE: the new stock level, or null when the row is no bulk item or
    /// would go below zero. Table and column names come from the EF model.
    /// </summary>
    private async Task<int?> ApplyDeltaSqlAsync(Guid itemId, int delta, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var entityType = _context.Model.FindEntityType(typeof(BaseInventoryItem))!;
        var table = StoreObjectIdentifier.Table(entityType.GetTableName()!, entityType.GetSchema());
        string Column(string property) => entityType.FindProperty(property)!.GetColumnName(table)!;
        var qualifiedTable = table.Schema == null ? $"\"{table.Name}\"" : $"\"{table.Schema}\".\"{table.Name}\"";
        var stock = Column(nameof(BaseInventoryItem.StockQuantity));

        // {0} = delta, {1} = now, {2} = id: EF Core turns the placeholders into parameters.
        var sql = $"UPDATE {qualifiedTable} SET \"{stock}\" = COALESCE(\"{stock}\", 0) + {{0}}, \"{Column(nameof(BaseInventoryItem.UpdatedAt))}\" = {{1}} " +
                  $"WHERE \"{Column(nameof(BaseInventoryItem.Id))}\" = {{2}} AND \"{Column(nameof(BaseInventoryItem.IsStockItem))}\" " +
                  $"AND COALESCE(\"{stock}\", 0) + {{0}} >= 0 RETURNING \"{stock}\" AS \"Value\"";
        var rows = await _context.Database.SqlQueryRaw<int>(sql, delta, now, itemId).ToListAsync(cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    private static BaseInventoryItem? CloneAsSerialized(BaseInventoryItem bulk, string serialNumber, InventoryUsageContext context, DateTimeOffset now)
    {
        BaseInventoryItem? unit = bulk switch
        {
            HardwareComponent h => new HardwareComponent { Revision = h.Revision, ModelNumber = h.ModelNumber },
            PcHardware p => new PcHardware { Capacity = p.Capacity, Type = p.Type },
            SoftwareAsset => null,
            _ => null
        };
        if (unit == null) return null;
        unit.Id = Guid.NewGuid();
        unit.Name = bulk.Name;
        unit.DisplayName = bulk.DisplayName;
        unit.OrganizationId = bulk.OrganizationId;
        unit.CostInHUF = bulk.CostInHUF;
        unit.ManufacturerId = bulk.ManufacturerId;
        unit.SupplierId = bulk.SupplierId;
        unit.Technology = bulk.Technology;
        unit.TemplateId = bulk.TemplateId;
        unit.StorageLocation = bulk.StorageLocation;
        unit.SerialNumber = serialNumber;
        unit.IsStockItem = false;
        unit.StockQuantity = null;
        unit.MinStockThreshold = null;
        unit.Condition = InventoryConditions.New;
        unit.EquipmentStatus = context.MachineId.HasValue ? InventoryEquipmentStatuses.InMachine : InventoryEquipmentStatuses.InStorage;
        unit.MachineId = context.MachineId;
        unit.CreatedAt = now;
        unit.UpdatedAt = now;
        return unit;
    }

    private static string? OptionalText(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static InventoryUsageRecord Record(BaseInventoryItem item, string kind, int delta, int? after, InventoryUsageContext context, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        InventoryItemId = item.Id,
        OrganizationId = item.OrganizationId,
        Kind = kind,
        QuantityDelta = delta,
        QuantityAfter = after,
        ProductionLine = Trim(context.ProductionLine, 128),
        Project = Trim(context.Project, 128),
        Department = Trim(context.Department, 128),
        Technician = Trim(context.Technician, 255),
        TicketId = context.TicketId,
        MachineId = context.MachineId,
        Notes = Trim(context.Notes, 1000),
        PerformedBy = Trim(context.PerformedBy, 255) ?? "system",
        PerformedAt = now
    };

    private static string? Trim(string? value, int max) =>
        string.IsNullOrWhiteSpace(value) ? null : Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(value.Trim(), max);
}
