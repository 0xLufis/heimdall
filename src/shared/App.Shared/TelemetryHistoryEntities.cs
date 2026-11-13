namespace App.Shared.Entities;

using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

/// <summary>
/// One minute of one station metric (ingested PLC telemetry), aggregated in memory and upserted by
/// <c>TelemetryHistoryRecorder</c>; the source of the trend endpoints. Kept for
/// <c>Telemetry:HistoryRetentionDays</c> (default 30). Key: station, metric, minute.
/// </summary>
[Table("station_telemetry_minutes")]
public class StationTelemetryMinute
{
    public Guid MachineId { get; set; }

    /// <summary>Metric key as ingestion emits it (<c>oee_pct</c>, <c>machine_hours</c>, ...).</summary>
    [MaxLength(64)]
    public string Metric { get; set; } = string.Empty;

    /// <summary>Start of the minute (UTC, seconds zero).</summary>
    public DateTimeOffset BucketStart { get; set; }

    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    public int SampleCount { get; set; }
    public double Sum { get; set; }
    public double Min { get; set; }
    public double Max { get; set; }
    /// <summary>Value of the latest sample of the minute.</summary>
    public double Last { get; set; }
    /// <summary>Time of that latest sample.</summary>
    public DateTimeOffset LastAt { get; set; }

    [NotMapped]
    public double Average => SampleCount > 0 ? Sum / SampleCount : 0;
}
