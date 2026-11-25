using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class PluginPackageRecordConfiguration : IEntityTypeConfiguration<PluginPackageRecord>
{
    public void Configure(EntityTypeBuilder<PluginPackageRecord> builder)
    {
        builder.ToTable("plugin_packages");
        // One plugin id namespace across organisations: agents install and report plugins by id.
        builder.HasKey(e => e.PluginId);
        builder.HasIndex(e => e.OrganizationId);
    }
}
