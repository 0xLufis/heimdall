namespace Heimdall.Backend.Api.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Heimdall.Shared.Protos.Telemetry;

/// <summary>
/// Latest known production / dynamics telemetry for one station (machine), merged from every
/// ingested PLC block that carried station telemetry. Stored in the distributed cache under
/// <see cref="StationTelemetryStore.Key"/>; every measurement is null until a PLC reports it.
/// </summary>
public class StationTelemetrySnapshot
{
    public Guid MachineId { get; set; }
    public string? OrganizationId { get; set; }

    // Dynamics
    public double? VibrationMmS { get; set; }
    public double? SpindleRpm { get; set; }
    public double? CycleTimeMs { get; set; }
    public double? PowerKw { get; set; }
    public double? TemperatureC { get; set; }
    public double? FrequencyHz { get; set; }

    // Production
    public double? Availability { get; set; }
    public double? Performance { get; set; }
    public double? Quality { get; set; }
    public double? Oee { get; set; }
    public double? PartsPerHour { get; set; }
    public double? TargetPartsPerHour { get; set; }
    public double? CycleTimeSeconds { get; set; }
    public double? TargetCycleTimeSeconds { get; set; }
    public long? TotalPartsProduced { get; set; }
    public long? ScrapParts { get; set; }

    /// <summary>Machine runtime counter (operating hours) as reported by the PLC.</summary>
    public double? TotalMachineHours { get; set; }

    /// <summary>RUNNING | IDLE | WARNING | FAULTED | MAINTENANCE as reported by the PLC.</summary>
    public string? OperationalStatus { get; set; }

    /// <summary>When the newest block's data was current, never later than its arrival (<see cref="StationTelemetryExtractor.DataTime"/>).</summary>
    public DateTimeOffset? LastTelemetryAt { get; set; }

    /// <summary>
    /// The station fields each PLC source (<see cref="PlcMemoryChangeGate.Source"/>: device and symbol) reported in its latest
    /// block. A block replaces its source's fields: one the source reported before and now leaves out is cleared (no data)
    /// unless another source still reports it. The agent leaves a point out of its block while the point's quality is bad,
    /// so a failed sensor shows no value instead of its last good reading under an advancing <see cref="LastTelemetryAt"/>.
    /// </summary>
    public Dictionary<string, StationTelemetrySource> Sources { get; set; } = new(StringComparer.Ordinal);

    /// <summary>A source not heard from for this long no longer keeps a field it reported from being cleared.</summary>
    public static readonly TimeSpan SourceExpiry = TimeSpan.FromHours(1);

    /// <summary>First-pass yield from the reported counters, null without them.</summary>
    public double? Yield =>
        TotalPartsProduced is > 0 && ScrapParts is >= 0
            ? Math.Round((TotalPartsProduced.Value - Math.Min(ScrapParts.Value, TotalPartsProduced.Value)) * 100.0 / TotalPartsProduced.Value, 2)
            : null;

    /// <summary>Quality as reported, else first-pass yield.</summary>
    public double? EffectiveQuality => Quality ?? Yield;

    /// <summary>OEE as reported, else A x P x Q when all three are known.</summary>
    public double? EffectiveOee =>
        Oee ?? (Availability.HasValue && Performance.HasValue && EffectiveQuality.HasValue
            ? Math.Round(Availability.Value * Performance.Value * EffectiveQuality.Value / 10000.0, 2)
            : null);

    public double? EffectiveCycleTimeSeconds => CycleTimeSeconds ?? (CycleTimeMs.HasValue ? Math.Round(CycleTimeMs.Value / 1000.0, 3) : null);

    public bool HasDynamics =>
        VibrationMmS.HasValue || SpindleRpm.HasValue || CycleTimeMs.HasValue ||
        PowerKw.HasValue || TemperatureC.HasValue || FrequencyHz.HasValue;

    public bool HasProduction =>
        Availability.HasValue || Performance.HasValue || Quality.HasValue || Oee.HasValue ||
        PartsPerHour.HasValue || TargetPartsPerHour.HasValue || CycleTimeSeconds.HasValue ||
        TargetCycleTimeSeconds.HasValue || TotalPartsProduced.HasValue || ScrapParts.HasValue ||
        TotalMachineHours.HasValue || OperationalStatus != null;

