namespace App.Agent.Daemon.Infrastructure.Plc;

using System;
using System.Collections.Generic;
using App.Agent.Daemon.Configuration;
using App.Agent.Daemon.Runtime.Evaluation;
using App.Shared.Protos.Telemetry;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;

/// <summary>
/// Turns the latest values of a driver into the <see cref="AdsPlcMemoryBlock"/> the backend ingests
/// on <c>plc_memory</c>: a structured value with one field per good point (in configuration order, so
/// unchanged values hash the same for the backend's change gate), no raw memory, and metadata naming
/// the driver and, when configured, the station.
/// </summary>
public static class PlcMemoryBlockBuilder
{
    /// <summary>Null when no point currently has a good value (nothing is published then).</summary>
    public static AdsPlcMemoryBlock? Build(PlcDriverConfig config, IReadOnlyDictionary<string, PlcPointSample> values)
    {
        var fields = new Dictionary<string, object>(StringComparer.Ordinal);
        DateTimeOffset newest = DateTimeOffset.MinValue;
        int good = 0;
        foreach (var point in config.Points)
        {
            if (!values.TryGetValue(point.Field, out var sample) || !sample.IsGood || sample.Value == null) continue;
            fields[point.Field] = sample.Value;
            good++;
            if (sample.Timestamp > newest) newest = sample.Timestamp;
        }
        if (good == 0) return null;

        var (amsNetId, amsPort) = config.Kind == PlcDriverKinds.Ads ? SplitAmsAddress(config.Endpoint) : (string.Empty, 0u);
        var block = new AdsPlcMemoryBlock
        {
            AmsNetId = amsNetId,
            AmsPort = amsPort,
            RawMemory = ByteString.Empty,
            Timestamp = Timestamp.FromDateTimeOffset(newest),
            SymbolName = config.EffectiveSymbolName,
            PlcTypeName = $"Heimdall.{config.Kind}",
            Quality = good == config.Points.Count ? QualityCode.QualityGood : QualityCode.QualityUncertain,
            StructuredValue = TypedTelemetryConverter.ToTelemetryValue(fields)
        };
        block.Metadata["Driver"] = config.Name;
        block.Metadata["DriverKind"] = config.Kind;
        block.Metadata["Endpoint"] = config.Endpoint;
        if (!string.IsNullOrWhiteSpace(config.StationId)) block.Metadata["StationId"] = config.StationId.Trim();
        return block;
    }

    /// <summary>Splits <c>5.80.201.44.1.1:851</c> into Net ID and port (851 when absent).</summary>
    public static (string NetId, uint Port) SplitAmsAddress(string endpoint)
    {
        var text = (endpoint ?? string.Empty).Trim();
        int colon = text.LastIndexOf(':');
        if (colon > 0 && uint.TryParse(text[(colon + 1)..], out var port)) return (text[..colon], port);
        return (text, 851u);
    }
}
