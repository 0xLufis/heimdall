namespace Heimdall.Agent.Daemon.Reporting.Triggers;

using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using Heimdall.Agent.Daemon.Domain.Recipes;
using Heimdall.Agent.Daemon.Infrastructure.Beckhoff;

public class HeartbeatTrigger : ITelemetryTrigger
{
    public string Name => "HeartbeatTimer";
    public TriggerType Type => TriggerType.Heartbeat;
    public TimeSpan Interval { get; set; }

    public HeartbeatTrigger(TimeSpan? interval = null)
    {
        Interval = interval ?? TimeSpan.FromSeconds(60);
    }

    public TriggerEvaluation Evaluate(TriggerContext context)
    {
        var now = DateTimeOffset.UtcNow;
        if (context.LastReportedTime == DateTimeOffset.MinValue || (now - context.LastReportedTime) >= Interval)
        {
            return new TriggerEvaluation
            {
                Triggered = true,
                Type = TriggerType.Heartbeat,
                Reason = $"Periodic heartbeat expired ({Interval.TotalSeconds}s interval)",
                Priority = EgressPriority.P2_MediumMetrics,
                SlicesToReport = context.LastReportedTime == DateTimeOffset.MinValue 
                    ? DataSliceSelection.FullSnapshot 
                    : DataSliceSelection.HeartbeatOnly
            };
        }
        return TriggerEvaluation.NotTriggered(TriggerType.Heartbeat);
    }
}

/// <summary>
/// Reports when the OS drive's free space falls into a worse band (warning at <see cref="OsDriveFreeGbWarningThreshold"/>,
/// critical at <see cref="OsDriveFreeGbCriticalThreshold"/>) or the simulated PLC temperature reaches
/// <see cref="PlcTemperatureCriticalThreshold"/>: once per transition, not on every cycle while the condition lasts (the
/// heartbeat keeps reporting the values meanwhile). A band is left for a better one only once the value is past its
/// threshold by the re-arm margin, so a value hovering at a threshold does not fire again and again.
/// </summary>
public class ThresholdTrigger : ITelemetryTrigger
{
    public string Name => "MetricThresholdBreach";
    public TriggerType Type => TriggerType.ThresholdBreach;
    public double OsDriveFreeGbWarningThreshold { get; set; } = 15.0;
    public double OsDriveFreeGbCriticalThreshold { get; set; } = 5.0;
    /// <summary>Free space above a band's threshold needed to leave the band (GB).</summary>
    public double OsDriveFreeGbRearmMargin { get; set; } = 1.0;
    public double PlcTemperatureCriticalThreshold { get; set; } = 75.0;
    /// <summary>Degrees below the critical threshold needed to re-arm the temperature trigger.</summary>
    public double PlcTemperatureRearmMargin { get; set; } = 1.0;

    private enum DiskBand { Normal, Warning, Critical }

    private DiskBand _diskBand = DiskBand.Normal;
    private bool _temperatureCritical;

