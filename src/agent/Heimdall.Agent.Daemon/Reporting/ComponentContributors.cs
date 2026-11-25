namespace Heimdall.Agent.Daemon.Reporting;

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Heimdall.Contracts.Inventory;
using Heimdall.Shared.Protos;

/// <summary>
/// Contributes the Hardware inventory component. Nothing when the report does not carry the hardware slice (a heartbeat)
/// or no probe read anything: an empty component would replace the stored values with blanks.
/// </summary>
public class HardwareComponentContributor : IComponentContributor
{
    public string? Family => ReportedInventoryFamilies.Hardware;

    public bool IsComplete(SystemInfoData data) => data.Hardware is { } hardware && !hardware.IsEmpty();

    public InventoryComponent? CreateComponent(SystemInfoData data)
    {
        if (!IsComplete(data)) return null;

        return new InventoryComponent
        {
            Name = ReportedInventoryFamilies.Hardware,
            Technology = "Agent",
            Type = "hardware",
            DataJson = JsonSerializer.Serialize(data.Hardware)
        };
    }
}

/// <summary>
/// Contributes the Software environment and installed packages component; nothing without the software slice (see
/// <see cref="HardwareComponentContributor"/>).
/// </summary>
public class SoftwareComponentContributor : IComponentContributor
{
    public string? Family => ReportedInventoryFamilies.Software;

    public bool IsComplete(SystemInfoData data) => data.Software is { } software && !software.IsEmpty();

    public InventoryComponent? CreateComponent(SystemInfoData data)
    {
        if (!IsComplete(data)) return null;

        return new InventoryComponent
        {
            Name = ReportedInventoryFamilies.Software,
            Technology = "Agent",
            Type = "software",
            DataJson = JsonSerializer.Serialize(data.Software)
        };
    }
}

/// <summary>
/// Contributes physical storage drive metadata. An empty list (no drive read, e.g. a failed WMI query) is not taken as
/// "the drives are gone": the stored drives stay.
/// </summary>
public class PhysicalDrivesComponentContributor : IComponentContributor
{
    public string? Family => ReportedInventoryFamilies.PhysicalDrives;

    public bool IsComplete(SystemInfoData data) => data.Disk?.PhysicalDrives is { Count: > 0 };

    public InventoryComponent? CreateComponent(SystemInfoData data)
    {
        if (!IsComplete(data)) return null;

        return new InventoryComponent
        {
            Name = ReportedInventoryFamilies.PhysicalDrives,
            Technology = "Agent",
            Type = "hardware",
            DataJson = JsonSerializer.Serialize(data.Disk.PhysicalDrives)
        };
    }
}

/// <summary>
/// Contributes dynamically discovered device and kernel drivers. Part of the hardware slice; an empty list (a failed
/// discovery) is not taken as "the drivers are gone".
/// </summary>
public class DriversComponentContributor : IComponentContributor
{
    public string? Family => ReportedInventoryFamilies.Drivers;

    public bool IsComplete(SystemInfoData data) => data.Hardware?.Drivers is { Count: > 0 };

    public InventoryComponent? CreateComponent(SystemInfoData data)
    {
        if (!IsComplete(data)) return null;

        return new InventoryComponent
        {
            Name = ReportedInventoryFamilies.Drivers,
            Technology = "Kernel",
            Type = "driver",
            DataJson = JsonSerializer.Serialize(data.Hardware!.Drivers)
        };
    }
}

/// <summary>
/// Contributes endpoint system event logs (stored as agent events, not as an inventory item).
/// </summary>
public class EventsComponentContributor : IComponentContributor
{
    public string? Family => null;

    public InventoryComponent? CreateComponent(SystemInfoData data)
    {
        if (data.Events == null || !data.Events.Any()) return null;

        return new InventoryComponent
        {
            Name = "Events",
            Technology = "Agent",
            Type = "logs",
            DataJson = JsonSerializer.Serialize(data.Events)
        };
    }
}

/// <summary>
/// Contributes Beckhoff TwinCAT ADS runtime and OPC UA telemetry. The <see cref="Worker"/> fills the slice every cycle
/// (<c>AdsState</c> is <c>DISABLED</c> without the ADS simulation); without PLC drivers and the simulation there is no
/// component, and the report says the family is complete, so a stored one is removed. A report built elsewhere (a
/// diagnostic snapshot, an older spooled one) has no slice and leaves the stored component alone.
/// </summary>
public class IndustrialOtComponentContributor : IComponentContributor
{
    public string? Family => ReportedInventoryFamilies.IndustrialOt;

    public bool IsComplete(SystemInfoData data) => data.IndustrialOt is { } ot && !string.IsNullOrEmpty(ot.AdsState);

    public InventoryComponent? CreateComponent(SystemInfoData data)
    {
        if (data.IndustrialOt == null ||
            (string.IsNullOrEmpty(data.IndustrialOt.AdsAmsNetId) && data.IndustrialOt.PlcDrivers.Count == 0)) return null;

        return new InventoryComponent
        {
            Name = ReportedInventoryFamilies.IndustrialOt,
            Technology = "Beckhoff TwinCAT ADS / OPC UA / Modbus TCP",
            Type = "ot_runtime",
            DataJson = JsonSerializer.Serialize(data.IndustrialOt)
        };
    }
}

/// <summary>
/// Contributes live telemetry metrics (CPU load, RAM usage); not an inventory item.
/// </summary>
public class LiveTelemetryComponentContributor : IComponentContributor
{
    public string? Family => null;

    public InventoryComponent? CreateComponent(SystemInfoData data)
    {
        if (data.LiveTelemetry == null) return null;

        return new InventoryComponent
        {
            Name = "Live Telemetry",
            Technology = "Agent",
            Type = "telemetry",
            DataJson = JsonSerializer.Serialize(data.LiveTelemetry)
        };
    }
}