    /// <summary>True for a production field (one <see cref="HasProduction"/> counts), by property name.</summary>
    public static bool IsProductionField(string field) => field is nameof(Availability) or nameof(Performance) or nameof(Quality)
        or nameof(Oee) or nameof(PartsPerHour) or nameof(TargetPartsPerHour) or nameof(CycleTimeSeconds) or nameof(TargetCycleTimeSeconds)
        or nameof(TotalPartsProduced) or nameof(ScrapParts) or nameof(TotalMachineHours) or nameof(OperationalStatus);

    /// <summary>The measurement fields that hold a value, by property name.</summary>
    public List<string> ReportedFields()
    {
        var fields = new List<string>();
        void Add(bool present, string name) { if (present) fields.Add(name); }
        Add(VibrationMmS.HasValue, nameof(VibrationMmS));
        Add(SpindleRpm.HasValue, nameof(SpindleRpm));
        Add(CycleTimeMs.HasValue, nameof(CycleTimeMs));
        Add(PowerKw.HasValue, nameof(PowerKw));
        Add(TemperatureC.HasValue, nameof(TemperatureC));
        Add(FrequencyHz.HasValue, nameof(FrequencyHz));
        Add(Availability.HasValue, nameof(Availability));
        Add(Performance.HasValue, nameof(Performance));
        Add(Quality.HasValue, nameof(Quality));
        Add(Oee.HasValue, nameof(Oee));
        Add(PartsPerHour.HasValue, nameof(PartsPerHour));
        Add(TargetPartsPerHour.HasValue, nameof(TargetPartsPerHour));
        Add(CycleTimeSeconds.HasValue, nameof(CycleTimeSeconds));
        Add(TargetCycleTimeSeconds.HasValue, nameof(TargetCycleTimeSeconds));
        Add(TotalPartsProduced.HasValue, nameof(TotalPartsProduced));
        Add(ScrapParts.HasValue, nameof(ScrapParts));
        Add(TotalMachineHours.HasValue, nameof(TotalMachineHours));
        Add(OperationalStatus != null, nameof(OperationalStatus));
        return fields;
    }

    /// <summary>Sets the measurement field <paramref name="field"/> (a property name) to null: no data.</summary>
    public void Clear(string field)
    {
        switch (field)
        {
            case nameof(VibrationMmS): VibrationMmS = null; break;
            case nameof(SpindleRpm): SpindleRpm = null; break;
            case nameof(CycleTimeMs): CycleTimeMs = null; break;
            case nameof(PowerKw): PowerKw = null; break;
            case nameof(TemperatureC): TemperatureC = null; break;
            case nameof(FrequencyHz): FrequencyHz = null; break;
            case nameof(Availability): Availability = null; break;
            case nameof(Performance): Performance = null; break;
            case nameof(Quality): Quality = null; break;
            case nameof(Oee): Oee = null; break;
            case nameof(PartsPerHour): PartsPerHour = null; break;
            case nameof(TargetPartsPerHour): TargetPartsPerHour = null; break;
            case nameof(CycleTimeSeconds): CycleTimeSeconds = null; break;
            case nameof(TargetCycleTimeSeconds): TargetCycleTimeSeconds = null; break;
            case nameof(TotalPartsProduced): TotalPartsProduced = null; break;
            case nameof(ScrapParts): ScrapParts = null; break;
            case nameof(TotalMachineHours): TotalMachineHours = null; break;
            case nameof(OperationalStatus): OperationalStatus = null; break;
        }
    }

    /// <summary>True for a dynamics field (one <see cref="HasDynamics"/> counts), by property name.</summary>
    public static bool IsDynamicsField(string field) => field is nameof(VibrationMmS) or nameof(SpindleRpm) or nameof(CycleTimeMs)
        or nameof(PowerKw) or nameof(TemperatureC) or nameof(FrequencyHz);

    /// <summary>
    /// Forgets PLC source <paramref name="source"/>: the fields it reported become no data unless another source still
    /// reports them. Used when the source's block no longer carries any station field. Returns what the source
    /// reported and what became no data; null for a source this snapshot does not know.
    /// </summary>
    public ExpiredStationSource? RemoveSource(string source)
    {
        if (Sources == null || !Sources.Remove(source, out var removed)) return null;
        var reportedElsewhere = Sources.Values.SelectMany(s => s.Fields).ToHashSet(StringComparer.Ordinal);
        var cleared = removed.Fields.Where(f => !reportedElsewhere.Contains(f)).ToList();
        foreach (var field in cleared) Clear(field);
        return new ExpiredStationSource(source, removed.Fields, cleared);
    }

