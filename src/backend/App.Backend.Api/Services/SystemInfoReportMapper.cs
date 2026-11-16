namespace App.Backend.Api.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using App.Shared.Entities;
using App.Shared.Protos;
using Microsoft.Extensions.Logging;

/// <summary>
/// Turns an agent's system-info report into the <see cref="ClientPc"/> (with its inventory items) that
/// <see cref="TelemetryIngestionService"/> upserts: identity, disk info, the component hierarchy, the merged
/// OS/industrial-OT metadata, the reported IP address and the live resource averages. Agent-supplied
/// payloads are untrusted: unreadable parts are skipped (logged at Debug), never fatal.
/// </summary>
internal static class SystemInfoReportMapper
{
    /// <summary>Component names of the agent's system-info report.</summary>
    public static class ComponentNames
    {
        public const string Events = "Events";
        public const string OsEnvironment = "OS Environment";
        public const string OsDriverTelemetry = "OS & Driver Telemetry";
        public const string OperatingSystemAndCmi = "Operating System & CMI";
        public const string Software = "Software";
        public const string IndustrialOt = "IndustrialOT";
        public const string LiveTelemetry = "Live Telemetry";
        public const string RealTimeMetrics = "Real-Time Metrics";
    }

    public static ClientPc ToClientPc(SystemInfoRequest request, ILogger logger)
    {
        var clientPc = new ClientPc
        {
            Name = request.Hostname,
            Hostname = request.Hostname,
            MachineIdentifier = request.MachineIdentifier,
            MacAddress = request.MacAddress,
            LastOnline = request.LastOnline != null ? request.LastOnline.ToDateTimeOffset() : DateTimeOffset.UtcNow,
            FreeDiskSpace = request.DiskInfo != null ? new DiskSpaceInfo
            {
                TotalFreeGB = request.DiskInfo.TotalFreeGb,
                OsDriveFreeGB = request.DiskInfo.OsDriveFreeGb,
                Drives = request.DiskInfo.Drives.ToDictionary(kvp => kvp.Key, kvp => kvp.Value)
            } : null
        };

        var items = new List<BaseInventoryItem>();
        var parentResolutions = new List<(BaseInventoryItem Item, string? ParentName, Guid? ParentId)>();

        foreach (var c in request.Components.Where(c => c.Name != ComponentNames.Events && c.Name != ComponentNames.OsEnvironment && c.Name != ComponentNames.LiveTelemetry))
        {
            var item = new PcHardware
            {
                Id = Guid.NewGuid(),
                Name = c.Name,
                Type = c.Type,
                Technology = c.Technology
            };

            string? parentName = null;
            Guid? parentId = null;

            if (!string.IsNullOrEmpty(c.DataJson))
            {
                try
                {
                    var doc = JsonSerializer.Deserialize<JsonDocument>(c.DataJson);
                    item.Metadata = doc;

                    if (doc != null && doc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        if (doc.RootElement.TryGetProperty("ParentComponentName", out var pn) && pn.ValueKind == JsonValueKind.String)
                            parentName = pn.GetString();
                        if (doc.RootElement.TryGetProperty("ParentComponentId", out var pid) && pid.TryGetGuid(out var pGuid))
                            parentId = pGuid;
                    }
                }
                catch (JsonException ex)
                {
                    // Agent-supplied payload: keep the item without metadata.
                    logger.LogDebug(ex, "Component {Component} has unreadable DataJson", c.Name);
                }
            }

            items.Add(item);
            if (!string.IsNullOrEmpty(parentName) || parentId.HasValue)
            {
                parentResolutions.Add((item, parentName, parentId));
            }
        }

        // Link parent-child hierarchy across components
        foreach (var (childItem, parentName, parentId) in parentResolutions)
        {
            if (parentId.HasValue)
            {
                childItem.ParentId = parentId.Value;
            }
            else if (!string.IsNullOrEmpty(parentName))
            {
                var matchingParent = items.FirstOrDefault(i => string.Equals(i.Name, parentName, StringComparison.OrdinalIgnoreCase) && i.Id != childItem.Id);
                if (matchingParent != null)
                {
                    childItem.ParentId = matchingParent.Id;
                }
            }
        }

        clientPc.InventoryItems = items;

        // Map abstract components to properties
        var osComp = request.Components.FirstOrDefault(c =>
            c.Name == ComponentNames.OsEnvironment ||
            c.Name == ComponentNames.OsDriverTelemetry ||
            c.Name == ComponentNames.OperatingSystemAndCmi ||
            c.Name == ComponentNames.Software);
        var industrialOtComp = request.Components.FirstOrDefault(c => c.Name == ComponentNames.IndustrialOt);

        if (osComp != null && !string.IsNullOrEmpty(osComp.DataJson))
        {
            try
            {
                var metaNode = JsonNode.Parse(osComp.DataJson)?.AsObject() ?? new JsonObject();
                if (industrialOtComp != null && !string.IsNullOrEmpty(industrialOtComp.DataJson))
                {
                    using var otDoc = JsonDocument.Parse(industrialOtComp.DataJson);
                    var otRoot = otDoc.RootElement;
                    if (otRoot.TryGetProperty("AdsState", out var adsState))
                        metaNode["TwinCAT_ADS_State"] = adsState.GetString();
                    if (otRoot.TryGetProperty("AdsAmsNetId", out var netId))
                        metaNode["AdsAmsNetId"] = netId.GetString();
                    if (otRoot.TryGetProperty("OpcEndpoint", out var opcEp))
                        metaNode["OpcEndpoint"] = opcEp.GetString();
                    if (otRoot.TryGetProperty("OpcConnected", out var opcConn))
                        metaNode["OpcConnected"] = opcConn.GetBoolean();
                    // Per-driver health of the agent's PLC connections (state, last read, error counts).
                    if (otRoot.TryGetProperty("PlcDrivers", out var plcDrivers) && plcDrivers.ValueKind == JsonValueKind.Array)
                        metaNode["PlcDrivers"] = JsonNode.Parse(plcDrivers.GetRawText());
                }
                clientPc.SystemMetadata = JsonSerializer.Deserialize<JsonDocument>(metaNode.ToJsonString());
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                // Industrial-OT block unreadable or of the wrong shape: store the OS block alone.
                logger.LogDebug(ex, "Could not merge the industrial OT component of {Hostname}", request.Hostname);
                clientPc.SystemMetadata = JsonSerializer.Deserialize<JsonDocument>(osComp.DataJson);
            }

            try
            {
                if (clientPc.SystemMetadata != null && clientPc.SystemMetadata.RootElement.TryGetProperty("IPAddress", out var ipProp) && ipProp.ValueKind == JsonValueKind.String)
                {
                    clientPc.IpAddress = ipProp.GetString();
                }
                else if (clientPc.SystemMetadata != null && clientPc.SystemMetadata.RootElement.TryGetProperty("ipAddress", out var ipProp2) && ipProp2.ValueKind == JsonValueKind.String)
                {
                    clientPc.IpAddress = ipProp2.GetString();
                }
            }
            catch (InvalidOperationException)
            {
                // SystemMetadata root is not an object: the components below may still carry the address.
            }
        }

        if (string.IsNullOrEmpty(clientPc.IpAddress))
        {
            foreach (var c in request.Components)
            {
                if (string.IsNullOrEmpty(c.DataJson)) continue;
                try
                {
                    using var cDoc = JsonDocument.Parse(c.DataJson);
                    if (cDoc.RootElement.TryGetProperty("IPAddress", out var p) && p.ValueKind == JsonValueKind.String)
                    {
                        clientPc.IpAddress = p.GetString();
                        break;
                    }
                    if (cDoc.RootElement.TryGetProperty("ipAddress", out var p2) && p2.ValueKind == JsonValueKind.String)
                    {
                        clientPc.IpAddress = p2.GetString();
                        break;
                    }
                }
                catch (Exception ex) when (ex is JsonException or InvalidOperationException)
                {
                    // Agent-supplied payload: a malformed component is skipped, the next may carry the address.
                    logger.LogDebug(ex, "Component {Component} has unreadable DataJson", c.Name);
                }
            }
        }

        var telemetryComp = LiveTelemetryComponent(request);
        if (telemetryComp != null && !string.IsNullOrEmpty(telemetryComp.DataJson))
        {
            // Unreported or unreadable values stay 0 here (the live view's long-standing shape).
            var (cpu, ram) = ReadLiveUsage(telemetryComp.DataJson, logger, request.Hostname);
            clientPc.ResourceAverages = new ResourceAverages { CpuUsageAverage = cpu ?? 0, RamUsageAverage = ram ?? 0 };
        }

        return clientPc;
    }

