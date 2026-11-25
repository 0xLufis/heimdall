using System.ComponentModel.DataAnnotations;

namespace Heimdall.Shared.Entities;

/// <summary>
/// Binds a station telemetry metric (a PLC-block metric such as <c>temperature_c</c> or a routed data point
/// <c>dp.main.axis1.ftemp</c>) to a component of the station's tree (<c>component_telemetry_bindings</c>), so the
/// component, and through its CAD reference the 3D node, can show the live value.
/// </summary>
public class ComponentTelemetryBinding
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The station (owner of the component and of the metric).</summary>
    public Guid MachineId { get; set; }

    public Guid ComponentId { get; set; }

    [MaxLength(64)]
    public string Metric { get; set; } = string.Empty;

    [MaxLength(128)]
    public string? Label { get; set; }

    [MaxLength(32)]
    public string? Unit { get; set; }

    [MaxLength(255)]
    public string? OrganizationId { get; set; }

    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
