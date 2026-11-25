namespace Heimdall.Contracts.Mqtt;

using System;

/// <summary>
/// MQTT user names Heimdall clients connect with. An edge agent (or the fleet simulator) connects as
/// <c>heimdall_agent:{machineIdentifier}</c> with the agent key as password; the embedded broker binds the
/// connection to that machine identifier and lets it publish and subscribe only on that device's topics.
/// </summary>
public static class MqttUserNames
{
    /// <summary>Prefix of an agent's user name; the device's machine identifier follows it.</summary>
    public const string AgentUserNamePrefix = "heimdall_agent:";

    /// <summary>User name of agents older than the topic ACL (no machine identifier: not bound to a device).</summary>
    public const string LegacyAgentUserName = "heimdall_agent";

    /// <summary>User name of the backend's ingestion client.</summary>
    public const string BackendUserName = "heimdall_backend";

    /// <summary>Longest machine identifier accepted in a user name.</summary>
    public const int MaxMachineIdentifierLength = 200;

    /// <summary>The user name an agent with <paramref name="machineIdentifier"/> connects with.</summary>
    public static string AgentUserName(string machineIdentifier) => AgentUserNamePrefix + machineIdentifier.Trim();

    /// <summary>
    /// The machine identifier an agent user name carries. False for any other user name and for an empty,
    /// over-long or wildcard-bearing identifier.
    /// </summary>
    public static bool TryParseAgentUserName(string? userName, out string machineIdentifier)
    {
        machineIdentifier = string.Empty;
        if (userName == null || !userName.StartsWith(AgentUserNamePrefix, StringComparison.Ordinal)) return false;
        var id = userName[AgentUserNamePrefix.Length..].Trim();
        if (id.Length == 0 || id.Length > MaxMachineIdentifierLength) return false;
        if (id.IndexOfAny(['+', '#', '/', '\0']) >= 0) return false;
        machineIdentifier = id;
        return true;
    }
}
