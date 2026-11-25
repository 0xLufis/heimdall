namespace Heimdall.Agent.Daemon.Infrastructure.Plc;

using System;
using System.Collections.Generic;
using Heimdall.Agent.Daemon.Configuration;
using Heimdall.Agent.Daemon.Runtime.Evaluation;
using Heimdall.Shared.Protos.Telemetry;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;

/// <summary>
/// Turns the latest values of a driver into the <see cref="AdsPlcMemoryBlock"/> the backend ingests
/// on <c>plc_memory</c>: a structured value with one field per good point (in configuration order, so
/// unchanged values hash the same for the backend's change gate), no raw memory, and metadata naming
/// the driver and, when configured, the station. When every point the driver has read is bad, the block still goes out
/// with the same source identity (address, symbol) but no field and <see cref="QualityCode.QualityBad"/>: the backend
/// then clears the block's station values at once (a block that carries no station field removes its source) instead
/// of keeping the last good ones until its staleness window. A bad point's last value is never sent.
/// </summary>
public static class PlcMemoryBlockBuilder
{
    /// <summary>
    /// The block of the driver's good values; an empty block of <see cref="QualityCode.QualityBad"/> when points were read
    /// but none is good now (see <see cref="CarriesValues"/>); null before the driver has read any point (nothing to say yet).
    /// </summary>
    public static AdsPlcMemoryBlock? Build(PlcDriverConfig config, IReadOnlyDictionary<string, PlcPointSample> values)
    {
        var fields = new Dictionary<string, object>(StringComparer.Ordinal);
        DateTimeOffset newest = DateTimeOffset.MinValue;
        DateTimeOffset newestRead = DateTimeOffset.MinValue;
        int good = 0, read = 0;
        foreach (var point in config.Points)
        {
            if (!values.TryGetValue(point.Field, out var sample)) continue;
            read++;
            if (sample.Timestamp > newestRead) newestRead = sample.Timestamp;
            if (!sample.IsGood || sample.Value == null) continue;
            fields[point.Field] = sample.Value;
            good++;
            if (sample.Timestamp > newest) newest = sample.Timestamp;
        }
        if (read == 0) return null;
        // All bad: no field (never a bad point's last value), stamped with the newest point's time.
        if (good == 0) newest = newestRead;

        var (amsNetId, amsPort) = config.Kind == PlcDriverKinds.Ads ? SplitAmsAddress(config.Endpoint) : (string.Empty, 0u);
        var block = new AdsPlcMemoryBlock
        {
            AmsNetId = amsNetId,
            AmsPort = amsPort,
            RawMemory = ByteString.Empty,
            Timestamp = Timestamp.FromDateTimeOffset(newest),
            SymbolName = config.EffectiveSymbolName,
            PlcTypeName = $"Heimdall.{config.Kind}",
            Quality = good == 0 ? QualityCode.QualityBad : good == config.Points.Count ? QualityCode.QualityGood : QualityCode.QualityUncertain,
            StructuredValue = TypedTelemetryConverter.ToTelemetryValue(fields)
        };
        block.Metadata["Driver"] = config.Name;
        block.Metadata["DriverKind"] = config.Kind;
        block.Metadata["Endpoint"] = config.Endpoint;
        if (!string.IsNullOrWhiteSpace(config.StationId)) block.Metadata["StationId"] = config.StationId.Trim();
        return block;
    }

    /// <summary>True when <paramref name="block"/> carries at least one good value (not the empty all-bad block).</summary>
    public static bool CarriesValues(AdsPlcMemoryBlock block) =>
        block.Quality != QualityCode.QualityBad && block.StructuredValue?.StructValue?.Fields.Count > 0;

    /// <summary>Splits <c>5.80.201.44.1.1:851</c> into Net ID and port (851 when absent).</summary>
    public static (string NetId, uint Port) SplitAmsAddress(string endpoint)
    {
        var text = (endpoint ?? string.Empty).Trim();
        int colon = text.LastIndexOf(':');
        if (colon > 0 && uint.TryParse(text[(colon + 1)..], out var port)) return (text[..colon], port);
        return (text, 851u);
    }
}
