namespace Heimdall.Backend.Api.Services.Telemetry;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Heimdall.Shared.Protos.Telemetry;

/// <summary>A station a controller is bound to, with the identifiers a data point's symbol path may name.</summary>
public sealed record DataPointStation(Guid Id, string? OrganizationId, IReadOnlyList<string> Identifiers);

/// <summary>Numeric values of one station from one batch (last value per metric) and the newest point time.</summary>
public sealed record RoutedStationPoints(DataPointStation Station, IReadOnlyList<(string Metric, double Value)> Metrics, DateTimeOffset SampledAt);

/// <summary>Outcome of <see cref="TelemetryDataPointRouter.Route"/>.</summary>
public sealed record RoutedDataPoints(IReadOnlyList<RoutedStationPoints> Stations, int Unattributed, int Skipped, int Dropped);

/// <summary>
/// Routes the generic data points of a telemetry batch (<see cref="TelemetryBatchDecoder"/>) to stations, so they
/// reach the same consumers as PLC-block station telemetry (alert rules, minute history, Lua TelemetryChange).
/// <list type="bullet">
///   <item>Only good or uncertain numeric values (bool as 0/1, integers, floats; not NaN / infinity) are routed;
///   strings, structures and bad-quality points are skipped.</item>
///   <item>Attribution: a station whose id, custom identifier, floor-plan handle or name is a segment of the symbol
///   path (the part of <c>canonical_key</c> after the last <c>:</c>, split on <c>.</c>); otherwise the controller's
///   only station; otherwise the point is unattributed.</item>
///   <item>Metric key: <c>dp.</c> + the lower-cased symbol path (<see cref="MetricKey"/>), so it never collides with
///   the PLC-block metrics (<c>oee_pct</c>, ...).</item>
///   <item>At most <see cref="MaxMetricsPerBatch"/> metrics per batch are routed (the rest is counted as dropped),
///   bounding the per-batch fan-out into sinks and Lua.</item>
/// </list>
/// </summary>
public static class TelemetryDataPointRouter
{
    public const string MetricPrefix = "dp.";
    /// <summary>Column size of <c>station_telemetry_minutes.metric</c>.</summary>
    public const int MaxMetricLength = 64;
    public const int MaxMetricsPerBatch = 200;

    public static RoutedDataPoints Route(IEnumerable<TelemetryDataPoint> points, IReadOnlyList<DataPointStation> stations, DateTimeOffset now)
    {
        var perStation = new Dictionary<Guid, (DataPointStation Station, Dictionary<string, double> Metrics, DateTimeOffset At)>();
        int unattributed = 0, skipped = 0, dropped = 0, routed = 0;
        foreach (var point in points)
        {
            if (point.Quality is not (QualityCode.QualityGood or QualityCode.QualityUncertain) || !TryNumeric(point.Value, out var value))
            {
                skipped++;
                continue;
            }
            var symbol = SymbolPath(point.CanonicalKey);
            if (symbol.Length == 0)
            {
                skipped++;
                continue;
            }
            var station = Attribute(symbol, stations);
            if (station == null)
            {
                unattributed++;
                continue;
            }

            var metric = MetricKey(symbol);
            if (!perStation.TryGetValue(station.Id, out var entry))
            {
                entry = (station, new Dictionary<string, double>(StringComparer.Ordinal), DateTimeOffset.MinValue);
            }
            if (!entry.Metrics.ContainsKey(metric))
            {
                if (routed >= MaxMetricsPerBatch)
                {
                    dropped++;
                    continue;
                }
                routed++;
            }
            entry.Metrics[metric] = value;
            var at = point.Timestamp?.ToDateTimeOffset() ?? now;
            if (at > now) at = now;
            perStation[station.Id] = (entry.Station, entry.Metrics, at > entry.At ? at : entry.At);
        }

        var result = perStation.Values
            .Select(e => new RoutedStationPoints(e.Station, e.Metrics.Select(m => (m.Key, m.Value)).ToList(), e.At == DateTimeOffset.MinValue ? now : e.At))
            .ToList();
        return new RoutedDataPoints(result, unattributed, skipped, dropped);
    }

    /// <summary>The symbol path of a canonical key (<c>Beckhoff.Ads:1.2.3.4.1.1:851:MAIN.St1.Temp</c> -> <c>MAIN.St1.Temp</c>).</summary>
    public static string SymbolPath(string? canonicalKey)
    {
        if (string.IsNullOrWhiteSpace(canonicalKey)) return string.Empty;
        var colon = canonicalKey.LastIndexOf(':');
        return canonicalKey[(colon + 1)..].Trim();
    }

    /// <summary>
    /// <c>dp.</c> + lower-cased symbol path limited to <c>[a-z0-9._-]</c>; longer than <see cref="MaxMetricLength"/>,
    /// its tail is kept with a short hash of the whole path so distinct paths stay distinct.
    /// </summary>
    public static string MetricKey(string symbolPath)
    {
        var cleaned = new string(symbolPath.ToLowerInvariant().Select(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' ? c : '_').ToArray());
        var key = MetricPrefix + cleaned;
        if (key.Length <= MaxMetricLength) return key;
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(cleaned)))[..8].ToLowerInvariant();
        var room = MaxMetricLength - MetricPrefix.Length - hash.Length - 1;
        return MetricPrefix + hash + "~" + cleaned[^room..];
    }

    private static DataPointStation? Attribute(string symbolPath, IReadOnlyList<DataPointStation> stations)
    {
        if (stations.Count == 0) return null;
        var segments = symbolPath.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var named = stations.Where(s => s.Identifiers.Any(id => segments.Any(seg => string.Equals(seg, id, StringComparison.OrdinalIgnoreCase)))).ToList();
        if (named.Count == 1) return named[0];
        return named.Count == 0 && stations.Count == 1 ? stations[0] : null;
    }

    private static bool TryNumeric(TelemetryValue? value, out double number)
    {
        number = value?.ValueCase switch
        {
            TelemetryValue.ValueOneofCase.BoolValue => value.BoolValue ? 1 : 0,
            TelemetryValue.ValueOneofCase.Int32Value => value.Int32Value,
            TelemetryValue.ValueOneofCase.Int64Value => value.Int64Value,
            TelemetryValue.ValueOneofCase.Uint32Value => value.Uint32Value,
            TelemetryValue.ValueOneofCase.Uint64Value => value.Uint64Value,
            TelemetryValue.ValueOneofCase.FloatValue => value.FloatValue,
            TelemetryValue.ValueOneofCase.DoubleValue => value.DoubleValue,
            _ => double.NaN
        };
        return double.IsFinite(number);
    }
}
