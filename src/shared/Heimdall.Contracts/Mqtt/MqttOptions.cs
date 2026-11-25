namespace Heimdall.Contracts.Mqtt;

/// <summary>
/// Configuration options for MQTT broker connectivity, embedded broker hosting, and authentication.
/// </summary>
public class MqttOptions
{
    public const string SectionName = "Mqtt";

    /// <summary>
    /// Hostname or IP of the MQTT broker. Defaults to 127.0.0.1.
    /// Can be overridden via MQTT_BROKER_HOST environment variable.
    /// </summary>
    public string BrokerHost { get; set; } = "127.0.0.1";

    /// <summary>
    /// Port of the MQTT broker. Defaults to standard 1883.
    /// Can be overridden via MQTT_BROKER_PORT environment variable.
    /// </summary>
    public int BrokerPort { get; set; } = 1883;

    /// <summary>
    /// Optional Client ID for the MQTT connection. If null, a deterministic or random GUID will be generated.
    /// </summary>
    public string? ClientId { get; set; }

    /// <summary>
    /// Backend: user name of the ingestion client on an external broker (<c>MQTT_BACKEND_USERNAME</c>).
    /// Unused with the embedded broker, which trusts its in-process client by a per-process secret.
    /// </summary>
    public string? Username { get; set; }

    /// <summary>
    /// Backend: password of the ingestion client on an external broker (<c>MQTT_BACKEND_PASSWORD</c>).
    /// Without one the client falls back to <c>heimdall_backend</c> / the agent key.
    /// </summary>
    public string? Password { get; set; }

    /// <summary>
    /// Embedded broker: when true (default) an agent must connect as <c>heimdall_agent:{machineIdentifier}</c>
    /// and is bound to that device's topics. False admits agents older than the topic ACL (user name
    /// <c>heimdall_agent</c>) for an upgrade window: they may publish and subscribe on any single device's
    /// topics (no wildcards), so the cross-device isolation does not hold for them.
    /// <c>MQTT_REQUIRE_AGENT_IDENTITY</c> overrides it.
    /// </summary>
    public bool RequireAgentIdentity { get; set; } = true;

    /// <summary>
    /// Shared agent authentication key (validated against HEIMDALL_AGENT_KEY or MQTT 5 user properties).
    /// </summary>
    public string? AgentKey { get; set; }

    /// <summary>
    /// Whether TLS/SSL encryption is enabled for the MQTT connection. Defaults to false.
    /// </summary>
    public bool UseTls { get; set; } = false;

    /// <summary>
    /// Path to a custom CA certificate file for TLS verification.
    /// </summary>
    public string? CaCertificatePath { get; set; }

    /// <summary>
    /// Path to client certificate (.pfx / .crt) for mTLS authentication.
    /// </summary>
    public string? ClientCertificatePath { get; set; }

    /// <summary>
    /// Client certificate password if encrypted.
    /// </summary>
    public string? ClientCertificatePassword { get; set; }

    /// <summary>
    /// For the Backend: Whether to host an embedded MQTT broker directly inside the ASP.NET Core process.
    /// Defaults to true so Heimdall operates out-of-the-box in standalone and test environments.
    /// Can be disabled when using an external broker (e.g., Mosquitto, EMQX, HiveMQ) via MQTT_EMBEDDED_BROKER=false.
    /// </summary>
    public bool EmbeddedBrokerEnabled { get; set; } = true;

    /// <summary>
    /// Port for the embedded MQTT broker endpoint if enabled. Defaults to 1883.
    /// </summary>
    public int EmbeddedBrokerPort { get; set; } = 1883;

    /// <summary>
    /// Keep-alive period in seconds. Defaults to 30.
    /// </summary>
    public int KeepAliveSeconds { get; set; } = 30;

    /// <summary>
    /// Connection timeout in seconds. Defaults to 10.
    /// </summary>
    public int ConnectTimeoutSeconds { get; set; } = 10;

    /// <summary>
    /// How many devices the backend ingests at the same time. Messages of one device stay in order;
    /// 0 (default) uses the core count, clamped to 2..8. 1 restores strictly sequential ingestion.
    /// </summary>
    public int IngestionParallelism { get; set; } = 0;

    /// <summary>
    /// Pending messages kept per device before the oldest PLC block is dropped. System info and agent
    /// events are never dropped. Defaults to 256.
    /// </summary>
    public int IngestionLaneCapacity { get; set; } = 256;

    /// <summary>
    /// Payload bytes all device lanes may hold together before incoming messages are dropped (counted as
    /// <c>overflowed</c>). Defaults to 256 MiB. A lane also never holds more than twice
    /// <see cref="IngestionLaneCapacity"/> system info / event messages.
    /// </summary>
    public long IngestionMaxPendingBytes { get; set; } = 256L * 1024 * 1024;

    /// <summary>
    /// Largest MQTT packet the embedded broker reads (bytes, fixed header included). A client announcing a
    /// larger packet is disconnected before the packet is buffered. Defaults to 4 MiB;
    /// <c>MQTT_MAX_PACKET_SIZE</c> overrides it.
    /// </summary>
    public int MaxPacketSizeBytes { get; set; } = 4 * 1024 * 1024;

    /// <summary>
    /// When true (default), a pending PLC block is replaced by a newer block of the same symbol, so a
    /// backlog skips intermediate samples instead of growing.
    /// </summary>
    public bool CoalescePlcMemory { get; set; } = true;
}
