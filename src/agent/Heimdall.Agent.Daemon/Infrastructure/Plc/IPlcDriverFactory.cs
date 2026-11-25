namespace Heimdall.Agent.Daemon.Infrastructure.Plc;

using Heimdall.Agent.Daemon.Configuration;

/// <summary>Creates the driver for a configured PLC connection.</summary>
public interface IPlcDriverFactory
{
    /// <summary>Null when the kind is unknown or cannot run on this host (the reason is logged).</summary>
    IPlcDriver? Create(PlcDriverConfig config, AgentConfig agentConfig);
}
