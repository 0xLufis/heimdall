using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class MachineGroupConfiguration : IEntityTypeConfiguration<MachineGroup>
{
    public void Configure(EntityTypeBuilder<MachineGroup> builder)
    {
        builder.ToTable("machine_groups");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.GroupType).HasConversion<string>();

        builder.HasOne(e => e.Parent)
               .WithMany(e => e.Children)
               .HasForeignKey(e => e.ParentId)
               .OnDelete(DeleteBehavior.Restrict);
    }
}
