namespace Heimdall.Contracts.Security;

/// <summary>How an edge agent authenticates to the backend (MQTT password and HTTP header).</summary>
public static class AgentCredentials
{
    /// <summary>Environment variable holding the pre-shared agent key, on the agent and the backend.</summary>
    public const string KeyEnvironmentVariable = "HEIMDALL_AGENT_KEY";

    /// <summary>The key dev agents and the simulator send when none is configured (accepted in Development / Test only).</summary>
    public const string DevelopmentKey = "heimdall-dev-agent-key";

    /// <summary>HTTP header carrying the agent key on agent-to-backend HTTP calls (crash telemetry, recipe events).</summary>
    public const string HttpHeaderName = "X-Heimdall-Agent-Key";

    /// <summary>
    /// HTTP header naming the calling device's machine identifier on agent-key calls that act for one device
    /// (machine-raised tickets): the backend checks that the device is bound to the station it names.
    /// </summary>
    public const string MachineIdentifierHeaderName = "X-Heimdall-Machine-Identifier";
}