    public TriggerEvaluation Evaluate(TriggerContext context)
    {
        var fired = new List<TriggerEvaluation>();

        // 1. OS drive free space (0: not read, no verdict)
        if (context.CurrentSystemInfo?.Disk is { OsDriveFreeGB: > 0 } disk)
        {
            double osFree = disk.OsDriveFreeGB;
            var band = osFree <= OsDriveFreeGbCriticalThreshold ? DiskBand.Critical
                : osFree <= OsDriveFreeGbWarningThreshold ? DiskBand.Warning
                : DiskBand.Normal;
            if (band > _diskBand)
            {
                _diskBand = band;
                fired.Add(band == DiskBand.Critical
                    ? new TriggerEvaluation
                    {
                        Triggered = true,
                        Type = TriggerType.ThresholdBreach,
                        Reason = $"CRITICAL: OS Drive free space depleted ({osFree} GB remaining <= {OsDriveFreeGbCriticalThreshold} GB)",
                        Priority = EgressPriority.P0_CriticalAlarm,
                        SlicesToReport = new DataSliceSelection { IncludeDisk = true, IncludeEvents = true }
                    }
                    : new TriggerEvaluation
                    {
                        Triggered = true,
                        Type = TriggerType.ThresholdBreach,
                        Reason = $"WARNING: OS Drive free space below limit ({osFree} GB remaining <= {OsDriveFreeGbWarningThreshold} GB)",
                        Priority = EgressPriority.P1_HighOperational,
                        SlicesToReport = new DataSliceSelection { IncludeDisk = true }
                    });
            }
            else if (band < _diskBand)
            {
                // Better again, but each band is left only past its threshold plus the margin.
                var rearmed = osFree <= OsDriveFreeGbCriticalThreshold + OsDriveFreeGbRearmMargin ? DiskBand.Critical
                    : osFree <= OsDriveFreeGbWarningThreshold + OsDriveFreeGbRearmMargin ? DiskBand.Warning
                    : DiskBand.Normal;
                if (rearmed < _diskBand) _diskBand = rearmed;
            }
        }

        // 2. PLC temperature (simulated ADS variables)
        if (context.PlcVariables != null && context.PlcVariables.TryGetValue("MAIN.TemperatureDegC", out var tempVal) && tempVal is double temp)
        {
            if (temp >= PlcTemperatureCriticalThreshold && !_temperatureCritical)
            {
                _temperatureCritical = true;
                fired.Add(new TriggerEvaluation
                {
                    Triggered = true,
                    Type = TriggerType.ThresholdBreach,
                    Reason = $"CRITICAL: TwinCAT PLC temperature breached threshold ({temp:F1} °C >= {PlcTemperatureCriticalThreshold:F1} °C)",
                    Priority = EgressPriority.P0_CriticalAlarm,
                    SlicesToReport = new DataSliceSelection { IncludePlcTelemetry = true, IncludeEvents = true }
                });
            }
            else if (_temperatureCritical && temp < PlcTemperatureCriticalThreshold - PlcTemperatureRearmMargin)
            {
                _temperatureCritical = false;
            }
        }

        if (fired.Count == 0) return TriggerEvaluation.NotTriggered(TriggerType.ThresholdBreach);
        if (fired.Count == 1) return fired[0];
        var slices = new DataSliceSelection();
        foreach (var f in fired) slices.Merge(f.SlicesToReport);
        return new TriggerEvaluation
        {
            Triggered = true,
            Type = TriggerType.ThresholdBreach,
            Reason = string.Join(" | ", fired.Select(f => f.Reason)),
            Priority = fired.Min(f => f.Priority),
            SlicesToReport = slices
        };
    }
}

public class StateChangeTrigger : ITelemetryTrigger
{
    public string Name => "OperationalStateTransition";
    public TriggerType Type => TriggerType.StateChange;

    public TriggerEvaluation Evaluate(TriggerContext context)
    {
        // Detect TwinCAT ADS runtime state change (e.g. RUN -> STOP or RUN -> ERROR)
        if (context.PreviousAdsState != 0 && context.CurrentAdsState != 0 &&
            context.PreviousAdsState != context.CurrentAdsState)
        {
            string oldStateName = GetAdsStateName(context.PreviousAdsState);
            string newStateName = GetAdsStateName(context.CurrentAdsState);

            var priority = (context.CurrentAdsState == AdsStates.Error || 
                            context.CurrentAdsState == AdsStates.Stop)
                ? EgressPriority.P0_CriticalAlarm
                : EgressPriority.P1_HighOperational;

            return new TriggerEvaluation
            {
                Triggered = true,
                Type = TriggerType.StateChange,
                Reason = $"TwinCAT ADS state transitioned from {oldStateName} ({context.PreviousAdsState}) to {newStateName} ({context.CurrentAdsState})",
                Priority = priority,
                SlicesToReport = new DataSliceSelection { IncludePlcTelemetry = true, IncludeEvents = true, IncludeDisk = true }
            };
        }

        return TriggerEvaluation.NotTriggered(TriggerType.StateChange);
    }

