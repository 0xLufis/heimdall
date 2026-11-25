using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Heimdall.Infrastructure.Services;

/// <summary>
/// Stock movements and lifecycle changes of inventory items, each written together with its
/// <see cref="InventoryUsageRecord"/>. Bulk stock changes are atomic: on PostgreSQL a single
/// conditional <c>UPDATE ... SET stock_quantity = stock_quantity - n WHERE stock_quantity &gt;= n RETURNING</c>,
/// so concurrent takes never lose an update or drive the stock below zero.
/// The item is looked up through the (tenant-filtered) context first: callers only move stock they can see.
/// </summary>
public interface IInventoryStockService
{
    /// <summary>
    /// Takes <paramref name="quantity"/> out of a bulk item, or uses a serialized part (quantity 1: it
    /// becomes Used and, with a machine, installed there; otherwise consumed).
    /// </summary>
    Task<StockOperationResult> ConsumeAsync(Guid itemId, int quantity, InventoryUsageContext context, CancellationToken cancellationToken = default);

    /// <summary>Adds <paramref name="quantity"/> to a bulk item.</summary>
    Task<StockOperationResult> RestockAsync(Guid itemId, int quantity, InventoryUsageContext context, CancellationToken cancellationToken = default);

    /// <summary>
    /// Splits one unit off a bulk item into a new serialized item (copying name, type data,
    /// manufacturer, supplier, technology, organization) with the request's serial number, and its
    /// name / display name when given (written with the unit, not renamed afterwards); the bulk stock
    /// drops by one atomically. The unit keeps the bulk item's template link; without a name, a unit of a
    /// template-linked item is named with the template's next identifier, reserved in the same transaction.
    /// </summary>
    Task<StockOperationResult> SerializeAsync(Guid bulkItemId, SerializedUnitRequest request, InventoryUsageContext context, CancellationToken cancellationToken = default);

    /// <summary>Sets the lifecycle condition (and optionally the equipment status / machine) of an item.</summary>
    Task<StockOperationResult> ChangeLifecycleAsync(Guid itemId, string condition, string? equipmentStatus, InventoryUsageContext context, CancellationToken cancellationToken = default);

    /// <summary>Records an absolute stock correction that was already applied (PUT with a new quantity).</summary>
    void RecordAdjustment(BaseInventoryItem item, int previousQuantity, InventoryUsageContext context);

    /// <summary>Ledger entries (tenant-filtered), newest first.</summary>
    Task<List<InventoryUsageRecord>> GetLedgerAsync(Guid? itemId, DateTimeOffset? from, DateTimeOffset? to, int limit, CancellationToken cancellationToken = default);
}
