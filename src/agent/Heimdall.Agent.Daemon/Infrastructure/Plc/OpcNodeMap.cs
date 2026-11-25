namespace Heimdall.Agent.Daemon.Infrastructure.Plc;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The OPC UA drivers' current values by node key: the <c>OpcNodes</c> of the system report's IndustrialOT component and
/// the debug <c>opc.nodes</c> of <c>GET /api/status</c>.
/// </summary>
public static class OpcNodeMap
{
    /// <summary>
    /// Every point value of <paramref name="drivers"/> (only good, non-null ones when <paramref name="goodOnly"/>), keyed
    /// <see cref="Key"/>. A non-finite number (NaN, an infinity: a PLC division by zero, a server's "no reading") is null:
    /// JSON has no literal for it, and one such value made every serialization of the report throw (the IndustrialOT
    /// component, with the health of every PLC driver, was left out of each report, and the report could not be spooled).
    /// </summary>
    public static Dictionary<string, object?> Build(IEnumerable<IPlcDriver> drivers, bool goodOnly)
    {
        var nodes = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var driver in drivers)
        {
            foreach (var sample in driver.Values.Values)
            {
                if (goodOnly && (!sample.IsGood || sample.Value == null)) continue;
                // Unique by construction (see Key); the first value wins should a configuration bypass the validator.
                nodes.TryAdd(Key(driver.Config.Name, sample.Field), JsonSafe(sample.Value));
            }
        }
        return nodes;
    }

    /// <summary>
    /// <c>{driver}/{field}</c>. Driver names and field names may both contain dots (<c>PlcDriverConfigValidator</c>), so
    /// <c>{driver}.{field}</c> made driver "press.line" with field "Speed" and driver "press" with field "line.Speed" the
    /// same key, and building the map threw on every cycle, so no system report was sent at all. Neither may contain '/'.
    /// </summary>
    public static string Key(string driver, string field) => $"{driver}/{field}";

    /// <summary><paramref name="value"/>, or null for a NaN or infinite number.</summary>
    public static object? JsonSafe(object? value) => value switch
    {
        double d when !double.IsFinite(d) => null,
        float f when !float.IsFinite(f) => null,
        _ => value
    };
}
