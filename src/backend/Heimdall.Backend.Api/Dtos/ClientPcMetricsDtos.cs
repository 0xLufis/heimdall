namespace Heimdall.Backend.Api.Dtos;

using System;
using System.Collections.Generic;

/// <summary>Resource history of one client PC (<c>GET api/v1/ClientPc/{id}/metrics</c>).</summary>
public class ClientPcMetricsDto
{
    public Guid ControllerId { get; set; }
    /// <summary>
    /// Start of the window (UTC, inclusive): the requested <c>from</c>, moved up to now minus <see cref="RetentionDays"/>
    /// (older minutes are deleted, not missing reports) and to at most 90 days before <c>to</c>.
    /// </summary>
    public DateTime From { get; set; }
    /// <summary>Days of history the backend keeps (<c>ClientPc:MetricHistoryRetentionDays</c>).</summary>
    public int RetentionDays { get; set; }
    /// <summary>End of the window (UTC, exclusive).</summary>
    public DateTime To { get; set; }
    /// <summary>Spacing of <see cref="Points"/>: 60 for minutes, larger when the window was bucketed.</summary>
    public int ResolutionSeconds { get; set; }
    /// <summary>Oldest first. Minutes (or buckets) without a report are absent.</summary>
    public List<ClientPcMetricPointDto> Points { get; set; } = new();
}

/// <summary>One minute or bucket: means over its reports; a value the agent did not report is null.</summary>
public class ClientPcMetricPointDto
{
    /// <summary>Start of the minute or bucket (UTC).</summary>
    public DateTime T { get; set; }
    public double? CpuPercent { get; set; }
    public double? MemoryPercent { get; set; }
    public long? DiskFreeBytes { get; set; }
    /// <summary>Reports the point is built from.</summary>
    public int Samples { get; set; }
}

/// <summary>Commands of one client PC (<c>GET api/v1/AgentCommand/{clientPcId}</c>), newest first.</summary>
public class AgentCommandListDto
{
    public List<AgentCommandListItemDto> Items { get; set; } = new();
}

/// <summary>
/// A queued or past agent command without its payload and signatures (payloads can carry secrets, e.g. a
/// plugin's token): <see cref="Summary"/> is built from non-secret fields only.
/// </summary>
public class AgentCommandListItemDto
{
    public Guid Id { get; set; }
    public string Type { get; set; } = string.Empty;
    /// <summary><c>queued</c>, <c>delivered</c>, <c>completed</c> or <c>failed</c>.</summary>
    public string Status { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }
    public string? CreatedBy { get; set; }
    public DateTime? DeliveredAt { get; set; }
    public DateTime? CompletedAt { get; set; }
    public string? Result { get; set; }
    public string Summary { get; set; } = string.Empty;
}
