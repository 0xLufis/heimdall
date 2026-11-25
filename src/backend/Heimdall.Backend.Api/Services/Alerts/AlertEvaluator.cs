namespace Heimdall.Backend.Api.Services.Alerts;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Shared.Entities;
using Microsoft.Extensions.Logging;

/// <summary>Pure rule logic shared by ingestion and the sweep.</summary>
public static class AlertRuleLogic
{
    /// <summary>True when <paramref name="rule"/> covers <paramref name="machineId"/> of <paramref name="organizationId"/>.</summary>
    public static bool Covers(AlertRule rule, Guid machineId, string? organizationId) =>
        (rule.MachineId == null || rule.MachineId == machineId)
        && (rule.OrganizationId == null || string.Equals(rule.OrganizationId, organizationId, StringComparison.Ordinal));

    /// <summary>Compares <paramref name="value"/> with the rule's threshold; false when the rule has none.</summary>
    public static bool Matches(AlertRule rule, double value)
    {
        if (rule.Threshold is not { } threshold || rule.Comparison is not { } comparison || double.IsNaN(value)) return false;
        return comparison switch
        {
            AlertComparison.GreaterThan => value > threshold,
            AlertComparison.GreaterOrEqual => value >= threshold,
            AlertComparison.LessThan => value < threshold,
            AlertComparison.LessOrEqual => value <= threshold,
            AlertComparison.Equal => Math.Abs(value - threshold) < 1e-9,
            AlertComparison.NotEqual => Math.Abs(value - threshold) >= 1e-9,
            _ => false
        };
    }

    public static string Symbol(AlertComparison? comparison) => comparison switch
    {
        AlertComparison.GreaterThan => ">",
        AlertComparison.GreaterOrEqual => ">=",
        AlertComparison.LessThan => "<",
        AlertComparison.LessOrEqual => "<=",
        AlertComparison.Equal => "=",
        AlertComparison.NotEqual => "!=",
        _ => "?"
    };

    /// <summary>Null when the rule is complete for its condition type, otherwise what is missing or invalid.</summary>
    public static string? Validate(AlertRule rule)
    {
        if (string.IsNullOrWhiteSpace(rule.Name) || rule.Name.Length > 128) return "name is required (at most 128 characters).";
        if (rule.CooldownSeconds < AlertRule.MinCooldownSeconds || rule.CooldownSeconds > AlertRule.MaxCooldownSeconds)
            return $"cooldownSeconds must be between {AlertRule.MinCooldownSeconds} and {AlertRule.MaxCooldownSeconds}.";
        return rule.ConditionType switch
        {
            AlertConditionType.MetricThreshold when string.IsNullOrWhiteSpace(rule.Metric) || rule.Metric.Length > 64 => "metric is required (at most 64 characters).",
            AlertConditionType.MetricThreshold when rule.Comparison == null || rule.Threshold is not { } t || !double.IsFinite(t) => "comparison and a finite threshold are required.",
            AlertConditionType.TelemetryStale when rule.StaleAfterSeconds is not (>= 10 and <= 7 * 24 * 3600) => "staleAfterSeconds must be between 10 and 604800.",
            AlertConditionType.OpenTickets when rule.OpenTicketThreshold is not (>= 1 and <= 10_000) => "openTicketThreshold must be between 1 and 10000.",
            AlertConditionType.MetricThreshold or AlertConditionType.TelemetryStale or AlertConditionType.OpenTickets => null,
            _ => "unknown conditionType."
        };
    }
}

/// <summary>
/// Evaluates <see cref="AlertConditionType.MetricThreshold"/> rules on every ingested station
/// sample. The rules come from <see cref="IAlertRuleCache"/> (no I/O while fresh); only a matching
/// rule reaches <see cref="IAlertDispatcher"/>, whose in-memory cooldown answers repeats without I/O.
/// </summary>
public sealed class AlertEvaluator : IStationTelemetrySink
{
    private readonly IAlertRuleCache _rules;
    private readonly IAlertDispatcher _dispatcher;
    private readonly ILogger<AlertEvaluator> _logger;

    public AlertEvaluator(IAlertRuleCache rules, IAlertDispatcher dispatcher, ILogger<AlertEvaluator> logger)
    {
        _rules = rules;
        _dispatcher = dispatcher;
        _logger = logger;
    }

    public async ValueTask OnSampleAsync(StationTelemetrySample sample, CancellationToken cancellationToken = default)
    {
        try
        {
            var rules = await _rules.GetEnabledRulesAsync(cancellationToken);
            if (rules.Count == 0 || sample.Metrics.Count == 0) return;
            foreach (var rule in rules)
            {
                if (rule.ConditionType != AlertConditionType.MetricThreshold || !AlertRuleLogic.Covers(rule, sample.MachineId, sample.OrganizationId)) continue;
                foreach (var (metric, value) in sample.Metrics)
                {
                    if (!string.Equals(metric, rule.Metric, StringComparison.OrdinalIgnoreCase) || !AlertRuleLogic.Matches(rule, value)) continue;
                    await _dispatcher.RaiseAsync(new AlertCandidate(rule, sample.MachineId, sample.OrganizationId,
                        $"{rule.Name}: {metric} = {value:0.###} {AlertRuleLogic.Symbol(rule.Comparison)} {rule.Threshold:0.###}",
                        value, rule.Threshold, sample.SampledAt), cancellationToken);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Alert evaluation failed for station {Machine}", sample.MachineId);
        }
    }
}
