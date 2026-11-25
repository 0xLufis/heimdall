using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

/// <summary>Standalone table (not part of the inventory TPT hierarchy).</summary>
internal sealed class ClientPcConfiguration : IEntityTypeConfiguration<ClientPc>
{
    public void Configure(EntityTypeBuilder<ClientPc> builder)
    {
        builder.ToTable("client_pcs");
        builder.HasKey(e => e.Id);
        
        builder.Property(e => e.FreeDiskSpace).HasColumnType("jsonb");
        builder.Property(e => e.MonitoringConfig).HasColumnType("jsonb");
        builder.Property(e => e.ResourceAverages).HasColumnType("jsonb");
        builder.Property(e => e.AlertingLimits).HasColumnType("jsonb");
        builder.Property(e => e.SystemMetadata).HasColumnType("jsonb");
        builder.Property(e => e.OuTags).HasColumnType("jsonb");
        builder.HasIndex(e => e.SystemMetadata).HasMethod("gin");

        builder.HasMany(e => e.ControlledMachines)
               .WithMany(m => m.Controllers)
               .UsingEntity<StationController>(
                  j => j.HasOne(sc => sc.Machine).WithMany(m => m.StationControllers).HasForeignKey(sc => sc.MachineId),
                  j => j.HasOne(sc => sc.ClientPc).WithMany(c => c.StationControllers).HasForeignKey(sc => sc.ClientPcId),
                  j =>
                  {
                      j.ToTable("StationControllers");
                      j.HasKey(sc => sc.Id);
                      j.HasIndex(sc => new { sc.MachineId, sc.ClientPcId }).IsUnique();
                  });

        // An empty MAC address means "not reported yet" (a device whose PLC values arrived before its system info);
        // any number of PCs may lack one.
        builder.HasIndex(e => e.MacAddress).IsUnique().HasFilter("mac_address <> ''");
        // Agent reports are matched, and commands signed, by the machine identifier: one client PC per identifier.
        builder.HasIndex(e => e.MachineIdentifier).IsUnique().HasFilter("machine_identifier IS NOT NULL");
        builder.HasIndex(e => e.Hostname);
        builder.HasIndex(e => e.OrganizationId);

        builder.HasMany(e => e.PendingCommands)
               .WithOne()
               .HasForeignKey(c => c.ClientPcId)
               .OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(e => e.Events)
               .WithOne()
               .HasForeignKey(e => e.ClientPcId)
               .OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(e => e.ResponsibleTeams)
               .WithMany()
               .UsingEntity(j => j.ToTable("PcResponsibilities"));
    }
}

internal sealed class StationControllerConfiguration : IEntityTypeConfiguration<StationController>
{
    public void Configure(EntityTypeBuilder<StationController> builder)
    {
        builder.ToTable("StationControllers");
        builder.HasKey(sc => sc.Id);

        builder.Property(e => e.Metadata).HasColumnType("jsonb");
        builder.HasIndex(e => e.Metadata).HasMethod("gin");
    }
}
