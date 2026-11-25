using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class GenericTemplateConfiguration : IEntityTypeConfiguration<GenericTemplate>
{
    public void Configure(EntityTypeBuilder<GenericTemplate> builder)
    {
        builder.ToTable("generic_templates");
        builder.HasKey(e => e.Id);
        // Codes are unique per organization (global templates: one null-organization scope).
        builder.HasIndex(e => new { e.OrganizationId, e.Code }).IsUnique().AreNullsDistinct(false);
        builder.HasIndex(e => e.Code);
        builder.HasIndex(e => e.TemplateType);
        builder.HasIndex(e => e.Category);
        builder.HasIndex(e => e.ExtendsTemplateId);
        builder.HasIndex(e => e.OrganizationId);

        builder.HasOne(e => e.ExtendsTemplate)
               .WithMany()
               .HasForeignKey(e => e.ExtendsTemplateId)
               .OnDelete(DeleteBehavior.SetNull);
    }
}
