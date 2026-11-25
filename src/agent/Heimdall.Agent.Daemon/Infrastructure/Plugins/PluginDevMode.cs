#if HEIMDALL_DEV
namespace Heimdall.Agent.Daemon.Infrastructure.Plugins;

using System;

/// <summary>
/// Development builds only: plugin "dev mode" installs, loads and runs plugins without the double signature (unsigned,
/// single-signed or legacy server-key signed; reported as sandboxed). It applies in the Development and Test
/// environments, and with the local <c>AllowUnsignedPlugins</c> switch in any environment but Production (a remote
/// configuration update cannot turn the switch on). Production and Staging agents without the switch, and every release
/// build, refuse such plugins: release builds do not contain this type (review plugins-02).
/// </summary>
public static class PluginDevMode
{
    public static bool IsActive(AgentConfig config)
    {
        string environment = config.Environment?.Trim() ?? string.Empty;
        if (string.Equals(environment, "Production", StringComparison.OrdinalIgnoreCase)) return false;
        return string.Equals(environment, "Development", StringComparison.OrdinalIgnoreCase)
               || string.Equals(environment, "Test", StringComparison.OrdinalIgnoreCase)
               || config.AllowUnsignedPlugins;
    }
}
#endif
