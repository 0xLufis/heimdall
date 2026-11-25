namespace Heimdall.Agent.Daemon.Interfaces;

using System.Threading.Tasks;
using Heimdall.Shared.Protos;

/// <summary>
/// Service contract for dispatching gathered telemetry and inventory to the central backend.
/// </summary>
public interface ISystemInfoReporter
{
    /// <summary>
    /// Reports endpoint telemetry and inventory to the central backend (MQTT).
    /// </summary>
    Task<SystemInfoResponse?> ReportInfoAsync(SystemInfoData data);

    /// <summary>
    /// Returns the configuration service associated with this reporter.
    /// </summary>
    IConfigurationService GetConfigService();

    /// <summary>
    /// Triggers an immediate telemetry reporting cycle to the backend.
    /// </summary>
    Task<SystemInfoResponse?> TriggerSyncAsync();

    /// <summary>When a report last reached the broker since the agent started; null when none has.</summary>
    System.DateTimeOffset? LastReportDeliveredUtc => null;
}
