namespace App.Backend.Api.Services;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>One station telemetry sample after ingestion merged it into the station snapshot.</summary>
/// <param name="MachineId">The station.</param>
/// <param name="OrganizationId">The station's organization (null: platform-managed).</param>
/// <param name="Metrics">The block's metrics with the keys ingestion emits (<c>oee_pct</c>, <c>temperature_c</c>, ...).</param>
/// <param name="SampledAt">PLC sample time, else receive time.</param>
/// <param name="Snapshot">The merged snapshot after this sample.</param>
public sealed record StationTelemetrySample(
    Guid MachineId,
    string? OrganizationId,
    IReadOnlyList<(string Metric, double Value)> Metrics,
    DateTimeOffset SampledAt,
    StationTelemetrySnapshot Snapshot);

/// <summary>
/// Consumer of ingested station telemetry (alert evaluation, telemetry history). Called inline on
/// the MQTT ingestion path for every forwarded station block, which runs in parallel per device:
/// implementations must be thread-safe, must not throw, and must do no I/O per call on the hot path
/// (buffer, batch or hand off instead).
/// </summary>
public interface IStationTelemetrySink
{
    ValueTask OnSampleAsync(StationTelemetrySample sample, CancellationToken cancellationToken = default);
}
