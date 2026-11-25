using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json;

namespace Heimdall.Shared.Entities;

/// <summary>
/// Represents a physical PC/Terminal on the factory floor.
/// Acts as a standalone entity that can control machines and contain inventory items.
/// </summary>
[Table("client_pcs")]
public partial class ClientPc
{
    /// <summary>Unique identifier for the Client PC.</summary>
    public Guid Id { get; set; }
    
    /// <summary>The name given to the Client PC.</summary>
    [Required, MaxLength(255)]
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// The physical MAC address of the network interface; empty while unknown (a client PC registered from PLC values
    /// before its agent's first system-info report). Unique among the PCs that have one.
    /// </summary>
    [Required, MaxLength(17)]
    public string MacAddress { get; set; } = string.Empty;

    /// <summary>The last reported IP address.</summary>
    public string? IpAddress { get; set; }

    /// <summary>A unique hardware-based machine identifier.</summary>
    public string? MachineIdentifier { get; set; }

    /// <summary>The network hostname of the device.</summary>
    public string? Hostname { get; set; } 

    /// <summary>Timestamp of the last successful heartbeat communication.</summary>
    public DateTimeOffset? LastOnline { get; set; }

    /// <summary>The CAD/DXF object handle for mapping this PC to a spatial layout.</summary>
    public string? PinnedObjectHandle { get; set; }

    /// <summary>Optional organization or plant floor assignment for multi-tenant scoping.</summary>
    [MaxLength(128)]
    public string? OrganizationId { get; set; }

    /// <summary>List of production stations controlled by this PC.</summary>
    public List<Machine> ControlledMachines { get; set; } = new();

    /// <summary>List of StationController junction entries for graph relationships.</summary>
    public List<StationController> StationControllers { get; set; } = new();

    /// <summary>List of internal hardware and software components assigned to this PC.</summary>
    public List<BaseInventoryItem> InventoryItems { get; set; } = new();

    /// <summary>List of engineering teams responsible for the maintenance of this PC.</summary>
    public List<ResponsibleTeam> ResponsibleTeams { get; set; } = new();

    /// <summary>Commands queued to be processed by the Agent on this PC.</summary>
    public List<QueuedAgentCommand> PendingCommands { get; set; } = new();

    /// <summary>Audit events reported by the Agent running on this PC.</summary>
    public List<AgentEvent> Events { get; set; } = new();

    /// <summary>Real-time disk space telemetry (JSONB).</summary>
    public DiskSpaceInfo? FreeDiskSpace { get; set; }

    /// <summary>Abstract system metadata (OS, IP, Security Level) that are properties of the node, not physical assets.</summary>
    public JsonDocument? SystemMetadata { get; set; }

    /// <summary>Configuration settings for resource monitoring on this node (JSONB).</summary>
    public ResourceMonitoringConfig? MonitoringConfig { get; set; }

    /// <summary>Aggregated CPU and RAM usage averages (JSONB).</summary>
    public ResourceAverages? ResourceAverages { get; set; }

    /// <summary>Thresholds for system health alerting (JSONB).</summary>
    public AlertingLimits? AlertingLimits { get; set; }

    /// <summary>VLAN identifier to which this host interface belongs.</summary>
    public int? VlanId { get; set; }

    /// <summary>VLAN network name (e.g. VLAN 10 - Production Line).</summary>
    [MaxLength(128)]
    public string? VlanName { get; set; }

    /// <summary>Network subnet CIDR (e.g. 10.10.10.0/24).</summary>
    [MaxLength(64)]
    public string? Subnet { get; set; }

    /// <summary>Active Directory Organizational Unit Distinguished Name path.</summary>
    [MaxLength(500)]
    public string? AdOuPath { get; set; }

    /// <summary>Extracted or templated OU tags (e.g. {"location": "Line 06", "purpose": "Fastening"}).</summary>
    public JsonDocument? OuTags { get; set; }

    /// <summary>Active mTLS client certificate thumbprint bound to this host.</summary>
    [MaxLength(128)]
    public string? CertificateThumbprint { get; set; }

    /// <summary>Name of the PKI certificate profile assigned via AD OU.</summary>
    [MaxLength(128)]
    public string? CertificateProfileName { get; set; }
}

/// <summary>
/// Explicit M:N junction entity linking Production Stations (Machines) with Industrial Controllers (Client PCs).
/// Represents control edges in the industrial graph-relational model.
/// </summary>
[Table("StationControllers")]
public partial class StationController
{
    /// <summary>Unique identifier for the station controller edge.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>The ID of the controlled Machine / ProductionStation.</summary>
    public Guid MachineId { get; set; }
    /// <summary>Navigation property for the controlled Machine / ProductionStation.</summary>
    public Machine? Machine { get; set; }

    /// <summary>The ID of the controlling ClientPc / IndustrialController.</summary>
    public Guid ClientPcId { get; set; }
    /// <summary>Navigation property for the controlling ClientPc / IndustrialController.</summary>
    public ClientPc? ClientPc { get; set; }

    /// <summary>The role of this controller (e.g., "Primary", "Secondary", "Gateway", "Safety").</summary>
    public string? Role { get; set; }

    /// <summary>Timestamp when the association was established.</summary>
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;

    /// <summary>Flexible JSONB metadata for edge properties.</summary>
    public JsonDocument? Metadata { get; set; }
}

/// <summary>
/// Telemetry data for disk space usage on a node.
/// </summary>
public class DiskSpaceInfo
{
    /// <summary>Total free space across all drives in GB.</summary>
    public double TotalFreeGB { get; set; }
    /// <summary>Available space on the OS (primary) drive in GB.</summary>
    public double OsDriveFreeGB { get; set; }
    /// <summary>Dictionary mapping drive labels to their free space in GB.</summary>
    public Dictionary<string, double> Drives { get; set; } = new();
}

/// <summary>
/// Configuration for the monitoring agent resource collection behavior.
/// </summary>
public class ResourceMonitoringConfig
{
    /// <summary>How often the agent should sample resource usage (in seconds).</summary>
    public int SamplingIntervalSeconds { get; set; } = 60;
}

/// <summary>
/// Aggregated resource usage telemetry.
/// </summary>
public class ResourceAverages
{
    /// <summary>Average CPU usage percentage over the last sampling period.</summary>
    public double CpuUsageAverage { get; set; }
    /// <summary>Average RAM usage percentage over the last sampling period.</summary>
    public double RamUsageAverage { get; set; }
}

/// <summary>
/// Thresholds for triggering system health alerts.
/// </summary>
public class AlertingLimits
{
    /// <summary>CPU usage percentage threshold for triggering an alert.</summary>
    public double CpuThreshold { get; set; } = 90.0;
}
