namespace Heimdall.Agent.Daemon.Domain.Recipes;

/// <summary>
/// 4-tier egress priority of a telemetry trigger result (<c>TelemetryTriggerEngine</c>); the priority bands are
/// described in docs/architecture/EDGE_AGENT_AND_PROTOCOLS.md, section 5.
/// </summary>
public enum EgressPriority
{
    P0_CriticalAlarm = 0,
    P1_HighOperational = 1,
    P2_MediumMetrics = 2,
    P3_LowInventory = 3
}
