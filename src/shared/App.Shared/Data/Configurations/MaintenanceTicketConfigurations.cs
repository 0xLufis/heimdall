using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace App.Shared.Data.Configurations;

internal sealed class MaintenanceTicketConfiguration : IEntityTypeConfiguration<MaintenanceTicket>
{
    public void Configure(EntityTypeBuilder<MaintenanceTicket> builder)
    {
        builder.ToTable("maintenance_tickets");
        builder.HasKey(e => e.Id);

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
