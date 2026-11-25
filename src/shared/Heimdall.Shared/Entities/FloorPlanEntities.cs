using System.ComponentModel.DataAnnotations;

namespace Heimdall.Shared.Entities;

/// <summary>
/// Represents a physical factory floor plan, stored as a DXF/SVG.
/// </summary>
public partial class FloorPlan
{
    /// <summary>Unique identifier for the floor plan.</summary>
    public Guid Id { get; set; }
    /// <summary>The name of the floor or building.</summary>
    [Required, MaxLength(255)]
    public string Name { get; set; } = string.Empty;
    /// <summary>The SVG content for rendering the layout in the browser.</summary>
    [Required]
    public string SvgContent { get; set; } = string.Empty;
    /// <summary>List of predefined anchor points within the layout (JSONB).</summary>
    public List<FloorPlanAnchor> Anchors { get; set; } = new();
    /// <summary>Timestamp when the plan was uploaded.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// Represents a coordinate-based anchor point on a floor plan.
/// </summary>
public partial class FloorPlanAnchor
{
    /// <summary>The CAD object handle associated with this anchor.</summary>
    public string Handle { get; set; } = string.Empty;
    /// <summary>A descriptive name for the anchor point.</summary>
    public string Name { get; set; } = string.Empty;
    /// <summary>Horizontal coordinate.</summary>
    public double? X { get; set; }
    /// <summary>Vertical coordinate.</summary>
    public double? Y { get; set; }
}
