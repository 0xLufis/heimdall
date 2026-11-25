using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class ComponentRecipeConfiguration : IEntityTypeConfiguration<ComponentRecipe>
{
    public void Configure(EntityTypeBuilder<ComponentRecipe> builder)
    {
        builder.ToTable("component_recipes");
        builder.HasKey(e => e.Id);
        // A recipe code is unique per owner: one global recipe per code, and one per organisation.
        builder.HasIndex(e => new { e.OrganizationId, e.RecipeCode }).IsUnique().AreNullsDistinct(false);
        builder.Property(e => e.Category).HasConversion<string>();

        builder.HasOne(e => e.ExtendsRecipe)
               .WithMany()
               .HasForeignKey(e => e.ExtendsRecipeId)
               .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class MachineComponentConfiguration : IEntityTypeConfiguration<MachineComponent>
{
    public void Configure(EntityTypeBuilder<MachineComponent> builder)
    {
        builder.ToTable("machine_components");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => new { e.MachineId, e.FunctionalSlotIdentifier }).IsUnique();
        builder.Property(e => e.Category).HasConversion<string>();

        builder.HasOne(e => e.ComponentRecipe)
               .WithMany(r => r.InstantiatedComponents)
               .HasForeignKey(e => e.ComponentRecipeId)
               .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(e => e.CurrentPart)
               .WithMany()
               .HasForeignKey(e => e.CurrentPartId)
               .OnDelete(DeleteBehavior.SetNull);

        builder.HasMany(e => e.PartHistory)
               .WithOne(h => h.Component)
               .HasForeignKey(h => h.ComponentId)
               .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class ComponentPartHistoryConfiguration : IEntityTypeConfiguration<ComponentPartHistory>
{
    public void Configure(EntityTypeBuilder<ComponentPartHistory> builder)
    {
        builder.ToTable("component_part_histories");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.ComponentId);
        builder.HasIndex(e => e.MachineId);
        builder.HasIndex(e => e.SwappedAt);
        builder.Property(e => e.Reason).HasConversion<string>();
        builder.Property(e => e.PreviousPartDisposition).HasConversion<string>();
    }
}

internal sealed class MachineServiceLogConfiguration : IEntityTypeConfiguration<MachineServiceLog>
{
    public void Configure(EntityTypeBuilder<MachineServiceLog> builder)
    {
        builder.ToTable("machine_service_logs");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.MachineId);
        builder.HasIndex(e => e.Timestamp);
    }
}

internal sealed class LicenseAssetConfiguration : IEntityTypeConfiguration<LicenseAsset>
{
    public void Configure(EntityTypeBuilder<LicenseAsset> builder)
    {
        builder.ToTable("license_assets");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.MachineId);
        builder.Property(e => e.LicenseKeyEncrypted).HasConversion(new EncryptedStringConverter());
    }
}

internal sealed class MachineDocumentConfiguration : IEntityTypeConfiguration<MachineDocument>
{
    public void Configure(EntityTypeBuilder<MachineDocument> builder)
    {
        builder.ToTable("machine_documents");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.MachineId);
    }
}
