using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class InventoryUsageRecordConfiguration : IEntityTypeConfiguration<InventoryUsageRecord>
{
    public void Configure(EntityTypeBuilder<InventoryUsageRecord> builder)
    {
        builder.ToTable("inventory_usage_records");
        builder.HasIndex(e => new { e.InventoryItemId, e.PerformedAt });
        builder.HasIndex(e => e.PerformedAt);
        builder.HasIndex(e => e.OrganizationId);
        // No foreign key: the ledger outlives a deleted item (audit trail).
    }
}
