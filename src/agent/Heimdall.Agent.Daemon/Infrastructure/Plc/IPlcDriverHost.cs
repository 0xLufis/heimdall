namespace Heimdall.Agent.Daemon.Infrastructure.Plc;

using System.Collections.Generic;

/// <summary>The running PLC drivers (<see cref="PlcDriverHost"/>).</summary>
public interface IPlcDriverHost
{
    IReadOnlyList<IPlcDriver> Drivers { get; }

    IReadOnlyList<PlcDriverHealth> GetHealth();
}
