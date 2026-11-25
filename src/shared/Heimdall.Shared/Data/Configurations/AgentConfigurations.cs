using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class QueuedAgentCommandConfiguration : IEntityTypeConfiguration<QueuedAgentCommand>
{
    public void Configure(EntityTypeBuilder<QueuedAgentCommand> builder)
    {
        builder.ToTable("queued_agent_commands");
        builder.HasIndex(e => e.ClientPcId);
        builder.HasIndex(e => e.OrganizationId);
    }
}

internal sealed class AgentCrashReportConfiguration : IEntityTypeConfiguration<AgentCrashReport>
{
    public void Configure(EntityTypeBuilder<AgentCrashReport> builder)
    {
        builder.ToTable("agent_crash_reports");
        builder.HasIndex(e => new { e.ClientPcId, e.CrashedAtUtc });
        builder.HasIndex(e => e.MachineIdentifier);
        builder.HasIndex(e => e.OrganizationId);
        builder.HasOne<ClientPc>().WithMany().HasForeignKey(e => e.ClientPcId).OnDelete(DeleteBehavior.SetNull);
    }
}

internal sealed class AgentEventConfiguration : IEntityTypeConfiguration<AgentEvent>
{
    public void Configure(EntityTypeBuilder<AgentEvent> builder)
    {
        builder.ToTable("agent_events");
        builder.HasIndex(e => new { e.ClientPcId, e.Timestamp });
        builder.HasIndex(e => new { e.ClientPcId, e.Source, e.Timestamp });
        builder.Property(e => e.PayloadJson).HasColumnType("jsonb");
        builder.HasIndex(e => e.Level);
        builder.HasIndex(e => e.OrganizationId);
    }
}

internal sealed class DiagnosticSnapshotConfiguration : IEntityTypeConfiguration<DiagnosticSnapshot>
{
    public void Configure(EntityTypeBuilder<DiagnosticSnapshot> builder)
    {
        builder.ToTable("diagnostic_snapshots");
        builder.HasIndex(e => new { e.ClientPcId, e.CapturedAtUtc });
        builder.HasIndex(e => e.OrganizationId);
        builder.HasOne(e => e.ClientPc)
               .WithMany()
               .HasForeignKey(e => e.ClientPcId)
               .OnDelete(DeleteBehavior.Cascade);
    }
}

internal sealed class MalformedTelemetryRecordConfiguration : IEntityTypeConfiguration<MalformedTelemetryRecord>
{
    public void Configure(EntityTypeBuilder<MalformedTelemetryRecord> builder)
    {
        builder.ToTable("malformed_telemetry_quarantine");
        builder.HasKey(e => e.Id);
        builder.HasIndex(e => e.IngestionChannel);
        builder.HasIndex(e => e.QuarantinedAt);
        builder.HasIndex(e => e.OrganizationId);
    }
}
