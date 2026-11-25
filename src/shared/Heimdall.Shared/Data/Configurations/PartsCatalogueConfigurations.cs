using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

// Parts-inventory catalogues: keys unique per organization (shared entries: one null-organization scope).

internal sealed class InventorySupplierConfiguration : IEntityTypeConfiguration<InventorySupplier>
{
    public void Configure(EntityTypeBuilder<InventorySupplier> builder)
    {
        builder.ToTable("inventory_suppliers");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => new { e.OrganizationId, e.Key }).IsUnique().AreNullsDistinct(false);
    }
}

internal sealed class InventoryAssetTemplateConfiguration : IEntityTypeConfiguration<InventoryAssetTemplate>
{
    public void Configure(EntityTypeBuilder<InventoryAssetTemplate> builder)
    {
        builder.ToTable("inventory_asset_templates");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => new { e.OrganizationId, e.Key }).IsUnique().AreNullsDistinct(false);
        JsonStringListMapping.Configure(builder, nameof(InventoryAssetTemplate.Tags));
        builder.Property(e => e.FixedFieldsJson).HasColumnType("jsonb");
        builder.Property(e => e.InstanceFieldsSchemaJson).HasColumnType("jsonb");
    }
}

internal sealed class SparePartPolicyConfiguration : IEntityTypeConfiguration<SparePartPolicy>
{
    public void Configure(EntityTypeBuilder<SparePartPolicy> builder)
    {
        builder.ToTable("inventory_spare_part_policies");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => new { e.OrganizationId, e.Key }).IsUnique().AreNullsDistinct(false);
        builder.HasIndex(e => e.PartId);
        builder.Property(e => e.UpperBoundCostEur).HasPrecision(18, 2);
        builder.Property(e => e.UnitPriceEur).HasPrecision(18, 2);
        JsonStringListMapping.Configure(builder, nameof(SparePartPolicy.AlternatePartIds));
    }
}
