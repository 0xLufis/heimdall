namespace Heimdall.Backend.Api.Services;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Heimdall.Contracts.Inventory;
using Heimdall.Infrastructure.Repositories;
using Heimdall.Shared.Entities;
using Heimdall.Shared.Protos;
using Microsoft.Extensions.Logging;

/// <summary>An agent report mapped for the upsert: the client PC it describes and what it carries in full.</summary>
internal sealed record MappedSystemInfoReport(ClientPc ClientPc, ReportedInventoryScope Scope);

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

    /// <summary>
    /// The client PC an agent report describes, and what the report carries in full (<see cref="ReportedInventoryScope"/>).
    /// A report without <c>coverage</c> (agents before the declaration existed) declares no family complete, so the upsert
    /// removes nothing it does not name. A blank component (only empty values: an older agent's heartbeat sends one for
    /// the hardware and software slices it did not collect) carries no data: it changes no stored item, does not count
    /// for its family and is not taken as the OS block.
    /// </summary>
    /// <param name="request">The agent's report.</param>
    /// <param name="logger">Debug log of unreadable parts.</param>
    /// <param name="receivedAt">
    /// When the report reached the backend: the client PC's last-seen time. The report's own <c>last_online</c> is the
    /// agent's clock, which may be minutes slow (a reporting PC shown offline) or hours fast (shown online long after it
    /// stopped); it only orders the agent's own reports (<see cref="AgentReportReplay"/>).
    /// </param>
    public static MappedSystemInfoReport Map(SystemInfoRequest request, ILogger logger, DateTimeOffset receivedAt)
    {
        var clientPc = new ClientPc
        {
            Name = request.Hostname,
            // Only an RFC 1123 host name is stored as one (security review r10 A3-2: the certificate issue matches PCs by host
            // name, and "*" became a wildcard certificate); the display name keeps what the device reported.
            Hostname = ReportedHostname(request, logger),
            MachineIdentifier = request.MachineIdentifier,
            MacAddress = request.MacAddress,
            LastOnline = receivedAt,
            FreeDiskSpace = request.DiskInfo != null ? new DiskSpaceInfo
            {
                TotalFreeGB = request.DiskInfo.TotalFreeGb,
                OsDriveFreeGB = request.DiskInfo.OsDriveFreeGb,
                Drives = request.DiskInfo.Drives.ToDictionary(kvp => kvp.Key, kvp => kvp.Value)
            } : null
        };

        var completeFamilies = new HashSet<string>(request.Coverage?.CompleteFamilies ?? Enumerable.Empty<string>(), StringComparer.Ordinal);
        var items = new List<BaseInventoryItem>();
        // Parents are resolved by the upsert, after matching: the ids given to this report's objects are thrown away
        // for every component the client PC already has.
        var parents = new List<ReportedParentHint>();

        foreach (var c in request.Components.Where(c => c.Name != ComponentNames.Events && c.Name != ComponentNames.OsEnvironment && c.Name != ComponentNames.LiveTelemetry))
        {
            try
            {
                var doc = ReadData(c, logger);
                if (doc != null && ReportedInventoryFamilies.IsBlank(doc.RootElement))
                {
                    if (ReportedInventoryFamilies.Of(c.Name) is { } family) completeFamilies.Remove(family);
                    logger.LogDebug("Component {Component} of {Hostname} carries no values; the stored one is kept", c.Name, request.Hostname);
                    continue;
                }

                var item = new PcHardware
                {
                    Id = Guid.NewGuid(),
                    Name = c.Name,
                    Type = c.Type,
                    Technology = c.Technology,
                    Metadata = doc
                };

                var (parentName, parentId) = ParentHints(doc);
                items.Add(item);
                if (!string.IsNullOrEmpty(parentName) || parentId.HasValue)
                {
                    parents.Add(new ReportedParentHint(c.Name, parentName, parentId));
                }
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException or ArgumentException)
            {
                // Agent-supplied payload: a component that cannot be read is left out, never the whole report; its
                // family is then not complete, so the stored item stays.
                if (ReportedInventoryFamilies.Of(c.Name) is { } family) completeFamilies.Remove(family);
                logger.LogDebug(ex, "Component {Component} of {Hostname} could not be read; left out of this report", c.Name, request.Hostname);
            }
        }

        clientPc.InventoryItems = items;

        // system_metadata: the report replaces only the slices it carries. The OS block (OS / software component) and
        // the industrial-OT keys are independent: a heartbeat has no OS block but current PLC driver health, a
        // diagnostic snapshot an OS block but no industrial-OT component.
        var metadata = new JsonObject();
        var slices = AgentMetadataSlices.None;

        var osComp = request.Components.FirstOrDefault(c =>
            c.Name == ComponentNames.OsEnvironment ||
            c.Name == ComponentNames.OsDriverTelemetry ||
            c.Name == ComponentNames.OperatingSystemAndCmi ||
            c.Name == ComponentNames.Software);
        if (osComp != null && ReadData(osComp, logger) is { RootElement.ValueKind: JsonValueKind.Object } osDoc && !ReportedInventoryFamilies.IsBlank(osDoc.RootElement))
        {
            foreach (var property in osDoc.RootElement.EnumerateObject())
            {
                if (IsAddressKey(property.Name))
                {
                    // The web app builds .rdp files and dwmrc:// links from it: only an IP literal is stored, else null.
                    var address = ReportedAddress(property.Value, request, logger);
                    metadata[property.Name] = address;
                    clientPc.IpAddress ??= address;
                    continue;
                }
                metadata[property.Name] = JsonNode.Parse(property.Value.GetRawText());
            }
            slices |= AgentMetadataSlices.Os;
        }

        var industrialOtComp = request.Components.FirstOrDefault(c => c.Name == ComponentNames.IndustrialOt);
        if (industrialOtComp != null)
        {
            if (ReadData(industrialOtComp, logger) is { RootElement.ValueKind: JsonValueKind.Object } otDoc && !ReportedInventoryFamilies.IsBlank(otDoc.RootElement))
            {
                var otRoot = otDoc.RootElement;
                if (otRoot.TryGetProperty("AdsState", out var adsState) && adsState.ValueKind == JsonValueKind.String)
                    metadata["TwinCAT_ADS_State"] = adsState.GetString();
                if (otRoot.TryGetProperty("AdsAmsNetId", out var netId) && netId.ValueKind == JsonValueKind.String)
                    metadata["AdsAmsNetId"] = netId.GetString();
                if (otRoot.TryGetProperty("OpcEndpoint", out var opcEp) && opcEp.ValueKind == JsonValueKind.String)
                    metadata["OpcEndpoint"] = opcEp.GetString();
                if (otRoot.TryGetProperty("OpcConnected", out var opcConn) && opcConn.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    metadata["OpcConnected"] = opcConn.GetBoolean();
                // Per-driver health of the agent's PLC connections (state, last read, error counts).
                if (otRoot.TryGetProperty("PlcDrivers", out var plcDrivers) && plcDrivers.ValueKind == JsonValueKind.Array)
                    metadata["PlcDrivers"] = JsonNode.Parse(plcDrivers.GetRawText());
                slices |= AgentMetadataSlices.IndustrialOt;
            }
            else
            {
                logger.LogDebug("Industrial OT component of {Hostname} is unreadable; the stored values are kept", request.Hostname);
            }
        }
        else if (completeFamilies.Contains(ReportedInventoryFamilies.IndustrialOt))
        {
            // The agent has no PLC connection (any more): its industrial-OT keys go.
            slices |= AgentMetadataSlices.IndustrialOt;
        }

        if (slices != AgentMetadataSlices.None)
        {
            clientPc.SystemMetadata = JsonDocument.Parse(metadata.ToJsonString());
        }

        if (string.IsNullOrEmpty(clientPc.IpAddress))
        {
            foreach (var c in request.Components)
            {
                if (string.IsNullOrEmpty(c.DataJson)) continue;
                try
                {
                    using var cDoc = JsonDocument.Parse(c.DataJson);
                    if (cDoc.RootElement.ValueKind != JsonValueKind.Object) continue;
                    foreach (var property in cDoc.RootElement.EnumerateObject())
                    {
                        if (IsAddressKey(property.Name) && ReportedAddress(property.Value, request, logger) is { } address)
                        {
                            clientPc.IpAddress = address;
                            break;
                        }
                    }
                    if (clientPc.IpAddress != null) break;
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

        return new MappedSystemInfoReport(clientPc, new ReportedInventoryScope(completeFamilies, slices) { Parents = parents });
    }

    /// <summary>
    /// The parent an extension component names in its envelope: <c>ParentComponentName</c> and <c>ParentComponentId</c>, each
    /// only when it is a string (a Guid for the id). The agent writes <c>"ParentComponentId": null</c> when none is set, on which
    /// <see cref="JsonElement.TryGetGuid(out Guid)"/> throws instead of returning false.
    /// </summary>
    private static (string? Name, Guid? Id) ParentHints(JsonDocument? doc)
    {
        if (doc == null || doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null);
        var root = doc.RootElement;
        string? name = root.TryGetProperty("ParentComponentName", out var pn) && pn.ValueKind == JsonValueKind.String ? pn.GetString() : null;
        Guid? id = root.TryGetProperty("ParentComponentId", out var pid) && pid.ValueKind == JsonValueKind.String && pid.TryGetGuid(out var guid) ? guid : null;
        return (name, id);
    }

    private static bool IsAddressKey(string name) => string.Equals(name, "IPAddress", StringComparison.OrdinalIgnoreCase);

    /// <summary>Devices whose invalid IP address was logged (once per device and process).</summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> InvalidAddressLogged = new(StringComparer.Ordinal);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> InvalidHostnameLogged = new(StringComparer.Ordinal);

    /// <summary>
    /// The reported IP address in its normal form (<see cref="Heimdall.Contracts.Sanitization.IpAddressLiteral"/>); null when the
    /// value is missing, null or not a plain IP literal. A value that is not one is logged once per device: it could inject
    /// settings into the .rdp file or redirect the dwmrc:// link the web app builds from it.
    /// </summary>
    private static string? ReportedHostname(SystemInfoRequest request, ILogger logger)
    {
        var hostname = Heimdall.Contracts.Sanitization.HostNames.NormalizeOrNull(request.Hostname);
        if (hostname == null && !string.IsNullOrWhiteSpace(request.Hostname))
        {
            var device = request.MachineIdentifier ?? string.Empty;
            if (InvalidHostnameLogged.Count > 10_000) InvalidHostnameLogged.Clear();
            if (InvalidHostnameLogged.TryAdd(device, 0))
            {
                logger.LogWarning("{Hostname} ({MachineIdentifier}) reports a host name that is not an RFC 1123 host name; it is stored as no host name",
                    Heimdall.Contracts.Sanitization.StringSanitizer.StripCrlf(request.Hostname), Heimdall.Contracts.Sanitization.StringSanitizer.StripCrlf(device));
            }
        }
        return hostname;
    }

    private static string? ReportedAddress(JsonElement value, SystemInfoRequest request, ILogger logger)
    {
        if (value.ValueKind == JsonValueKind.Null) return null;
        var address = value.ValueKind == JsonValueKind.String ? Heimdall.Contracts.Sanitization.IpAddressLiteral.Normalize(value.GetString()) : null;
        if (address == null)
        {
            var device = request.MachineIdentifier ?? string.Empty;
            if (InvalidAddressLogged.Count > 10_000) InvalidAddressLogged.Clear();
            if (InvalidAddressLogged.TryAdd(device, 0))
            {
                logger.LogWarning("{Hostname} ({MachineIdentifier}) reports an IP address that is not an IP literal; it is stored as no address",
                    Heimdall.Contracts.Sanitization.StringSanitizer.StripCrlf(request.Hostname), Heimdall.Contracts.Sanitization.StringSanitizer.StripCrlf(device));
            }
        }
        return address;
    }

    /// <summary>A component's data, or null when it has none or it is not JSON (logged at Debug).</summary>
    private static JsonDocument? ReadData(InventoryComponent component, ILogger logger)
    {
        if (string.IsNullOrEmpty(component.DataJson)) return null;
        try
        {
            return JsonDocument.Parse(component.DataJson);
        }
        catch (JsonException ex)
        {
            // Agent-supplied payload: the component is kept without its data.
            logger.LogDebug(ex, "Component {Component} has unreadable DataJson", component.Name);
            return null;
        }
    }

    private static InventoryComponent? LiveTelemetryComponent(SystemInfoRequest request) =>
        request.Components.FirstOrDefault(c => c.Name == ComponentNames.LiveTelemetry || c.Name == ComponentNames.RealTimeMetrics);

    /// <summary>
    /// CPU and memory usage (percent) of a live-telemetry component: the numbers <c>CpuUsagePercent</c> /
    /// <c>RamUsagePercent</c> or, without them, the texts <c>CpuLoad</c> / <c>RamUsage</c> ("21.8%"). Null for a value
    /// that is missing or unreadable.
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

    /// <summary>
    /// The number when the component has it. The text is the agent's display form: older agents formatted it in
    /// the machine's culture ("7,3%" on a German or Hungarian system), which an invariant parse with thousands
    /// separators read as 73. It is read only as a fallback, as an invariant decimal without thousands separators;
    /// anything else is no value.
    /// </summary>
    private static double? ReadPercent(JsonElement root, string textProperty, string numberProperty)
    {
        if (root.TryGetProperty(numberProperty, out var number) && number.ValueKind == JsonValueKind.Number && number.TryGetDouble(out var value))
        {
            return value;
        }
        if (root.TryGetProperty(textProperty, out var text) && text.ValueKind == JsonValueKind.String)
        {
            var str = text.GetString()!.Replace("%", "", StringComparison.Ordinal).Trim();
            return double.TryParse(str, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
        }
        return null;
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
