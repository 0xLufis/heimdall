namespace Heimdall.Contracts.Telemetry;

using System;

/// <summary>
/// Strongly typed SignalR telemetry broadcast payload.
/// Replaces anonymous object payloads to guarantee cross-service type safety.
/// </summary>
public class TelemetryBroadcastDto
{
    public string Hostname { get; set; } = string.Empty;
    public string MacAddress { get; set; } = string.Empty;
    public string? MachineIdentifier { get; set; }
    public DateTimeOffset? LastOnline { get; set; }
    public object? FreeDiskSpace { get; set; }
    public object? ResourceAverages { get; set; }
    public int ComponentsCount { get; set; }
}

/// <summary>
/// Live machine dynamics for one station, published on SignalR <c>StationOscillationReceived</c>
/// to the station's organization group whenever a PLC telemetry block with dynamics for that station is ingested.
/// The values of that one block: a quantity the block does not carry is null, never a default. That is another
/// source's quantity, or a point of this block whose quality turned bad (the agent leaves it out), so clients clear a
/// value on null only for a sample of the <see cref="Source"/> that last reported it. A sample with every quantity null
/// says the source reports no dynamics any more: its block lost them, or the source went stale (it stopped reporting).
/// </summary>
public class StationOscillationBroadcastDto
{
    /// <summary>Machine (station) id.</summary>
    public string StationId { get; set; } = string.Empty;
    /// <summary>Floor-plan handle (DXF handle, else custom identifier) the plant map keys stations by.</summary>
    public string Handle { get; set; } = string.Empty;
    /// <summary>
    /// The PLC block the values come from (opaque, stable per block: agent, controller address and symbol). A null in
    /// this sample clears a quantity only when this source reported it last.
    /// </summary>
    public string Source { get; set; } = string.Empty;
    public double? VibrationMmS { get; set; }
    public double? SpindleRpm { get; set; }
    public double? CycleTimeMs { get; set; }
    public double? PowerKw { get; set; }
    public double? TemperatureC { get; set; }
    public double? FrequencyHz { get; set; }
    public string? OperationalStatus { get; set; }
    /// <summary>Sample time as Unix epoch milliseconds.</summary>
    public long Timestamp { get; set; }
}

/// <summary>
/// Station production KPI update published on SignalR <c>StationTelemetryReceived</c>.
/// Carries only telemetry-derived values; ticket/SLA counts come from the REST endpoint.
/// Built from the station's merged snapshot (every PLC source's latest values), so a null field is no data now: never
/// reported, or its PLC source stopped reporting it (bad quality). Clients clear the value; a field this DTO does not
/// carry (dynamics, line, ticket counts) keeps theirs.
/// </summary>
public class StationTelemetryBroadcastDto
{
    public string StationId { get; set; } = string.Empty;
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public double? Oee { get; set; }
    public double? Availability { get; set; }
    public double? Performance { get; set; }
    public double? Quality { get; set; }
    public double? Yield { get; set; }
    public double? PartsPerHour { get; set; }
    public double? TargetPartsPerHour { get; set; }
    public double? CycleTimeSeconds { get; set; }
    public double? TargetCycleTimeSeconds { get; set; }
    public long? TotalPartsProduced { get; set; }
    public long? ScrapParts { get; set; }
    public string? OperationalStatus { get; set; }
    public DateTimeOffset? LastTelemetryAt { get; set; }
}

/// <summary>
/// SignalR payload of <c>AgentLifecycleChanged</c>: an agent lifecycle / power report was ingested
/// (contract "heimdall.lifecycle/1"). Sent to the client PC's organisation group and platform administrators.
/// </summary>
public sealed record AgentLifecycleBroadcastDto
{
    /// <summary>The client PC the agent runs on.</summary>
    public System.Guid ClientPcId { get; init; }
    public string MachineIdentifier { get; init; } = string.Empty;
    public string? Hostname { get; init; }
    /// <summary>Reported phase: started, online, stopping, connection_lost, recovered.</summary>
    public string Phase { get; init; } = string.Empty;
    /// <summary>Folded state after the report: online, stopped, offline (unchanged for a late last will).</summary>
    public string? State { get; init; }
    public string Level { get; init; } = string.Empty;
    public string Message { get; init; } = string.Empty;
    public string SessionId { get; init; } = string.Empty;
    /// <summary>For "started": how the previous run ended (agent_crash, os_shutdown, ...).</summary>
    public string? PreviousRunClassification { get; init; }
    /// <summary>For "stopping": why the agent stops (service_restart, os_shutdown, ...) and who initiated it.</summary>
    public string? StopReason { get; init; }
    public string? StopInitiator { get; init; }
    public System.DateTimeOffset AtUtc { get; init; }
}

/// <summary>
/// SignalR <c>AlertRaised</c> payload: an alert rule fired for a station (sent to the station's
/// organization group and platform administrators). Enum values are their names.
/// </summary>
public class AlertRaisedBroadcastDto
{
    public Guid AlertId { get; set; }
    public Guid RuleId { get; set; }
    public string RuleName { get; set; } = string.Empty;
    public string StationId { get; set; } = string.Empty;
    public string? OrganizationId { get; set; }
    /// <summary>MetricThreshold | TelemetryStale | OpenTickets.</summary>
    public string ConditionType { get; set; } = string.Empty;
    /// <summary>Info | Warning | Critical.</summary>
    public string Severity { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;
    public double? ObservedValue { get; set; }
    public double? Threshold { get; set; }
    public DateTimeOffset TriggeredAt { get; set; }
}
