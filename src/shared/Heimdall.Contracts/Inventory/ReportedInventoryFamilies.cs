namespace Heimdall.Contracts.Inventory;

using System;
using System.Linq;
using System.Text.Json;

/// <summary>
/// Inventory component families of an agent's system-info report (<c>SystemInfoRequest.coverage</c> in
/// <c>system_info.proto</c>). The agent lists the families a report carries in full; the backend removes a stored
/// inventory item that a report does not name only when the report lists the item's family. Agent and backend
/// both classify a component by its name with <see cref="Of"/>.
/// </summary>
public static class ReportedInventoryFamilies
{
    public const string Hardware = "Hardware";
    public const string Software = "Software";
    public const string PhysicalDrives = "PhysicalDrives";
    public const string Drivers = "Drivers";
    public const string IndustrialOt = "IndustrialOT";
    /// <summary>The plugin status components, named <c>plugin:&lt;id&gt;</c>.</summary>
    public const string Plugins = "Plugins";
    /// <summary>Every other component: those registered through the extension API or by plugins.</summary>
    public const string Extensions = "Extensions";

    public const string PluginComponentPrefix = "plugin:";

    /// <summary>
    /// The family of the component named <paramref name="componentName"/>; null for the components that are not
    /// stored as inventory items (the agent's events and its live CPU / RAM values).
    /// </summary>
    public static string? Of(string componentName) => componentName switch
    {
        "Events" or "Live Telemetry" => null,
        Hardware or Software or PhysicalDrives or Drivers or IndustrialOt => componentName,
        _ when componentName.StartsWith(PluginComponentPrefix, StringComparison.Ordinal) => Plugins,
        _ => Extensions
    };

    /// <summary>
    /// True when a component's data holds no value at all: every member is an empty string, null or an empty (or
    /// itself blank) object or array. Agents before <c>SystemInfoRequest.coverage</c> send such components for the
    /// slices a heartbeat does not collect (<c>{"Cpu":"","Ram":"",...}</c>); they carry no data and must not
    /// replace stored values. Numbers and booleans are values.
    /// </summary>
    public static bool IsBlank(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Undefined or JsonValueKind.Null => true,
        JsonValueKind.String => string.IsNullOrWhiteSpace(element.GetString()),
        JsonValueKind.Array => element.EnumerateArray().All(IsBlank),
        JsonValueKind.Object => element.EnumerateObject().All(p => IsBlank(p.Value)),
        _ => false
    };
}
