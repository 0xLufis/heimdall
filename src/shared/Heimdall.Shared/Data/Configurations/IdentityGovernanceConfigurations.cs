using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class SecurityGroupMappingConfiguration : IEntityTypeConfiguration<SecurityGroupMapping>
{
    public void Configure(EntityTypeBuilder<SecurityGroupMapping> builder)
    {
        builder.ToTable("security_group_mappings");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.GroupIdentifier);
        builder.HasIndex(e => e.OrganizationId);
    }
}
