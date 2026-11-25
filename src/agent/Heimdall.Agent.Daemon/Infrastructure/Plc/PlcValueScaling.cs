namespace Heimdall.Agent.Daemon.Infrastructure.Plc;

using System;
using Heimdall.Agent.Daemon.Configuration;

/// <summary>Applies <see cref="PlcPointConfig.Scale"/> and <see cref="PlcPointConfig.Offset"/> to numeric values.</summary>
public static class PlcValueScaling
{
    public static object? Apply(PlcPointConfig point, object? raw)
    {
        if (raw == null || (point.Scale == 1.0 && point.Offset == 0.0)) return raw;
        double? number = raw switch
        {
            sbyte v => v,
            byte v => v,
            short v => v,
            ushort v => v,
            int v => v,
            uint v => v,
            long v => v,
            ulong v => v,
            float v => v,
            double v => v,
            decimal v => (double)v,
            _ => null
        };
        return number is { } n ? (n * point.Scale) + point.Offset : raw;
    }
}
