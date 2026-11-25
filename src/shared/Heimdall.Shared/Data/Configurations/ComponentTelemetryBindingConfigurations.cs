using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class ComponentTelemetryBindingConfiguration : IEntityTypeConfiguration<ComponentTelemetryBinding>
{
    public void Configure(EntityTypeBuilder<ComponentTelemetryBinding> builder)
    {
        builder.ToTable("component_telemetry_bindings");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => new { e.ComponentId, e.Metric }).IsUnique();
        builder.HasIndex(e => e.MachineId);
        builder.HasOne<Machine>().WithMany().HasForeignKey(e => e.MachineId).OnDelete(DeleteBehavior.Cascade);
        builder.HasOne<MachineComponent>().WithMany().HasForeignKey(e => e.ComponentId).OnDelete(DeleteBehavior.Cascade);
    }
}
