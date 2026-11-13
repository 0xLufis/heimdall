namespace App.Agent.Daemon.Infrastructure.Plc;

using System;

/// <summary>Connection state of a PLC driver.</summary>
public enum PlcConnectionState
{
    /// <summary>Not started, or stopped.</summary>
    Stopped,
    /// <summary>Opening the connection / session.</summary>
    Connecting,
    /// <summary>Connected; values are being read.</summary>
    Connected,
    /// <summary>The connection failed or was lost; waiting before the next attempt.</summary>
    Reconnecting
}

/// <summary>The latest value of one configured point.</summary>
/// <param name="Field">Field name in the published structured value.</param>
/// <param name="Value">Value after scaling; null when it was never read.</param>
/// <param name="IsGood">False when the PLC reported a bad status or the connection is down.</param>
/// <param name="Timestamp">Source timestamp (PLC) or, when the protocol has none, the read time.</param>
public sealed record PlcPointSample(string Field, object? Value, bool IsGood, DateTimeOffset Timestamp);

/// <summary>Health of one driver, as shown in the local status API and sent in the system report.</summary>
public sealed record PlcDriverHealth
{
    public string Name { get; init; } = string.Empty;
    public string Kind { get; init; } = string.Empty;
    public string Endpoint { get; init; } = string.Empty;
    public string State { get; init; } = nameof(PlcConnectionState.Stopped);
    public bool Connected { get; init; }
    public DateTimeOffset? LastConnectedAt { get; init; }
    public DateTimeOffset? LastReadAt { get; init; }
    public DateTimeOffset? LastPublishedAt { get; init; }
    public long ReadCount { get; init; }
    public long ErrorCount { get; init; }
    public long ReconnectCount { get; init; }
    public long PublishCount { get; init; }
    public string? LastError { get; init; }
    public DateTimeOffset? LastErrorAt { get; init; }
    /// <summary>Protocol-specific status, e.g. <c>ADS state Run</c>.</summary>
    public string? Detail { get; init; }
    public int PointsConfigured { get; init; }
    public int PointsGood { get; init; }
}
