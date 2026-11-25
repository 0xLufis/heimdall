#if HEIMDALL_DEV
namespace Heimdall.Agent.Daemon.CommandHandling;

using System;

/// <summary>
/// Development builds only: <c>AllowUnsignedCommands</c> lets an agent without <c>ServerPublicKey</c> accept
/// unsigned commands, never in the Production environment (<c>AgentConfig.Environment</c>, the default).
/// Release builds do not contain this type, so they reject every command without a server key whatever
/// <c>agent.json</c> says.
/// </summary>
public static class UnsignedCommandsDevBypass
{
    public static bool IsActive(AgentConfig config) =>
        config.AllowUnsignedCommands
        && string.IsNullOrEmpty(config.ServerPublicKey)
        && !string.Equals(config.Environment, "Production", StringComparison.OrdinalIgnoreCase);
}
#endif
