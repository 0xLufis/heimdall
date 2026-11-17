namespace App.Agent.Daemon.Infrastructure.Plc;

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
    /// Every point value of <paramref name="drivers"/> (only good, non-null ones when <paramref name="goodOnly"/>). A
    /// non-finite number (NaN, an infinity: a PLC division by zero, a server's "no reading") is null: JSON has no literal
    /// for it, and one such value made every serialization of the report throw (the IndustrialOT component, with the
    /// health of every PLC driver, was left out of each report, and the report could not be spooled).
    /// </summary>
    public static Dictionary<string, object?> Build(IEnumerable<IPlcDriver> drivers, bool goodOnly) =>
        drivers.SelectMany(d => d.Values.Values
                .Where(v => !goodOnly || (v.IsGood && v.Value != null))
                .Select(v => (Key: $"{d.Config.Name}.{v.Field}", Value: JsonSafe(v.Value))))
            .ToDictionary(v => v.Key, v => v.Value);

    /// <summary><paramref name="value"/>, or null for a NaN or infinite number.</summary>
    public static object? JsonSafe(object? value) => value switch
    {
        double d when !double.IsFinite(d) => null,
        float f when !float.IsFinite(f) => null,
        _ => value
    };
}
