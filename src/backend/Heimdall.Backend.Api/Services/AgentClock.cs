namespace Heimdall.Backend.Api.Services;

using System;
using System.Collections.Concurrent;
using Heimdall.Contracts.Security;

/// <summary>
/// How far each agent's clock is off the backend's: the receive time of its latest live report minus the time the
/// agent wrote into it. Signed commands carry the backend's time, and an agent rejects one issued more than
/// <see cref="CommandEnvelope.MaxClockSkew"/> in its future (and one expired by its own clock), so an agent whose clock
/// is more than that behind rejects every command. Kept in memory per backend process: unknown (null, "no data") until
/// a device's first live report after a start. Network and queueing delay count as the agent being behind; they are
/// seconds against a tolerance of minutes.
/// </summary>
public static class AgentClock
{
    /// <summary>Beyond this offset (either way) the device is flagged.</summary>
    public static readonly TimeSpan Tolerance = CommandEnvelope.MaxClockSkew;

    private static readonly ConcurrentDictionary<string, Reading> Latest = new(StringComparer.Ordinal);
    private const int MaxDevices = 100_000;

    /// <param name="Offset">Receive time minus agent time: positive when the agent's clock is behind.</param>
    public readonly record struct Reading(TimeSpan Offset, DateTimeOffset ReceivedAt)
    {
        public bool BeyondTolerance => Offset.Duration() > Tolerance;
    }

    /// <summary>
    /// Records the offset of a live report. Returns true when the device just went beyond the tolerance, false when it
    /// just came back within it, null when nothing changed (the first reading of a device within tolerance included).
    /// </summary>
    public static bool? Observe(string machineIdentifier, DateTimeOffset agentTime, DateTimeOffset receivedAt)
    {
        var reading = new Reading(receivedAt - agentTime, receivedAt);
        bool known = Latest.TryGetValue(machineIdentifier, out var previous);
        if (Latest.Count >= MaxDevices && !known) Latest.Clear();
        Latest[machineIdentifier] = reading;

        bool wasBeyond = known && previous.BeyondTolerance;
        if (reading.BeyondTolerance == wasBeyond) return null;
        return reading.BeyondTolerance;
    }

    /// <summary>The device's latest offset in whole seconds (positive: agent behind), or null when unknown.</summary>
    public static long? OffsetSeconds(string? machineIdentifier) =>
        !string.IsNullOrWhiteSpace(machineIdentifier) && Latest.TryGetValue(machineIdentifier.Trim(), out var reading)
            ? (long)Math.Round(reading.Offset.TotalSeconds)
            : null;

    /// <summary>"10 min 3 s behind" / "2 h 0 min ahead of" wording for an offset.</summary>
    public static string Describe(TimeSpan offset)
    {
        var size = offset.Duration();
        string amount = size >= TimeSpan.FromHours(1)
            ? $"{(int)size.TotalHours} h {size.Minutes} min"
            : $"{(int)size.TotalMinutes} min {size.Seconds} s";
        return offset >= TimeSpan.Zero ? $"{amount} behind" : $"{amount} ahead of";
    }

    /// <summary>Forgets every reading (tests).</summary>
    public static void Reset() => Latest.Clear();
}
