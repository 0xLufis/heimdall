using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class MaintenanceTicketConfiguration : IEntityTypeConfiguration<MaintenanceTicket>
{
    public void Configure(EntityTypeBuilder<MaintenanceTicket> builder)
    {
        builder.ToTable("maintenance_tickets");
        builder.HasKey(e => e.Id);
        // Optimistic concurrency on PostgreSQL's xmin system column (no column of our own, nothing to migrate):
        // the change history is one JSON text read, extended and written back, so two simultaneous writes used to
        // lose one entry. A stale write now fails (DbUpdateConcurrencyException, answered 409) instead.
        builder.Property<uint>("xmin").IsRowVersion();

        builder.Property(e => e.Metadata).HasColumnType("jsonb");
        builder.HasIndex(e => e.Metadata).HasMethod("gin");

        builder.HasIndex(e => e.Status);
        builder.HasIndex(e => e.Priority);
        builder.HasIndex(e => e.CreatedAt);
        builder.HasIndex(e => e.AssignedTo);
        builder.HasIndex(e => e.OrganizationId);
        // Unique per organization; tickets without one share the global sequence.
        builder.HasIndex(e => new { e.OrganizationId, e.TicketNumber }).IsUnique().AreNullsDistinct(false).HasFilter("ticket_number IS NOT NULL");
        builder.HasIndex(e => e.IsEscalated);
        builder.HasIndex(e => e.IsLineStop);
        builder.HasIndex(e => e.ResponsibleDepartment);
        builder.HasIndex(e => new { e.ErrorDefinitionId, e.ErrorDefinitionVersion });
        builder.Property(e => e.PendingReason).HasConversion<string>();
        builder.Property(e => e.EscalationHandoverState).HasConversion<string>();

        builder.HasOne(e => e.Equipment)
               .WithMany()
               .HasForeignKey(e => e.EquipmentId)
               .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(e => e.ClientPc)
               .WithMany()
               .HasForeignKey(e => e.ClientPcId)
               .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(e => e.Machine)
               .WithMany(m => m.MaintenanceTickets)
               .HasForeignKey(e => e.MachineId)
               .OnDelete(DeleteBehavior.SetNull);

        builder.HasOne(e => e.TargetComponent)
               .WithMany()
               .HasForeignKey(e => e.TargetComponentId)
               .OnDelete(DeleteBehavior.SetNull);

        builder.HasMany(e => e.Comments)
               .WithOne(c => c.MaintenanceTicket)
               .HasForeignKey(c => c.MaintenanceTicketId)
               .OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(e => e.Attachments)
               .WithOne(a => a.MaintenanceTicket)
               .HasForeignKey(a => a.MaintenanceTicketId)
               .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class TicketCommentConfiguration : IEntityTypeConfiguration<TicketComment>
{
    public void Configure(EntityTypeBuilder<TicketComment> builder)
    {
        builder.ToTable("ticket_comments");
        builder.HasKey(c => c.Id);
    }
}

internal sealed class TicketAttachmentConfiguration : IEntityTypeConfiguration<TicketAttachment>
{
    public void Configure(EntityTypeBuilder<TicketAttachment> builder)
    {
        builder.ToTable("ticket_attachments");
        builder.HasKey(a => a.Id);
    }
}

internal sealed class TicketErrorTemplateConfiguration : IEntityTypeConfiguration<TicketErrorTemplate>
{
    public void Configure(EntityTypeBuilder<TicketErrorTemplate> builder)
    {
        builder.ToTable("ticket_error_templates");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => new { e.OrganizationId, e.ErrorCode }).IsUnique().AreNullsDistinct(false);
        foreach (var property in new[] { nameof(TicketErrorTemplate.DefaultTags), nameof(TicketErrorTemplate.SampleTelemetryKeys),
                     nameof(TicketErrorTemplate.AffectedMachineTypes), nameof(TicketErrorTemplate.AssignedTechnologies),
                     nameof(TicketErrorTemplate.AssignedMachineGroups), nameof(TicketErrorTemplate.AssignedMachineIds) })
        {
            JsonStringListMapping.Configure(builder, property);
        }
        builder.Property(e => e.SampleFbStateJson).HasColumnType("jsonb");
        // Lookup only: uniqueness among current definitions is checked by the application (an import may swap numbers).
        builder.HasIndex(e => new { e.OrganizationId, e.NumericCode });
    }
}

internal sealed class TicketErrorTemplateVersionConfiguration : IEntityTypeConfiguration<TicketErrorTemplateVersion>
{
    public void Configure(EntityTypeBuilder<TicketErrorTemplateVersion> builder)
    {
        builder.ToTable("ticket_error_template_versions");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => new { e.TemplateId, e.Version }).IsUnique();
        builder.HasIndex(e => new { e.OrganizationId, e.ErrorCode });
        builder.HasIndex(e => new { e.OrganizationId, e.NumericCode });
        builder.HasIndex(e => new { e.OrganizationId, e.CatalogRevision });
        builder.Property(e => e.ContentJson).HasColumnType("jsonb");
    }
}

internal sealed class ErrorCatalogRevisionConfiguration : IEntityTypeConfiguration<ErrorCatalogRevision>
{
    public void Configure(EntityTypeBuilder<ErrorCatalogRevision> builder)
    {
        builder.ToTable("error_catalog_revisions");
        builder.HasKey(e => e.Id);
        // Concurrent catalog writes that pick the same next revision fail here instead of sharing it.
        builder.HasIndex(e => new { e.OrganizationKey, e.Revision }).IsUnique();
    }
}

internal sealed class TicketNumberCounterConfiguration : IEntityTypeConfiguration<TicketNumberCounter>
{
    public void Configure(EntityTypeBuilder<TicketNumberCounter> builder)
    {
        builder.ToTable("ticket_number_counters");
        builder.HasKey(e => e.OrganizationKey);
    }
}
