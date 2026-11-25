namespace Heimdall.Backend.Api.Dtos;

/// <summary>One metric bound to a station component (<c>PUT api/v1/machine/{id}/component-telemetry</c>).</summary>
public sealed class ComponentTelemetryBindingDto
{
    public Guid ComponentId { get; set; }
    /// <summary>Station metric key (<c>temperature_c</c>, <c>dp.main.axis1.ftemp</c>), at most 64 characters.</summary>
    public string Metric { get; set; } = string.Empty;
    public string? Label { get; set; }
    public string? Unit { get; set; }
}

/// <summary>Body of <c>PUT api/v1/machine/{id}/component-telemetry</c>: replaces every binding of the station.</summary>
public sealed class ComponentTelemetryBindingsRequest
{
    public List<ComponentTelemetryBindingDto> Bindings { get; set; } = new();
}

/// <summary>Latest value of a bound metric.</summary>
public sealed class ComponentLiveValueDto
{
    public string Metric { get; set; } = string.Empty;
    public string? Label { get; set; }
    public string? Unit { get; set; }
    public double? Value { get; set; }
    public DateTimeOffset? Timestamp { get; set; }
    /// <summary><c>live</c> (in-process telemetry buffer), <c>history</c> (latest persisted minute) or null (no value yet).</summary>
    public string? Source { get; set; }
}

/// <summary>A component with its CAD reference (3D node) and the live values bound to it.</summary>
public sealed class ComponentTelemetryDto
{
    public Guid ComponentId { get; set; }
    public string ComponentName { get; set; } = string.Empty;
    public string FunctionalSlotIdentifier { get; set; } = string.Empty;
    /// <summary>CAD node of the component (<c>EplanCadReference.CadHandle</c>), when it has one.</summary>
    public string? CadHandle { get; set; }
    public string? DeviceTag { get; set; }
    public List<ComponentLiveValueDto> Values { get; set; } = new();
}

/// <summary>Answer of <c>GET api/v1/machine/{id}/component-telemetry</c>.</summary>
public sealed class StationComponentTelemetryDto
{
    public Guid StationId { get; set; }
    public List<ComponentTelemetryDto> Components { get; set; } = new();
}
