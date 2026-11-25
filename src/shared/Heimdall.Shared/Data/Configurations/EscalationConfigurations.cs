using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class EscalationMatrixVersionConfiguration : IEntityTypeConfiguration<EscalationMatrixVersion>
{
    public void Configure(EntityTypeBuilder<EscalationMatrixVersion> builder)
    {
        builder.ToTable("escalation_matrix_versions");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.DefinitionJson).HasColumnType("jsonb");
        // Two saves that pick the same next version collide here (the second gets a conflict, nothing is lost).
        builder.HasIndex(e => new { e.OrganizationKey, e.Version }).IsUnique();
    }
}

internal sealed class TicketEscalationEventConfiguration : IEntityTypeConfiguration<TicketEscalationEvent>
{
    public void Configure(EntityTypeBuilder<TicketEscalationEvent> builder)
    {
        builder.ToTable("ticket_escalation_events");
        builder.HasKey(e => e.Id);
        builder.Property(e => e.Handover).HasConversion<string>().HasMaxLength(32);
        builder.HasOne<MaintenanceTicket>().WithMany().HasForeignKey(e => e.TicketId).OnDelete(DeleteBehavior.Cascade);
        builder.HasIndex(e => new { e.TicketId, e.OccurredAt });
        builder.HasIndex(e => new { e.OrganizationId, e.OccurredAt });
        // The matrix runner reaches each level of a ticket at most once, whatever instance writes it.
        builder.HasIndex(e => new { e.TicketId, e.Level })
            .IsUnique()
            .HasFilter("source = 'Matrix' AND action = 'Escalated'")
            .HasDatabaseName("ux_ticket_escalation_events_matrix_level");
    }
}

internal sealed class EscalationRunnerLeaseConfiguration : IEntityTypeConfiguration<EscalationRunnerLease>
{
    public void Configure(EntityTypeBuilder<EscalationRunnerLease> builder)
    {
        builder.ToTable("escalation_runner_leases");
        builder.HasKey(e => e.Name);
    }
}