    /// <summary>
    /// Removes every source not heard from within its <see cref="StationSourceStaleness.StaleAfter"/> window at
    /// <paramref name="now"/>. Their fields become no data unless a source that is still fresh reports them. Returns each
    /// expired source with the fields it reported and the fields that became no data.
    /// </summary>
    public List<ExpiredStationSource> ExpireStaleSources(DateTimeOffset now, StationSourceStaleness staleness)
    {
        var result = new List<ExpiredStationSource>();
        if (Sources == null || Sources.Count == 0) return result;
        var stale = Sources.Where(s => now - s.Value.At > staleness.StaleAfter(s.Value.IntervalSeconds)).ToList();
        // All stale sources go first, so one stale source never keeps another's field.
        foreach (var (source, _) in stale) Sources.Remove(source);
        var reportedElsewhere = Sources.Values.SelectMany(s => s.Fields).ToHashSet(StringComparer.Ordinal);
        foreach (var (source, state) in stale.OrderBy(s => s.Value.At))
        {
            var cleared = state.Fields.Where(f => !reportedElsewhere.Contains(f)).ToList();
            foreach (var field in cleared) Clear(field);
            result.Add(new ExpiredStationSource(source, state.Fields, cleared));
        }
        return result;
    }

    /// <summary>
    /// Merges a block's <paramref name="sample"/>: every non-null field is copied over this snapshot, and, when the block's
    /// <paramref name="source"/> is known, the fields that source reported before and now leaves out are cleared (see
    /// <see cref="Sources"/>). <see cref="LastTelemetryAt"/> only moves forward. Returns the cleared fields.
    /// </summary>
    public List<string> MergeFrom(StationTelemetrySnapshot sample, string? source = null, DateTimeOffset? receivedAt = null)
    {
        var cleared = new List<string>();
        if (source != null)
        {
            var at = receivedAt ?? sample.LastTelemetryAt ?? DateTimeOffset.UtcNow;
            var reported = sample.ReportedFields();
            Sources ??= new Dictionary<string, StationTelemetrySource>(StringComparer.Ordinal);
            foreach (var expired in Sources.Where(s => s.Key != source && at - s.Value.At > SourceExpiry).Select(s => s.Key).ToList()) Sources.Remove(expired);
            double? interval = null;
            if (Sources.TryGetValue(source, out var previous))
            {
                var reportedElsewhere = Sources.Where(s => s.Key != source).SelectMany(s => s.Value.Fields).ToHashSet(StringComparer.Ordinal);
                foreach (var field in previous.Fields.Where(f => !reported.Contains(f) && !reportedElsewhere.Contains(f)))
                {
                    Clear(field);
                    cleared.Add(field);
                }
                var gap = at - previous.At;
                interval = gap > TimeSpan.Zero && gap <= SourceExpiry ? gap.TotalSeconds : previous.IntervalSeconds;
            }
            Sources[source] = new StationTelemetrySource { Fields = reported, At = at, IntervalSeconds = interval };
        }

        VibrationMmS = sample.VibrationMmS ?? VibrationMmS;
        SpindleRpm = sample.SpindleRpm ?? SpindleRpm;
        CycleTimeMs = sample.CycleTimeMs ?? CycleTimeMs;
        PowerKw = sample.PowerKw ?? PowerKw;
        TemperatureC = sample.TemperatureC ?? TemperatureC;
        FrequencyHz = sample.FrequencyHz ?? FrequencyHz;
        Availability = sample.Availability ?? Availability;
        Performance = sample.Performance ?? Performance;
        Quality = sample.Quality ?? Quality;
        Oee = sample.Oee ?? Oee;
        PartsPerHour = sample.PartsPerHour ?? PartsPerHour;
        TargetPartsPerHour = sample.TargetPartsPerHour ?? TargetPartsPerHour;
        CycleTimeSeconds = sample.CycleTimeSeconds ?? CycleTimeSeconds;
        TargetCycleTimeSeconds = sample.TargetCycleTimeSeconds ?? TargetCycleTimeSeconds;
        TotalPartsProduced = sample.TotalPartsProduced ?? TotalPartsProduced;
        ScrapParts = sample.ScrapParts ?? ScrapParts;
        TotalMachineHours = sample.TotalMachineHours ?? TotalMachineHours;
        OperationalStatus = sample.OperationalStatus ?? OperationalStatus;
        LastTelemetryAt = StationFreshnessPolicy.Latest(sample.LastTelemetryAt, LastTelemetryAt);
        return cleared;
    }
}

