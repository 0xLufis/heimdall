namespace Heimdall.Agent.Daemon.Infrastructure;

using System;
using Heimdall.Contracts.Security;

/// <summary>
/// The pre-shared agent key this agent presents to the backend: the MQTT password and the
/// <see cref="AgentCredentials.HttpHeaderName"/> header on agent HTTP calls.
/// </summary>
public static class AgentKey
{
    /// <summary><c>HEIMDALL_AGENT_KEY</c>, or the development key (accepted by a Development / Test backend only).</summary>
    public static string Current()
        => Environment.GetEnvironmentVariable(AgentCredentials.KeyEnvironmentVariable) ?? AgentCredentials.DevelopmentKey;
}
