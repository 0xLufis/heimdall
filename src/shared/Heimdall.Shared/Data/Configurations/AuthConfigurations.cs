using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

/// <summary>Better-Auth tables (schema <c>auth</c>) are owned by the BFF and excluded from migrations.</summary>
internal sealed class AuthUserConfiguration : IEntityTypeConfiguration<AuthUser>
{
    public void Configure(EntityTypeBuilder<AuthUser> builder)
    {
        builder.ToTable("user", "auth", t => t.ExcludeFromMigrations());
    }
}

internal sealed class AuthSessionConfiguration : IEntityTypeConfiguration<AuthSession>
{
    public void Configure(EntityTypeBuilder<AuthSession> builder)
    {
        builder.ToTable("session", "auth", t => t.ExcludeFromMigrations());
    }
}

internal sealed class AuthOrganizationConfiguration : IEntityTypeConfiguration<AuthOrganization>
{
    public void Configure(EntityTypeBuilder<AuthOrganization> builder)
    {
        builder.ToTable("organization", "auth", t => t.ExcludeFromMigrations());
    }
}

internal sealed class AuthMemberConfiguration : IEntityTypeConfiguration<AuthMember>
{
    public void Configure(EntityTypeBuilder<AuthMember> builder)
    {
        builder.ToTable("member", "auth", t => t.ExcludeFromMigrations());
    }
}
