using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace App.Shared.Data.Configurations;

internal sealed class AutomationApiKeyConfiguration : IEntityTypeConfiguration<AutomationApiKey>
{
    public void Configure(EntityTypeBuilder<AutomationApiKey> builder)
    {
        builder.ToTable("automation_api_keys");
        builder.HasIndex(e => e.KeyHash).IsUnique();
        builder.HasIndex(e => e.OrganizationId);
    }
}
