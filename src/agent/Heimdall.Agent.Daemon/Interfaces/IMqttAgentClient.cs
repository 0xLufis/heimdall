namespace Heimdall.Agent.Daemon.Interfaces;

using System;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Protos;
using Google.Protobuf;

/// <summary>How a publish ended.</summary>
public enum MqttPublishStatus
{
    /// <summary>The broker accepted the message.</summary>
    Delivered,

    /// <summary>Not delivered (no connection, timeout, connection lost); a retry may succeed.</summary>
    Failed,

    /// <summary>
    /// The broker answered with a reason that does not change on a retry (not authorized, topic or
    /// payload invalid).
    /// </summary>
    Refused
}

/// <summary>
/// Client interface for edge daemon MQTT communication, strongly-typed Protobuf publishing,
/// and server command dispatching.
/// </summary>
public interface IMqttAgentClient : IAsyncDisposable
{
    /// <summary>
    /// Indicates whether the edge client is actively connected to the MQTT broker.
    /// </summary>
    bool IsConnected { get; }

    /// <summary>
    /// Configured broker hostname or IP.
    /// </summary>
    string BrokerHost { get; }

    /// <summary>
    /// Configured broker port.
    /// </summary>
    int BrokerPort { get; }

    /// <summary>
    /// Connects or verifies active connection to the configured MQTT broker.
    /// </summary>
    Task<bool> EnsureConnectedAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Serializes a Protobuf message to binary bytes and publishes over MQTT.
    /// </summary>
    Task<bool> PublishProtobufAsync<T>(string topic, T message, int qos = 1, CancellationToken cancellationToken = default) where T : IMessage;

    /// <summary>
    /// Publishes raw binary payload to a specified topic.
    /// </summary>
    Task<bool> PublishRawAsync(string topic, byte[] payload, int qos = 1, CancellationToken cancellationToken = default);

    /// <summary>
    /// Publishes like <see cref="PublishRawAsync"/>, but tells a broker that refused the message apart
    /// from a delivery that failed: a refused message is refused again on every retry.
    /// </summary>
    async Task<MqttPublishStatus> PublishRawWithStatusAsync(string topic, byte[] payload, int qos = 1, CancellationToken cancellationToken = default)
        => await PublishRawAsync(topic, payload, qos, cancellationToken) ? MqttPublishStatus.Delivered : MqttPublishStatus.Failed;

    /// <summary>
    /// Subscribes to the device's command topic: heimdall/devices/{machineIdentifier}/commands.
    /// </summary>
    Task SubscribeToCommandsAsync(string machineIdentifier, Func<ServerCommand, Task> onCommandReceived, CancellationToken cancellationToken = default);

    /// <summary>
    /// Registers the MQTT Last Will published by the broker when the connection drops without a
    /// normal DISCONNECT. The payload factory is called on every connect, so each connection carries
    /// its own will. Applies from the next connect on.
    /// </summary>
    void ConfigureLastWill(string topic, Func<byte[]> payloadFactory) { }

    /// <summary>Disconnects with a normal DISCONNECT (the broker discards the last will).</summary>
    Task DisconnectGracefullyAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
}
