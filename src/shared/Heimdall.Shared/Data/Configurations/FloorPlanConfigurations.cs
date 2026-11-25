using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class FloorPlanConfiguration : IEntityTypeConfiguration<FloorPlan>
{
    public void Configure(EntityTypeBuilder<FloorPlan> builder)
    {
        builder.Property(e => e.Anchors).HasColumnType("jsonb");
        builder.HasIndex(e => e.Name);

        // Encrypted string property for FloorPlan.SvgContent
        builder.Property(e => e.SvgContent)
               .HasConversion(EncryptedStringConverter.CreateNonNull());
    }
}

internal sealed class FloorPlanAnchorConfiguration : IEntityTypeConfiguration<FloorPlanAnchor>
{
    public void Configure(EntityTypeBuilder<FloorPlanAnchor> builder)
    {
        builder.HasNoKey();
    }
}
