using App.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace App.Shared.Data.Configurations;

internal sealed class StationTelemetryMinuteConfiguration : IEntityTypeConfiguration<StationTelemetryMinute>
{
    public void Configure(EntityTypeBuilder<StationTelemetryMinute> builder)
    {
        builder.ToTable("station_telemetry_minutes");
        builder.HasKey(e => new { e.MachineId, e.Metric, e.BucketStart });
        builder.HasIndex(e => e.BucketStart);
    }
}