/// <summary>The station fields one PLC source reported in its latest block (<see cref="StationTelemetrySnapshot.Sources"/>).</summary>
public sealed class StationTelemetrySource
{
    public List<string> Fields { get; set; } = new();
    /// <summary>Arrival of that block.</summary>
    public DateTimeOffset At { get; set; }
    /// <summary>Gap between the source's last two blocks here (seconds); null until a second block arrived.</summary>
    public double? IntervalSeconds { get; set; }
}

/// <summary>A PLC source <see cref="StationTelemetrySnapshot.ExpireStaleSources"/> removed: what it reported and what became no data.</summary>
public sealed record ExpiredStationSource(string Source, IReadOnlyList<string> Fields, IReadOnlyList<string> Cleared);

/// <summary>Cache addressing for <see cref="StationTelemetrySnapshot"/>.</summary>
public static class StationTelemetryStore
{
    /// <summary>Snapshots expire when a station stops reporting for this long.</summary>
    public static readonly TimeSpan Retention = TimeSpan.FromHours(24);

    /// <summary>Keyed by machine GUID (globally unique), so tenants cannot collide.</summary>
    public static string Key(Guid machineId) => $"telemetry:station:{machineId:D}";
}

/// <summary>
/// Maps PLC telemetry (ADS symbol blocks carrying a structured value) onto station telemetry.
///
/// Field names are matched case-insensitively ignoring separators and a one-letter IEC type
/// prefix (<c>fVibrationRms</c>, <c>nPartsProduced</c>), at any depth of a struct, or against the
/// last segment of the symbol name for scalar blocks. Anything unrecognised is ignored; nothing is
/// derived from absent fields.
/// </summary>
public static class StationTelemetryExtractor
{
    private enum Field
    {
        VibrationMmS, SpindleRpm, CycleTimeMs, PowerKw, TemperatureC, FrequencyHz,
        Availability, Performance, Quality, Oee, PartsPerHour, TargetPartsPerHour,
        CycleTimeSeconds, TargetCycleTimeSeconds, TotalPartsProduced, ScrapParts, MachineHours, OperationalStatus
    }

    private static readonly Dictionary<string, Field> Aliases = BuildAliases();

    /// <summary>Lua / trend metric keys for each numeric field (stable, snake_case).</summary>
    public static readonly IReadOnlyDictionary<string, string> MetricKeys = new Dictionary<string, string>
    {
        [nameof(Field.VibrationMmS)] = "vibration_mms",
        [nameof(Field.SpindleRpm)] = "spindle_rpm",
        [nameof(Field.CycleTimeMs)] = "cycle_time_ms",
        [nameof(Field.PowerKw)] = "power_kw",
        [nameof(Field.TemperatureC)] = "temperature_c",
        [nameof(Field.FrequencyHz)] = "frequency_hz",
        [nameof(Field.Availability)] = "availability_pct",
        [nameof(Field.Performance)] = "performance_pct",
        [nameof(Field.Quality)] = "quality_pct",
        [nameof(Field.Oee)] = "oee_pct",
        [nameof(Field.PartsPerHour)] = "parts_per_hour",
        [nameof(Field.TargetPartsPerHour)] = "target_parts_per_hour",
        [nameof(Field.CycleTimeSeconds)] = "cycle_time_s",
        [nameof(Field.TargetCycleTimeSeconds)] = "target_cycle_time_s",
        [nameof(Field.TotalPartsProduced)] = "parts_produced",
        [nameof(Field.ScrapParts)] = "scrap_parts",
        [nameof(Field.MachineHours)] = "machine_hours"
    };

