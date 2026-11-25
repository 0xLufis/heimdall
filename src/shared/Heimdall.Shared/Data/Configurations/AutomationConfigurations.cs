using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class AutomationApiKeyConfiguration : IEntityTypeConfiguration<AutomationApiKey>
{
    public void Configure(EntityTypeBuilder<AutomationApiKey> builder)
    {
        builder.ToTable("automation_api_keys");
        builder.HasIndex(e => e.KeyHash).IsUnique();
        builder.HasIndex(e => e.OrganizationId);
    }
}

internal sealed class LuaAccessRequestConfiguration : IEntityTypeConfiguration<LuaAccessRequest>
{
    public void Configure(EntityTypeBuilder<LuaAccessRequest> builder)
    {
        builder.ToTable("lua_access_requests");
        builder.HasIndex(e => new { e.ScriptId, e.Status });
        builder.HasIndex(e => new { e.OrganizationId, e.Status });
        builder.HasIndex(e => e.RequestedByUserId);
        // One open request / grant per script and right: a second filing while one is pending or in force is a conflict.
        builder.HasIndex(e => new { e.ScriptId, e.Right })
            .IsUnique()
            .HasFilter("status IN ('Pending', 'Approved')")
            .HasDatabaseName("ux_lua_access_requests_open");
    }
}