    private static InventoryComponent? LiveTelemetryComponent(SystemInfoRequest request) =>
        request.Components.FirstOrDefault(c => c.Name == ComponentNames.LiveTelemetry || c.Name == ComponentNames.RealTimeMetrics);

    /// <summary>
    /// CPU and memory usage (percent) of a live-telemetry component: <c>CpuLoad</c> / <c>RamUsage</c>
    /// ("21.8%") or, without them, <c>CpuUsagePercent</c> / <c>RamUsagePercent</c>. Null for a value that is
    /// missing or unreadable.
    /// </summary>
    private static (double? Cpu, double? Ram) ReadLiveUsage(string dataJson, ILogger logger, string hostname)
    {
        double? cpu = null, ram = null;
        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            var root = doc.RootElement;
            cpu = ReadPercent(root, "CpuLoad", "CpuUsagePercent");
            ram = ReadPercent(root, "RamUsage", "RamUsagePercent");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // Agent-supplied payload: whatever was read before the failure is kept.
            logger.LogDebug(ex, "Live telemetry component of {Hostname} is unreadable", hostname);
        }
        return (cpu, ram);
    }

    private static double? ReadPercent(JsonElement root, string textProperty, string numberProperty)
    {
        if (root.TryGetProperty(textProperty, out var text))
        {
            var str = text.GetString()?.Replace("%", "").Trim();
            return double.TryParse(str, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        }
        return root.TryGetProperty(numberProperty, out var number) && number.TryGetDouble(out var value) ? value : null;
    }

    private const double BytesPerGb = 1024d * 1024d * 1024d;

    /// <summary>
    /// The report's resource values for the per-minute history: CPU and memory percent (0-100) from the
    /// live-telemetry component and the total free disk space in bytes (the agent reports GiB as "GB").
    /// A value that is missing, not finite or out of range is null.
    /// </summary>
    public static ClientPcMetrics.ClientPcResourceSample ToResourceSample(SystemInfoRequest request, ILogger logger)
    {
        double? cpu = null, ram = null;
        var telemetryComp = LiveTelemetryComponent(request);
        if (telemetryComp != null && !string.IsNullOrEmpty(telemetryComp.DataJson))
        {
            (cpu, ram) = ReadLiveUsage(telemetryComp.DataJson, logger, request.Hostname);
        }
        double? diskFreeBytes = request.DiskInfo != null && double.IsFinite(request.DiskInfo.TotalFreeGb) && request.DiskInfo.TotalFreeGb >= 0
            ? Math.Round(request.DiskInfo.TotalFreeGb * BytesPerGb)
            : null;
        return new ClientPcMetrics.ClientPcResourceSample(Percent(cpu), Percent(ram), diskFreeBytes);

        static double? Percent(double? value) => value is { } v && double.IsFinite(v) && v is >= 0 and <= 100 ? v : null;
    }
}
