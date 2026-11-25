using System.Threading;
using System;
namespace Heimdall.Backend.Api.Services;

using System.Threading.Tasks;
using Heimdall.Shared.Protos;
using Heimdall.Shared.Protos.Telemetry;

/// <summary>
/// Service interface for processing incoming industrial telemetry, system inventory reports,
/// ADS PLC memory blocks, and diagnostic events over transport protocols (MQTT).
/// </summary>
public interface ITelemetryIngestionService
{
    /// <summary>
    /// Processes a full system information and inventory snapshot from an edge device.
    /// </summary>
    /// <param name="request">The Protobuf SystemInfoRequest payload.</param>
    /// <param name="callerAuthKey">Optional authentication key or token presented by caller.</param>
    /// <param name="receivedAt">When the report reached the backend (MQTT receive time; null: now). The per-minute history
    /// files a live report under this minute.</param>
    /// <param name="deliverCommands">
    /// Sends the response with the device's pending commands (the MQTT ingestion publishes it on the device's
    /// <c>commands</c> topic) and says whether that worked. The commands are marked delivered only then; otherwise they stay
    /// queued for the next report. Null: returning the response is the delivery.
    /// </param>
    /// <returns>A SystemInfoResponse containing processing status and the commands delivered with it.</returns>
    Task<SystemInfoResponse> ProcessSystemInfoAsync(SystemInfoRequest request, string? callerAuthKey = null, DateTimeOffset? receivedAt = null,
        Func<SystemInfoResponse, Task<bool>>? deliverCommands = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Processes a high-speed Beckhoff TwinCAT ADS PLC memory block unmarshalled into typed data.
    /// </summary>
    /// <param name="machineIdentifier">Machine identifier of the reporting edge device.</param>
    /// <param name="memoryBlock">The Protobuf AdsPlcMemoryBlock payload containing raw bytes and structured telemetry.</param>
    /// <param name="callerAuthKey">Optional authentication key presented by caller.</param>
    /// <param name="receivedAt">When the block reached the backend (MQTT receive time); station freshness and the
    /// change gate use it, so a processing backlog does not make old data look fresh. Null: now.</param>
    Task<bool> ProcessPlcMemoryAsync(string machineIdentifier, AdsPlcMemoryBlock memoryBlock, string? callerAuthKey = null, DateTimeOffset? receivedAt = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Processes a batch of Beckhoff TwinCAT ADS PLC memory blocks.
    /// </summary>
    Task<bool> ProcessPlcMemoryBatchAsync(AdsPlcMemoryBatch memoryBatch, string? callerAuthKey = null, DateTimeOffset? receivedAt = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Processes an agent event message (alarms, EtherCAT CRC errors, status notifications).
    /// </summary>
    Task<bool> ProcessAgentEventAsync(AgentEventMessage eventMessage, string? callerAuthKey = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Processes a compressed or uncompressed telemetry batch request.
    /// </summary>
    Task<TelemetryBatchResponse> ProcessTelemetryBatchAsync(TelemetryBatchRequest batchRequest, string? callerAuthKey = null, CancellationToken cancellationToken = default);
}
