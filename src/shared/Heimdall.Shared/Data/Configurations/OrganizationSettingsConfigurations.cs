using Heimdall.Shared.Entities;
using Heimdall.Shared.Time;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class OrganizationSettingsConfiguration : IEntityTypeConfiguration<OrganizationSettings>
{
    public void Configure(EntityTypeBuilder<OrganizationSettings> builder)
    {
        // No foreign key to auth.organization: that table is created by Better-Auth's migrations, which
        // run separately. Rows of deleted organisations are removed by the settings service on write.
        builder.ToTable("organization_settings");
        builder.HasKey(e => e.OrganizationId);
        builder.Property(e => e.TimeZone).HasDefaultValue(OrganizationTimeZones.DefaultId);
    }
}
