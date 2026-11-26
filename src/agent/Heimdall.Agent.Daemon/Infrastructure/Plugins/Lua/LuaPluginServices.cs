namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua;

using System;
using System.Collections.Generic;
using System.Net.Http;
using Heimdall.Agent.Daemon.Extensions;
using Heimdall.Agent.Daemon.Infrastructure.Plc;
using Heimdall.Agent.Daemon.Interfaces;

/// <summary>
/// The agent services the Lua API reaches (each optional where an agent or a test may run without it: the API then
/// answers <c>nil, "&lt;reason&gt;"</c>). One instance per agent, shared by every Lua plugin.
/// </summary>
public sealed class LuaPluginServices
{
    public LuaPluginServices(IConfigurationService configuration)
    {
        Configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
    }

    public IConfigurationService Configuration { get; }

    /// <summary>The running PLC drivers (<c>plc.*</c>, <c>on_telemetry</c>).</summary>
    public IPlcDriverHost? Plc { get; init; }

    /// <summary>
    /// Where every attempted <c>plc.write</c> / <c>plc.command</c> is recorded (agent log and durable audit outbox). Without
    /// it the agent cannot audit a write, so every write is refused.
    /// </summary>
    public IPlcWriteAudit? PlcWriteAudit { get; init; }

    /// <summary>The extension queues telemetry and events go through to the backend (<c>telemetry.emit</c>, <c>events.emit</c>).</summary>
    public IExtensionRegistry? Extensions { get; init; }

    /// <summary>This machine's identifier as reported to the backend (<c>agent.info().id</c>).</summary>
    public Func<string?>? MachineIdentifier { get; init; }

    /// <summary>CPU, memory and disk readings (<c>system.metrics()</c>).</summary>
    public ISystemMetricsProbe Metrics { get; init; } = new SystemMetricsProbe();

    /// <summary>Latest values the Lua plugins emitted (<c>telemetry.latest</c>).</summary>
    public LuaTelemetryHub TelemetryHub { get; init; } = new();

    /// <summary>
    /// Directories no Lua file function may touch even when an <c>fs.*</c> scope covers them (the agent's configuration,
    /// state, spool and install directories); a plugin's own data directory below them stays open to it.
    /// </summary>
    public IReadOnlyList<string> ProtectedDirectories { get; init; } = Array.Empty<string>();

    /// <summary>
    /// Where <c>agent.secret(name)</c> reads: the Lua plugins' own namespace <c>HEIMDALL_PLUGIN_SECRET_&lt;NAME&gt;</c>, never
    /// the agent's own <c>HEIMDALL_*</c> secrets (agent key, encryption key, local API key, the kiosk terminal token).
    /// </summary>
    public IPluginSecretProvider Secrets { get; init; } = new LuaPluginSecretProvider();

    /// <summary>
    /// Builds the handler of one <c>http.request</c>: <c>loopbackOnly</c> = connect to loopback addresses only. Null = the
    /// default <see cref="LuaHttpHandlers.Create"/> (tests replace it).
    /// </summary>
    public Func<bool, HttpMessageHandler>? HttpHandlerFactory { get; init; }

    public TimeProvider Time { get; init; } = TimeProvider.System;

    /// <summary>The agent's version (<c>agent.info().version</c>).</summary>
    public string AgentVersion { get; init; } = Lifecycle.AgentSession.CurrentAgentVersion();
}
