using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace App.Shared.Data.Configurations;

internal sealed class PluginPackageRecordConfiguration : IEntityTypeConfiguration<PluginPackageRecord>
{
    public void Configure(EntityTypeBuilder<PluginPackageRecord> builder)
    {
        builder.ToTable("plugin_packages");
        builder.HasKey(e => e.PluginId);
    }
}