    private static Dictionary<string, Field> BuildAliases()
    {
        var map = new Dictionary<string, Field>(StringComparer.Ordinal);
        void Add(Field f, params string[] names) { foreach (var n in names) map[n] = f; }
        Add(Field.VibrationMmS, "vibrationmms", "vibrationrms", "vibrationrmsmms", "vibration", "vibrms", "vibrationvelocity");
        Add(Field.SpindleRpm, "spindlerpm", "spindlespeed", "spindlespeedrpm", "rpm");
        Add(Field.CycleTimeMs, "cycletimems", "actualcycletimems", "actualcycletime");
        Add(Field.PowerKw, "powerkw", "activepowerkw", "power");
        Add(Field.TemperatureC, "temperaturec", "temperature", "motortemp", "motortempc", "temp");
        Add(Field.FrequencyHz, "frequencyhz", "frequency", "linefrequency");
        Add(Field.Availability, "availability", "availabilitypct", "availabilitypercent");
        Add(Field.Performance, "performance", "performancepct", "performancepercent");
        Add(Field.Quality, "quality", "qualitypct", "qualitypercent");
        Add(Field.Oee, "oee", "oeepct", "oeepercent", "oeepercentage");
        Add(Field.PartsPerHour, "partsperhour", "throughput", "throughputpartsperhour");
        Add(Field.TargetPartsPerHour, "targetpartsperhour", "plannedpartsperhour");
        Add(Field.CycleTimeSeconds, "cycletimeseconds", "cycletimes", "cycletimesec", "cycletime");
        Add(Field.TargetCycleTimeSeconds, "targetcycletimeseconds", "targetcycletime", "tacttime", "tacttimeseconds");
        Add(Field.TotalPartsProduced, "totalpartsproduced", "partsproduced", "partcount", "totalparts", "partcounter");
        Add(Field.ScrapParts, "scrapparts", "scrapcount", "rejectedparts", "rejects", "nokparts");
        Add(Field.MachineHours, "totalmachinehours", "machinehours", "operatinghours", "runtimehours", "runhours", "operatinghourcounter");
        Add(Field.OperationalStatus, "operationalstatus", "machinestate", "stationstate", "state", "status");
        return map;
    }

    /// <summary>
    /// Extracts station telemetry from a PLC block. Returns null when the block carries none.
    /// <paramref name="metrics"/> receives every numeric value found (Lua metric key, value). The sample's
    /// <see cref="StationTelemetrySnapshot.LastTelemetryAt"/> is <see cref="DataTime"/> for <paramref name="receivedAt"/> (default: now).
    /// </summary>
    public static StationTelemetrySnapshot? Extract(AdsPlcMemoryBlock block, out List<(string Metric, double Value)> metrics, DateTimeOffset? receivedAt = null)
    {
        metrics = new List<(string, double)>();
        if (block?.StructuredValue == null) return null;

        var sample = new StationTelemetrySnapshot();
        var found = false;
        var value = block.StructuredValue;

        if (value.ValueCase == TelemetryValue.ValueOneofCase.StructValue)
        {
            found = Walk(value.StructValue, sample, metrics, depth: 0);
        }
        else
        {
            var leaf = (block.SymbolName ?? string.Empty).Split('.').LastOrDefault() ?? string.Empty;
            found = Apply(leaf, value, sample, metrics);
        }

        if (!found) return null;
        sample.LastTelemetryAt = DataTime(block, receivedAt ?? DateTimeOffset.UtcNow);
        return sample;
    }

    /// <summary>A block stamped further ahead of its arrival than this is reported as a clock problem.</summary>
    public static readonly TimeSpan MaxClockLead = TimeSpan.FromMinutes(5);

    /// <summary>
    /// When a block's data was current: its timestamp (the agent sends the newest source timestamp, i.e. the PLC's clock or,
    /// for OPC UA PubSub, a publisher's), but never later than <paramref name="receivedAt"/>, so a clock running ahead cannot
    /// keep a dead station fresh. A block without a usable timestamp counts as current at its arrival.
    /// </summary>
    public static DateTimeOffset DataTime(AdsPlcMemoryBlock block, DateTimeOffset receivedAt) =>
        ReportedTime(block) is { } reported && reported < receivedAt ? reported : receivedAt;

    /// <summary>True when the block's timestamp is more than <see cref="MaxClockLead"/> after its arrival.</summary>
    public static bool IsAheadOfArrival(AdsPlcMemoryBlock block, DateTimeOffset receivedAt) =>
        ReportedTime(block) is { } reported && reported - receivedAt > MaxClockLead;

    private static DateTimeOffset? ReportedTime(AdsPlcMemoryBlock block)
    {
        if (block.Timestamp == null) return null;
        try
        {
            return block.Timestamp.ToDateTimeOffset();
        }
        catch (InvalidOperationException)
        {
            return null; // outside the range a DateTime can hold
        }
    }

    private static bool Walk(StructValue node, StationTelemetrySnapshot sample, List<(string, double)> metrics, int depth)
    {
        if (depth > 4) return false;
        var found = false;
        foreach (var (name, child) in node.Fields)
        {
            if (child == null) continue;
            if (child.ValueCase == TelemetryValue.ValueOneofCase.StructValue)
            {
                found |= Walk(child.StructValue, sample, metrics, depth + 1);
            }
            else
            {
                found |= Apply(name, child, sample, metrics);
            }
        }
        return found;
    }

