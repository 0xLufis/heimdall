namespace Heimdall.Shared.Entities;

using System;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

/// <summary>What an <see cref="AlertRule"/> watches.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlertConditionType>))]
public enum AlertConditionType
{
    /// <summary>A station metric (ingested PLC telemetry, e.g. <c>temperature_c</c>, <c>oee_pct</c>) compared with a threshold. Evaluated on ingestion.</summary>
    MetricThreshold = 1,
    /// <summary>No PLC telemetry from the station for <see cref="AlertRule.StaleAfterSeconds"/>. Evaluated by the alert sweep.</summary>
    TelemetryStale = 2,
    /// <summary>At least <see cref="AlertRule.OpenTicketThreshold"/> open tickets on the station. Evaluated by the alert sweep.</summary>
    OpenTickets = 3
}

/// <summary>Comparison of a metric with <see cref="AlertRule.Threshold"/>.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlertComparison>))]
public enum AlertComparison
{
    GreaterThan = 1,
    GreaterOrEqual = 2,
    LessThan = 3,
    LessOrEqual = 4,
    Equal = 5,
    NotEqual = 6
}

/// <summary>Severity of an alert.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<AlertSeverity>))]
public enum AlertSeverity
{
    Info = 1,
    Warning = 2,
    Critical = 3
}

/// <summary>
/// A stored alert rule. Rules of an organization apply to its stations; rules without an
/// organization (platform administrators only) apply to every station. <see cref="MachineId"/>
/// narrows a rule to one station.
/// </summary>
[Table("alert_rules")]
public class AlertRule
{
    public const int MinCooldownSeconds = 10;
    public const int MaxCooldownSeconds = 7 * 24 * 3600;
    public const int DefaultCooldownSeconds = 300;

    public Guid Id { get; set; } = Guid.NewGuid();

    [Required, MaxLength(128)]
    public string Name { get; set; } = string.Empty;

    [MaxLength(1000)]
    public string? Description { get; set; }

    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    public bool IsEnabled { get; set; } = true;

    public AlertConditionType ConditionType { get; set; } = AlertConditionType.MetricThreshold;

    /// <summary>Only this station; null = every station the rule's organization covers.</summary>
    public Guid? MachineId { get; set; }

    /// <summary>Metric key as ingestion emits it (<see cref="AlertConditionType.MetricThreshold"/>).</summary>
    [MaxLength(64)]
    public string? Metric { get; set; }

    public AlertComparison? Comparison { get; set; }

    public double? Threshold { get; set; }

    /// <summary>Silence after which a station is stale (<see cref="AlertConditionType.TelemetryStale"/>).</summary>
    public int? StaleAfterSeconds { get; set; }

    /// <summary>Open tickets at or above which the rule fires (<see cref="AlertConditionType.OpenTickets"/>).</summary>
    public int? OpenTicketThreshold { get; set; }

    /// <summary>Count only open tickets of this priority (null: all).</summary>
    [MaxLength(32)]
    public string? TicketPriority { get; set; }

    public AlertSeverity Severity { get; set; } = AlertSeverity.Warning;

    /// <summary>Minimum time between two alerts of this rule for the same station.</summary>
    public int CooldownSeconds { get; set; } = DefaultCooldownSeconds;

    [Required, MaxLength(128)]
    public string CreatedBy { get; set; } = "system";

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>A raised alert (persisted when a rule fires, also pushed as SignalR <c>AlertRaised</c>).</summary>
[Table("alert_events")]
public class AlertEvent
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid RuleId { get; set; }

    [Required, MaxLength(128)]
    public string RuleName { get; set; } = string.Empty;

    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    public Guid MachineId { get; set; }

    public AlertConditionType ConditionType { get; set; }

    public AlertSeverity Severity { get; set; }

    [Required, MaxLength(500)]
    public string Message { get; set; } = string.Empty;

    /// <summary>The metric value, silence in seconds or open ticket count that fired the rule.</summary>
    public double? ObservedValue { get; set; }

    public double? Threshold { get; set; }

    public DateTimeOffset TriggeredAt { get; set; } = DateTimeOffset.UtcNow;

    public DateTimeOffset? AcknowledgedAt { get; set; }

    [MaxLength(255)]
    public string? AcknowledgedBy { get; set; }
}
