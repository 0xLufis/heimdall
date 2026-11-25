namespace Heimdall.Agent.Daemon.Infrastructure.OpcPubSub;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// One received NetworkMessage: the MQTT payload or UDP datagram and where it came from (topic or sender).
/// <paramref name="RefusedLength"/> is set, with an empty payload, for a message the transport did not copy
/// because it is larger than <see cref="OpcUaPubSubPlcDriver.MaxMessageBytes"/>.
/// </summary>
public readonly record struct PubSubRawMessage(byte[] Payload, string Source, long? RefusedLength = null);

/// <summary>
/// Receives OPC UA PubSub NetworkMessages for <see cref="OpcUaPubSubPlcDriver"/>. One instance serves
/// one connection attempt.
/// </summary>
public interface IOpcUaPubSubTransport : IAsyncDisposable
{
    /// <summary>
    /// Connects (broker session and subscriptions, or the bound socket), calls <paramref name="onConnected"/>,
    /// then hands every message to <paramref name="onMessage"/>, one at a time, until the connection is lost
    /// (returns or throws) or <paramref name="cancellationToken"/> is cancelled.
    /// </summary>
    Task RunAsync(Action onConnected, Action<PubSubRawMessage> onMessage, CancellationToken cancellationToken);
}
