namespace Heimdall.Backend.Api.Dtos;

using System;
using Heimdall.Shared.Entities;

/// <summary>Create / replace body of an alert rule. Enum values are taken by name.</summary>
public sealed class AlertRuleWriteDto
{
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool IsEnabled { get; set; } = true;
    public AlertConditionType ConditionType { get; set; } = AlertConditionType.MetricThreshold;
    public Guid? MachineId { get; set; }
    public string? Metric { get; set; }
    public AlertComparison? Comparison { get; set; }
    public double? Threshold { get; set; }
    public int? StaleAfterSeconds { get; set; }
    public int? OpenTicketThreshold { get; set; }
    public string? TicketPriority { get; set; }
    public AlertSeverity Severity { get; set; } = AlertSeverity.Warning;
    public int CooldownSeconds { get; set; } = AlertRule.DefaultCooldownSeconds;
    /// <summary>Owning organization; honoured from platform administrators only (empty: every organization).</summary>
    public string? OrganizationId { get; set; }

    public void ApplyTo(AlertRule rule)
    {
        rule.Name = Name?.Trim() ?? string.Empty;
        rule.Description = string.IsNullOrWhiteSpace(Description) ? null : Description.Trim();
        rule.IsEnabled = IsEnabled;
        rule.ConditionType = ConditionType;
        rule.MachineId = MachineId;
        rule.Metric = string.IsNullOrWhiteSpace(Metric) ? null : Metric.Trim();
        rule.Comparison = Comparison;
        rule.Threshold = Threshold;
        rule.StaleAfterSeconds = StaleAfterSeconds;
        rule.OpenTicketThreshold = OpenTicketThreshold;
        rule.TicketPriority = string.IsNullOrWhiteSpace(TicketPriority) ? null : TicketPriority.Trim();
        rule.Severity = Severity;
        rule.CooldownSeconds = CooldownSeconds;
    }
}
