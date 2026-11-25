using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Heimdall.Shared.Data.Configurations;

internal sealed class StationTelemetryMinuteConfiguration : IEntityTypeConfiguration<StationTelemetryMinute>
{
    public void Configure(EntityTypeBuilder<StationTelemetryMinute> builder)
    {
        builder.ToTable("station_telemetry_minutes");
        builder.HasKey(e => new { e.MachineId, e.Metric, e.BucketStart });
        builder.HasIndex(e => e.BucketStart);
    }
}

internal sealed class ClientPcMetricMinuteConfiguration : IEntityTypeConfiguration<ClientPcMetricMinute>
{
    public void Configure(EntityTypeBuilder<ClientPcMetricMinute> builder)
    {
        builder.ToTable("client_pc_metric_minutes");
        builder.HasKey(e => new { e.ClientPcId, e.BucketStart });
        builder.HasIndex(e => e.BucketStart);
    }
}
