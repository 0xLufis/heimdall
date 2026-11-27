namespace Heimdall.Backend.Api.Services.Mqtt;

using System;
using Heimdall.Contracts.Mqtt;

/// <summary>Who an embedded-broker connection is, decided once when it connects.</summary>
public enum MqttClientKind
{
    /// <summary>The backend's own ingestion client (in-process credential): every topic.</summary>
    Backend,

    /// <summary>An agent bound to one machine identifier: only that device's topics.</summary>
    Agent,

    /// <summary>
    /// An agent older than the topic ACL (user name without a machine identifier), admitted only while
    /// <see cref="MqttOptions.RequireAgentIdentity"/> is off: any single device's topics, never wildcards.
    /// </summary>
    LegacyAgent
}

/// <summary>The identity a broker session carries (stored in the session items at connect).</summary>
public sealed record MqttClientIdentity(MqttClientKind Kind, string? MachineTopicId)
{
    /// <summary>Session item key holding the identity.</summary>
    public const string SessionItemKey = "heimdall.mqtt.identity";

    public static readonly MqttClientIdentity Backend = new(MqttClientKind.Backend, null);
    public static readonly MqttClientIdentity Legacy = new(MqttClientKind.LegacyAgent, null);

    public static MqttClientIdentity ForAgent(string machineIdentifier) =>
        new(MqttClientKind.Agent, MqttTopics.SanitizeIdentifier(machineIdentifier));
}

/// <summary>
/// Topic ACL of the embedded broker. An agent publishes only its own device's report channels and
/// subscribes only to its own command topic; the backend client is unrestricted.
/// </summary>
public static class MqttTopicAuthorization
{
    private static readonly string[] AgentPublishChannels =
    {
        MqttTopics.SystemInfoChannel, MqttTopics.PlcMemoryChannel, MqttTopics.TelemetryChannel, MqttTopics.EventsChannel
    };

    /// <summary>Whether <paramref name="identity"/> may publish (or leave as its last will) a message on <paramref name="topic"/>.</summary>
    /// <param name="identity">The session's identity.</param>
    /// <param name="topic">The topic.</param>
    /// <param name="isPinned">
    /// Devices pinned to their certificate: a legacy session (no device binding) may not use their topics, since the shared
    /// key no longer admits them.
    /// </param>
    public static bool MayPublish(MqttClientIdentity? identity, string? topic, Func<string, bool>? isPinned = null)
    {
        if (identity == null || string.IsNullOrEmpty(topic)) return false;
        if (identity.Kind == MqttClientKind.Backend) return true;
        if (!TrySplitDeviceTopic(topic, out var device, out var channel)) return false;
        if (Array.IndexOf(AgentPublishChannels, channel) < 0) return false;
        return OwnsDevice(identity, device, isPinned);
    }

    /// <summary>Whether <paramref name="identity"/> may subscribe to <paramref name="topicFilter"/> (wildcards are refused to agents).</summary>
    /// <param name="identity">The session's identity.</param>
    /// <param name="topicFilter">The topic filter.</param>
    /// <param name="isPinned">Devices pinned to their certificate (see <see cref="MayPublish"/>).</param>
    public static bool MaySubscribe(MqttClientIdentity? identity, string? topicFilter, Func<string, bool>? isPinned = null)
    {
        if (identity == null || string.IsNullOrEmpty(topicFilter)) return false;
        if (identity.Kind == MqttClientKind.Backend) return true;
        if (!TrySplitDeviceTopic(topicFilter, out var device, out var channel)) return false;
        if (channel != MqttTopics.CommandsChannel) return false;
        return OwnsDevice(identity, device, isPinned);
    }

    /// <summary>Whether <paramref name="topic"/> is a device's certificate renewal topic (<see cref="MqttTopics.CertificateRenewalChannel"/>).</summary>
    public static bool IsCertificateRenewalTopic(string? topic) =>
        !string.IsNullOrEmpty(topic) && TrySplitDeviceTopic(topic, out _, out var channel) && channel == MqttTopics.CertificateRenewalChannel;

    /// <summary>
    /// Whether a session may request a renewal of its device certificate on <paramref name="topic"/>: only an agent bound to
    /// one device that proved itself with that device's certificate (never the shared key, never a legacy session), only on
    /// its own device's renewal topic. The request is never forwarded, so nobody else reads it.
    /// </summary>
    /// <param name="identity">The session's identity.</param>
    /// <param name="credential">How the session authenticated (null: legacy or backend).</param>
    /// <param name="topic">The topic.</param>
    public static bool MayRequestCertificateRenewal(MqttClientIdentity? identity, MqttDeviceCredential? credential, string? topic)
    {
        if (identity is not { Kind: MqttClientKind.Agent } || credential != MqttDeviceCredential.Certificate || string.IsNullOrEmpty(topic)) return false;
        if (!TrySplitDeviceTopic(topic, out var device, out var channel) || channel != MqttTopics.CertificateRenewalChannel) return false;
        return string.Equals(device, identity.MachineTopicId, StringComparison.Ordinal);
    }

    private static bool OwnsDevice(MqttClientIdentity identity, string device, Func<string, bool>? isPinned) =>
        identity.Kind == MqttClientKind.LegacyAgent
            ? isPinned?.Invoke(device) != true
            : string.Equals(device, identity.MachineTopicId, StringComparison.Ordinal);

    /// <summary>
    /// Splits <c>heimdall/devices/{device}/{channel}</c> (exactly four levels, no wildcard anywhere, no
    /// empty level).
    /// </summary>
    private static bool TrySplitDeviceTopic(string topic, out string device, out string channel)
    {
        device = channel = string.Empty;
        if (topic.IndexOfAny(['+', '#', '\0']) >= 0) return false;
        var parts = topic.Split('/');
        if (parts.Length != 4 || parts[0] != "heimdall" || parts[1] != "devices") return false;
        if (parts[2].Length == 0 || parts[3].Length == 0) return false;
        device = parts[2];
        channel = parts[3];
        return true;
    }
}
