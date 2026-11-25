using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class SystemSettingConfiguration : IEntityTypeConfiguration<SystemSetting>
{
    public void Configure(EntityTypeBuilder<SystemSetting> builder)
    {
        builder.ToTable("system_settings");
        builder.HasKey(e => e.Key);
        builder.HasIndex(e => e.Category);
    }
}

internal sealed class SchemaVersionManifestConfiguration : IEntityTypeConfiguration<SchemaVersionManifest>
{
    public void Configure(EntityTypeBuilder<SchemaVersionManifest> builder)
    {
        builder.ToTable("schema_version_manifest");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.SchemaVersion);
    }
}

internal sealed class AuditLogConfiguration : IEntityTypeConfiguration<AuditLog>
{
    public void Configure(EntityTypeBuilder<AuditLog> builder)
    {
        builder.ToTable("audit_logs");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.UserId);
        builder.HasIndex(e => e.EntityType);
        builder.HasIndex(e => e.Timestamp);
        builder.HasIndex(e => e.OrganizationId);
    }
}
