namespace Heimdall.Backend.Api.Services;

using System;
using System.Collections.Concurrent;
using Heimdall.Shared.Protos;

/// <summary>
/// Tells a live system-info report from one an agent replays from its offline spool after an outage, and dates a
/// replayed one. Agents that send <c>SystemInfoRequest.replayed</c> say it themselves; for older agents a report whose
/// time (by the agent's clock) is more than a second older than the device's latest live report counts as replayed.
/// A replayed report's values are dated on the backend's clock: its own time plus the device's clock offset (receive
/// time minus agent time of its latest live report). The latest live report per device is kept in memory per backend
/// process, so after a restart a device's first report counts as live and replays are dated by the agent's clock.
/// </summary>
public static class AgentReportReplay
{
    private static readonly ConcurrentDictionary<string, (DateTimeOffset AgentTime, DateTimeOffset ReceivedAt)> Latest = new(StringComparer.Ordinal);
    private static readonly TimeSpan Tolerance = TimeSpan.FromSeconds(1);
    private const int MaxDevices = 100_000;

    /// <summary>Classifies an authenticated report received at <paramref name="receivedAt"/> and remembers a live one.</summary>
    public static AgentReportTiming Classify(SystemInfoRequest request, DateTimeOffset receivedAt)
    {
        var device = request.MachineIdentifier?.Trim();
        var agentTime = AgentTime(request);
        (DateTimeOffset AgentTime, DateTimeOffset ReceivedAt) latest = default;
        var known = !string.IsNullOrEmpty(device) && Latest.TryGetValue(device, out latest);

        var replay = request.HasReplayed
            ? request.Replayed
            : known && agentTime is { } reported && reported < latest.AgentTime - Tolerance;
        if (replay)
        {
            DateTimeOffset? sampledAt = agentTime is { } measured && known ? measured + (latest.ReceivedAt - latest.AgentTime) : agentTime;
            return new AgentReportTiming(true, sampledAt is { } at && at <= receivedAt ? at : null);
        }

        if (!string.IsNullOrEmpty(device) && agentTime is { } now)
        {
            if (Latest.Count >= MaxDevices && !known) Latest.Clear();
            Latest[device] = (now, receivedAt);
        }
        return new AgentReportTiming(false, receivedAt);
    }

    /// <summary>The report's own time (the agent's clock); null when missing or outside the range a DateTime can hold.</summary>
    public static DateTimeOffset? AgentTime(SystemInfoRequest request)
    {
        if (request.LastOnline == null) return null;
        try
        {
            return request.LastOnline.ToDateTimeOffset();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }
}

/// <summary>How the backend dates a system-info report.</summary>
/// <param name="IsReplay">The agent sent it from its spool: its values are not current.</param>
/// <param name="SampledAt">
/// When its values were measured, on the backend's clock: the receive time of a live report; for a replayed one its own
/// time corrected by the device's clock offset, or null when that is unknown or later than its arrival (its values are
/// then not filed).
/// </param>
public readonly record struct AgentReportTiming(bool IsReplay, DateTimeOffset? SampledAt);
