using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

/// <summary>Stations: a TPT table under <see cref="BaseInventoryItem"/>.</summary>
internal sealed class MachineConfiguration : IEntityTypeConfiguration<Machine>
{
    public void Configure(EntityTypeBuilder<Machine> builder)
    {
        builder.ToTable("stations");

        builder.HasMany(e => e.Components)
               .WithOne(c => c.Machine)
               .HasForeignKey(c => c.MachineId)
               .OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(e => e.DelegationBindings)
               .WithOne(b => b.Machine)
               .HasForeignKey(b => b.MachineId)
               .OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(e => e.MaintenanceTickets)
               .WithOne(t => t.Machine)
               .HasForeignKey(t => t.MachineId)
               .OnDelete(DeleteBehavior.SetNull);

        builder.HasMany(e => e.ServiceLogs)
               .WithOne(l => l.Machine)
               .HasForeignKey(l => l.MachineId)
               .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(e => e.ParentMachine)
               .WithMany(e => e.SubMachines)
               .HasForeignKey(e => e.ParentMachineId)
               .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(e => e.SubLineGroup)
               .WithMany()
               .HasForeignKey(e => e.SubLineGroupId)
               .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(e => e.LineGroup)
               .WithMany()
               .HasForeignKey(e => e.LineGroupId)
               .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(e => e.ProjectGroup)
               .WithMany()
               .HasForeignKey(e => e.ProjectGroupId)
               .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(e => e.BusinessUnitGroup)
               .WithMany()
               .HasForeignKey(e => e.BusinessUnitGroupId)
               .OnDelete(DeleteBehavior.SetNull);
    }
}
