namespace Heimdall.Agent.Daemon.Infrastructure.OpcPubSub;

using global::Opc.Ua;
using Microsoft.Extensions.Logging;

/// <summary>OPC UA stack telemetry (logging) for the PubSub decoders, backed by the agent's logger factory.</summary>
public sealed class OpcUaPubSubTelemetryContext : TelemetryContextBase
{
    public OpcUaPubSubTelemetryContext(ILoggerFactory loggerFactory) : base(loggerFactory)
    {
    }
}
