using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

/// <summary>Root of the inventory TPT hierarchy.</summary>
internal sealed class BaseInventoryItemConfiguration : IEntityTypeConfiguration<BaseInventoryItem>
{
    public void Configure(EntityTypeBuilder<BaseInventoryItem> builder)
    {
        builder.ToTable("inventory_items");
        // Machine import looks items up by (organisation, external id).
        builder.HasIndex(e => new { e.OrganizationId, e.ExternalId });
        // Template the item was logged from; a template with items cannot be deleted.
        builder.HasOne<InventoryAssetTemplate>()
               .WithMany()
               .HasForeignKey(e => e.TemplateId)
               .OnDelete(DeleteBehavior.Restrict);
        
        builder.Property(e => e.Metadata).HasColumnType("jsonb");
        builder.HasIndex(e => e.Metadata).HasMethod("gin");
        
        builder.HasOne(e => e.Manufacturer)
               .WithMany()
               .HasForeignKey(e => e.ManufacturerId)
               .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.Supplier)
               .WithMany()
               .HasForeignKey(e => e.SupplierId)
               .OnDelete(DeleteBehavior.Restrict);

        // Recursive relationship (Tree)
        builder.HasOne(e => e.Parent)
               .WithMany(e => e.Children)
               .HasForeignKey(e => e.ParentId)
               .OnDelete(DeleteBehavior.Cascade);

        // Link to ClientPc
        builder.HasOne(e => e.ClientPc)
               .WithMany(p => p.InventoryItems)
               .HasForeignKey(e => e.ClientPcId)
               .OnDelete(DeleteBehavior.SetNull);

        // Link to installed Machine (Station)
        builder.HasOne(e => e.Machine)
               .WithMany()
               .HasForeignKey(e => e.MachineId)
               .OnDelete(DeleteBehavior.SetNull);

        // Many-to-Many with ResponsibleTeam
        builder.HasMany(e => e.ResponsibleTeams)
               .WithMany(t => t.ManagedItems)
               .UsingEntity(j => j.ToTable("ItemResponsibilities"));
    }
}

internal sealed class HardwareComponentConfiguration : IEntityTypeConfiguration<HardwareComponent>
{
    public void Configure(EntityTypeBuilder<HardwareComponent> builder)
    {
        builder.ToTable("hardware_assets"); // TPT
        
        builder.HasMany(e => e.Firmware)
               .WithOne()
               .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class SoftwareAssetConfiguration : IEntityTypeConfiguration<SoftwareAsset>
{
    public void Configure(EntityTypeBuilder<SoftwareAsset> builder)
    {
        builder.ToTable("software_assets"); // TPT

        // Encrypted string property for SoftwareAsset.LicenseKey
        builder.Property(e => e.LicenseKey)
               .HasConversion(new EncryptedStringConverter());
    }
}

internal sealed class SoftwareComponentConfiguration : IEntityTypeConfiguration<SoftwareComponent>
{
    public void Configure(EntityTypeBuilder<SoftwareComponent> builder)
    {
        builder.ToTable("software_components"); // TPT
    }
}

internal sealed class PcHardwareConfiguration : IEntityTypeConfiguration<PcHardware>
{
    public void Configure(EntityTypeBuilder<PcHardware> builder)
    {
        builder.ToTable("pc_hardware"); // TPT
    }
}

internal sealed class EquipmentInterconnectConfiguration : IEntityTypeConfiguration<EquipmentInterconnect>
{
    public void Configure(EntityTypeBuilder<EquipmentInterconnect> builder)
    {
        builder.ToTable("equipment_interconnects");
        builder.HasKey(e => e.Id);

        builder.Property(e => e.Metadata).HasColumnType("jsonb");
        builder.HasIndex(e => e.Metadata).HasMethod("gin");

        builder.HasOne(e => e.SourceEquipment)
               .WithMany()
               .HasForeignKey(e => e.SourceEquipmentId)
               .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.TargetEquipment)
               .WithMany()
               .HasForeignKey(e => e.TargetEquipmentId)
               .OnDelete(DeleteBehavior.Restrict);
    }
}

internal sealed class ResponsibleTeamConfiguration : IEntityTypeConfiguration<ResponsibleTeam>
{
    public void Configure(EntityTypeBuilder<ResponsibleTeam> builder)
    {
        builder.HasIndex(e => e.Name).IsUnique();
    }
}