    private static bool Apply(string rawName, TelemetryValue value, StationTelemetrySnapshot sample, List<(string, double)> metrics)
    {
        if (!Aliases.TryGetValue(Normalize(rawName), out var field)) return false;

        if (field == Field.OperationalStatus)
        {
            var status = value.ValueCase switch
            {
                TelemetryValue.ValueOneofCase.StringValue => NormalizeStatus(value.StringValue),
                TelemetryValue.ValueOneofCase.StateValue => NormalizeStatus(value.StateValue.StateLabel),
                _ => null
            };
            if (status == null) return false;
            sample.OperationalStatus = status;
            return true;
        }

        var number = ToDouble(value);
        if (number == null || double.IsNaN(number.Value) || double.IsInfinity(number.Value)) return false;
        var v = number.Value;

        switch (field)
        {
            case Field.VibrationMmS: sample.VibrationMmS = v; break;
            case Field.SpindleRpm: sample.SpindleRpm = v; break;
            case Field.CycleTimeMs: sample.CycleTimeMs = v; break;
            case Field.PowerKw: sample.PowerKw = v; break;
            case Field.TemperatureC: sample.TemperatureC = v; break;
            case Field.FrequencyHz: sample.FrequencyHz = v; break;
            case Field.Availability: sample.Availability = v; break;
            case Field.Performance: sample.Performance = v; break;
            case Field.Quality: sample.Quality = v; break;
            case Field.Oee: sample.Oee = v; break;
            case Field.PartsPerHour: sample.PartsPerHour = v; break;
            case Field.TargetPartsPerHour: sample.TargetPartsPerHour = v; break;
            case Field.CycleTimeSeconds: sample.CycleTimeSeconds = v; break;
            case Field.TargetCycleTimeSeconds: sample.TargetCycleTimeSeconds = v; break;
            case Field.TotalPartsProduced: sample.TotalPartsProduced = (long)Math.Max(0, Math.Round(v)); break;
            case Field.ScrapParts: sample.ScrapParts = (long)Math.Max(0, Math.Round(v)); break;
            case Field.MachineHours: sample.TotalMachineHours = v; break;
        }
        metrics.Add((MetricKeys[field.ToString()], v));
        return true;
    }

    private static double? ToDouble(TelemetryValue value) => value.ValueCase switch
    {
        TelemetryValue.ValueOneofCase.DoubleValue => value.DoubleValue,
        TelemetryValue.ValueOneofCase.FloatValue => value.FloatValue,
        TelemetryValue.ValueOneofCase.Int32Value => value.Int32Value,
        TelemetryValue.ValueOneofCase.Int64Value => value.Int64Value,
        TelemetryValue.ValueOneofCase.Uint32Value => value.Uint32Value,
        TelemetryValue.ValueOneofCase.Uint64Value => value.Uint64Value,
        _ => null
    };

    /// <summary>Lower-cases, drops separators and a one-letter IEC 61131 type prefix (fX, nX, bX ...).</summary>
    public static string Normalize(string name)
    {
        if (string.IsNullOrEmpty(name)) return string.Empty;
        var start = 0;
        if (name.Length > 2 && "fnbirlsuwdeq".Contains(name[0]) && char.IsUpper(name[1])) start = 1;
        var sb = new StringBuilder(name.Length);
        for (var i = start; i < name.Length; i++)
        {
            var c = name[i];
            if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
        }
        return sb.ToString();
    }

    /// <summary>Maps PLC state labels onto the HUD's status vocabulary; unknown labels are dropped.</summary>
    public static string? NormalizeStatus(string? label)
    {
        var s = (label ?? string.Empty).Trim().ToLowerInvariant();
        if (s.Length == 0) return null;
        if (s is "running" or "run" or "production" or "producing" or "auto" or "automatic") return "RUNNING";
        if (s is "idle" or "stopped" or "stop" or "standby" or "ready" or "waiting" or "starved" or "blocked") return "IDLE";
        if (s is "warning" or "warn" or "degraded") return "WARNING";
        if (s is "fault" or "faulted" or "error" or "alarm" or "emergencystop" or "estop") return "FAULTED";
        if (s is "maintenance" or "service" or "setup" or "changeover") return "MAINTENANCE";
        return null;
    }
}
