namespace Heimdall.Backend.Api.Dtos;

/// <summary>
/// A user-defined telemetry metric of an organisation (`/api/v1/telemetry/user-metrics`): a metric name the plant's
/// agents report that is not one of the built-in metrics, with display data and the tolerances alert rules start from.
/// The JSON shape is the web app's `TelemetryMetricDefinition` (camelCase).
/// </summary>
public class TelemetryUserMetricDto
{
    public string? Id { get; set; }
    /// <summary>The metric name as the agents report it: lower-case letters, digits and underscores, 1-64 characters.</summary>
    public string Key { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string Unit { get; set; } = string.Empty;
    public string Category { get; set; } = "custom";
    public string? DataType { get; set; }
    public int? UpdateFrequencyMs { get; set; }
    public string SourceType { get; set; } = "SystemCim";
    public string? PathOrSymbol { get; set; }
    public double? NominalValue { get; set; }
    public double? UpperTolerance { get; set; }
    public double? LowerTolerance { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}
