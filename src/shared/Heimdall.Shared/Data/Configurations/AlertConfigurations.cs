using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class AlertRuleConfiguration : IEntityTypeConfiguration<AlertRule>
{
    public void Configure(EntityTypeBuilder<AlertRule> builder)
    {
        builder.ToTable("alert_rules");
        builder.Property(e => e.ConditionType).HasConversion<string>().HasMaxLength(32);
        builder.Property(e => e.Comparison).HasConversion<string>().HasMaxLength(32);
        builder.Property(e => e.Severity).HasConversion<string>().HasMaxLength(16);
        builder.HasIndex(e => e.OrganizationId);
        builder.HasIndex(e => e.MachineId);
    }
}

internal sealed class AlertEventConfiguration : IEntityTypeConfiguration<AlertEvent>
{
    public void Configure(EntityTypeBuilder<AlertEvent> builder)
    {
        builder.ToTable("alert_events");
        builder.Property(e => e.ConditionType).HasConversion<string>().HasMaxLength(32);
        builder.Property(e => e.Severity).HasConversion<string>().HasMaxLength(16);
        builder.HasIndex(e => new { e.RuleId, e.MachineId, e.TriggeredAt });
        builder.HasIndex(e => new { e.OrganizationId, e.TriggeredAt });
        builder.HasIndex(e => new { e.MachineId, e.TriggeredAt });
    }
}
