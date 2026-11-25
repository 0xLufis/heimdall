namespace Heimdall.Agent.Daemon.Extensions;

using System.Collections.Generic;
using Heimdall.Contracts.Extensions;

/// <summary>
/// Thread-safe registry for custom reporting components, telemetry metrics, and events.
/// </summary>
public interface IExtensionRegistry
{
    /// <summary>
    /// Registers or updates a custom component submission. Returns false if validation fails.
    /// </summary>
    bool RegisterOrUpdateComponent(CustomComponentSubmission submission, out string? error);

    /// <summary>
    /// Removes a custom component from reporting by its name.
    /// </summary>
    bool RemoveComponent(string componentName);

    /// <summary>
    /// Returns all currently unexpired, active custom components.
    /// </summary>
    IReadOnlyList<CustomComponentSubmission> GetActiveComponents();

    /// <summary>
    /// Queues the metric points of a submission for forwarding to the backend (MQTT telemetry channel). The queue is
    /// bounded: when it is full the oldest points are dropped and counted. False with the reason for an invalid submission.
    /// </summary>
    bool EnqueueTelemetry(CustomTelemetrySubmission telemetry, out string? error);

    /// <summary>Queues an operational event or alarm for forwarding (MQTT events channel), bounded like the telemetry.</summary>
    bool EnqueueEvent(CustomEventSubmission customEvent, out string? error);

    /// <summary>Takes up to <paramref name="max"/> queued points, oldest first.</summary>
    IReadOnlyList<ExtensionMetricPoint> TakeTelemetry(int max);

    /// <summary>Puts points whose forwarding failed back in front of the queue.</summary>
    void ReturnTelemetry(IReadOnlyList<ExtensionMetricPoint> points);

    /// <summary>Takes up to <paramref name="max"/> queued events, oldest first.</summary>
    IReadOnlyList<ExtensionEvent> TakeEvents(int max);

    /// <summary>Puts events whose forwarding failed back in front of the queue.</summary>
    void ReturnEvents(IReadOnlyList<ExtensionEvent> events);

    /// <summary>Queued and dropped points and events.</summary>
    ExtensionQueueCounters Counters { get; }

    /// <summary>Waits until something was queued, or <paramref name="timeout"/>.</summary>
    System.Threading.Tasks.Task<bool> WaitForQueuedAsync(System.TimeSpan timeout, System.Threading.CancellationToken cancellationToken);
}
