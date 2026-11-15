using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace App.Shared.Data.Configurations;

internal sealed class TaskTrackerConnectionConfiguration : IEntityTypeConfiguration<TaskTrackerConnection>
{
    public void Configure(EntityTypeBuilder<TaskTrackerConnection> builder)
    {
        builder.ToTable("task_tracker_connections");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.OrganizationId);
        builder.HasIndex(e => new { e.Enabled, e.NextPollAt });
        builder.Property(e => e.ApiToken).HasConversion(new EncryptedStringConverter());
        builder.Property(e => e.WebhookSecret).HasConversion(new EncryptedStringConverter());
    }
}

internal sealed class TaskBoardTaskConfiguration : IEntityTypeConfiguration<TaskBoardTask>
{
    public void Configure(EntityTypeBuilder<TaskBoardTask> builder)
    {
        builder.ToTable("task_board_tasks");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.OrganizationId);
        builder.HasIndex(e => e.Status);
        // Rows that predate priority / severity get the defaults (also for raw inserts that omit them).
        builder.Property(e => e.Priority).HasDefaultValue(TaskBoardPriorities.Default);
        builder.Property(e => e.Severity).HasDefaultValue(TaskBoardSeverities.Default);
        // Unique per organization; tasks without one share the global sequence.
        builder.HasIndex(e => new { e.OrganizationId, e.TaskKey }).IsUnique().AreNullsDistinct(false).HasFilter("task_key IS NOT NULL");
    }
}

internal sealed class TicketTaskLinkConfiguration : IEntityTypeConfiguration<TicketTaskLink>
{
    public void Configure(EntityTypeBuilder<TicketTaskLink> builder)
    {
        builder.ToTable("ticket_task_links");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.MaintenanceTicketId);
        builder.HasIndex(e => e.OrganizationId);
        // Webhooks and native task changes look links up by (provider, connection, key / id).
        builder.HasIndex(e => new { e.Provider, e.ConnectionId, e.ExternalKey });
        builder.HasIndex(e => new { e.Provider, e.ExternalId });
        // One link per task and ticket.
        builder.HasIndex(e => new { e.MaintenanceTicketId, e.Provider, e.ConnectionId, e.ExternalKey }).IsUnique().AreNullsDistinct(false);

        builder.HasOne(e => e.MaintenanceTicket)
               .WithMany()
               .HasForeignKey(e => e.MaintenanceTicketId)
               .OnDelete(DeleteBehavior.Cascade);

        // A connection with links cannot be deleted silently: the service unlinks (or refuses) first.
        builder.HasOne(e => e.Connection)
               .WithMany()
               .HasForeignKey(e => e.ConnectionId)
               .OnDelete(DeleteBehavior.Restrict);
    }
}
