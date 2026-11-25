namespace Heimdall.Backend.Api.Services;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

/// <summary>One station telemetry sample after ingestion merged it into the station snapshot.</summary>
/// <param name="MachineId">The station.</param>
/// <param name="OrganizationId">The station's organization (null: platform-managed).</param>
/// <param name="Metrics">The block's metrics with the keys ingestion emits (<c>oee_pct</c>, <c>temperature_c</c>, ...).</param>
/// <param name="SampledAt">PLC sample time, never later than the block's arrival (else the arrival).</param>
/// <param name="Snapshot">The merged snapshot after this sample.</param>
public sealed record StationTelemetrySample(
    Guid MachineId,
    string? OrganizationId,
    IReadOnlyList<(string Metric, double Value)> Metrics,
    DateTimeOffset SampledAt,
    StationTelemetrySnapshot Snapshot);

