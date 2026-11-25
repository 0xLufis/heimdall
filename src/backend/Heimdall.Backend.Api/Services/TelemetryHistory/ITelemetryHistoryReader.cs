using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Data;
using Heimdall.Shared.Entities;
using Microsoft.EntityFrameworkCore;

namespace Heimdall.Backend.Api.Services.TelemetryHistory;

/// <summary>Reads the persisted per-minute telemetry history (tenant-filtered context) merged with unflushed minutes.</summary>
public interface ITelemetryHistoryReader
{
    /// <summary>Minute aggregates of one station metric since <paramref name="since"/>, oldest first.</summary>
    Task<List<StationTelemetryMinute>> GetMinutesAsync(Guid machineId, string metric, DateTimeOffset since, CancellationToken cancellationToken = default);

    /// <summary>Metrics with history since <paramref name="since"/> and their number of minutes.</summary>
    Task<Dictionary<string, int>> GetMetricMinuteCountsAsync(Guid machineId, DateTimeOffset since, CancellationToken cancellationToken = default);

    /// <summary>Per station: lowest and highest value of <paramref name="metric"/> since <paramref name="since"/> (counter ranges, e.g. machine hours).</summary>
    Task<Dictionary<Guid, (double Min, double Max)>> GetRangesAsync(IReadOnlyCollection<Guid> machineIds, string metric, DateTimeOffset since, CancellationToken cancellationToken = default);
}
