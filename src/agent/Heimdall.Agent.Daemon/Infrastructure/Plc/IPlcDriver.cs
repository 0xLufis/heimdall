namespace Heimdall.Agent.Daemon.Infrastructure.Plc;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon.Configuration;

/// <summary>
/// A connection to one PLC (<see cref="PlcDriverConfig"/>). <see cref="RunAsync"/> connects, reads
/// the configured points and reconnects with back-off until it is cancelled; the latest values and the
/// health are read by <see cref="PlcDriverHost"/>, which publishes them.
/// </summary>
public interface IPlcDriver : IAsyncDisposable
{
    PlcDriverConfig Config { get; }

    /// <summary>Runs until <paramref name="cancellationToken"/> is cancelled. Never throws for connection errors.</summary>
    Task RunAsync(CancellationToken cancellationToken);

    /// <summary>The latest value of every point that was read at least once, keyed by field.</summary>
    IReadOnlyDictionary<string, PlcPointSample> Values { get; }

    /// <summary>Connection state and counters.</summary>
    PlcDriverHealth GetHealth();

    /// <summary>Records that the host published the values (for the health report).</summary>
    void RecordPublished(DateTimeOffset at);
}