    private static string GetAdsStateName(ushort state) => state switch
    {
        AdsStates.Run => "RUN",
        AdsStates.Stop => "STOP",
        AdsStates.Reset => "RESET",
        AdsStates.Error => "ERROR",
        AdsStates.Config => "CONFIG",
        _ => $"State_{state}"
    };
}

public class OnDemandTrigger : ITelemetryTrigger
{
    public string Name => "ManualOnDemandRequest";
    public TriggerType Type => TriggerType.OnDemand;

    public TriggerEvaluation Evaluate(TriggerContext context)
    {
        if (context.ForceReport)
        {
            return new TriggerEvaluation
            {
                Triggered = true,
                Type = TriggerType.OnDemand,
                Reason = context.ForceReason ?? "On-demand telemetry requested by user/system",
                Priority = EgressPriority.P1_HighOperational,
                SlicesToReport = DataSliceSelection.FullSnapshot
            };
        }
        return TriggerEvaluation.NotTriggered(TriggerType.OnDemand);
    }
}

/// <summary>
/// Central evaluation engine coordinating industrial telemetry reporting triggers.
/// </summary>
public class TelemetryTriggerEngine : ITelemetryTriggerEngine
{
    private readonly ILogger<TelemetryTriggerEngine>? _logger;
    private readonly List<ITelemetryTrigger> _triggers = new();

    public IReadOnlyList<ITelemetryTrigger> Triggers => _triggers;
    public long TotalEvaluations { get; private set; }
    public long TotalTriggeredReports { get; private set; }
    public DateTimeOffset LastEvaluationTime { get; private set; } = DateTimeOffset.MinValue;
    public TriggerEvaluation? LastEvaluationResult { get; private set; }

    public TelemetryTriggerEngine(ILogger<TelemetryTriggerEngine>? logger = null)
    {
        _logger = logger;

        // Register default triggers
        _triggers.Add(new OnDemandTrigger());
        _triggers.Add(new StateChangeTrigger());
        _triggers.Add(new ThresholdTrigger());
        _triggers.Add(new HeartbeatTrigger(TimeSpan.FromSeconds(60)));
    }

    public void RegisterTrigger(ITelemetryTrigger trigger)
    {
        _triggers.Add(trigger);
    }

    public TriggerEvaluation Evaluate(TriggerContext context)
    {
        TotalEvaluations++;
        LastEvaluationTime = DateTimeOffset.UtcNow;

        var triggeredResults = new List<TriggerEvaluation>();

        foreach (var trigger in _triggers)
        {
            try
            {
                var result = trigger.Evaluate(context);
                if (result.Triggered)
                {
                    triggeredResults.Add(result);
                }
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "Error evaluating trigger {TriggerName}", trigger.Name);
            }
        }

        if (triggeredResults.Count == 0)
        {
            var none = new TriggerEvaluation
            {
                Triggered = false,
                Reason = "No trigger conditions met. Telemetry payload omitted.",
                Priority = EgressPriority.P3_LowInventory
            };
            LastEvaluationResult = none;
            return none;
        }

        TotalTriggeredReports++;

        // Combine all triggered slices and select highest priority (lower numeric value = higher priority)
        var highestPriority = triggeredResults.Min(r => r.Priority);
        var combinedSlices = new DataSliceSelection();
        var reasons = new List<string>();

        foreach (var r in triggeredResults)
        {
            combinedSlices.Merge(r.SlicesToReport);
            if (!string.IsNullOrEmpty(r.Reason))
            {
                reasons.Add($"[{r.Type}] {r.Reason}");
            }
        }

        var combined = new TriggerEvaluation
        {
            Triggered = true,
            Type = triggeredResults.First().Type,
            Priority = highestPriority,
            Reason = string.Join(" | ", reasons),
            SlicesToReport = combinedSlices
        };

        LastEvaluationResult = combined;
        _logger?.LogInformation("Telemetry Trigger fired: Priority={Priority}, Reason={Reason}",
            combined.Priority, combined.Reason);

        return combined;
    }
}
