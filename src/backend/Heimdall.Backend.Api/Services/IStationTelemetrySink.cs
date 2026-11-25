using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Heimdall.Backend.Api.Services;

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
