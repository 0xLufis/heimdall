namespace Heimdall.Backend.Api.Services.ClientPcMetrics;

using System;
using System.Collections.Generic;
using Heimdall.Shared.Entities;

/// <summary>
/// The resource values of one agent system-info report. A value the agent did not report (or reported
/// outside its range) is null.
/// </summary>
public readonly record struct ClientPcResourceSample(double? CpuPercent, double? MemoryPercent, double? DiskFreeBytes)
{
    public bool IsEmpty => CpuPercent == null && MemoryPercent == null && DiskFreeBytes == null;

    /// <summary>
    /// The values of an agent report: CPU and memory percent (0-100) from its live-telemetry component and the
    /// total free disk space in bytes. Missing, unreadable or out-of-range values are null.
    /// </summary>
    public static ClientPcResourceSample FromReport(Heimdall.Shared.Protos.SystemInfoRequest request, Microsoft.Extensions.Logging.ILogger logger) =>
        SystemInfoReportMapper.ToResourceSample(request, logger);
}

/// <summary>Receives the resource values of every accepted system-info report (ingestion path: no I/O).</summary>
public interface IClientPcMetricsSink
{
    /// <param name="receivedAt">The minute to file the values under: a live report's receive time, a replayed one's collection time.</param>
    void Record(Guid clientPcId, string? organizationId, DateTimeOffset receivedAt, ClientPcResourceSample sample);
}

/// <summary>Minute rows not yet written to the database (read by the metrics endpoint).</summary>
public interface IPendingClientPcMetrics
{
    /// <summary>Unflushed minutes of one client PC, copies.</summary>
    IReadOnlyList<ClientPcMetricMinute> Pending(Guid clientPcId);
}
