namespace Heimdall.Contracts.Inventory;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;

/// <summary>
/// Values of an agent's report that move with every report without describing the device: the PLC driver health
/// counters and timestamps (<c>PlcDrivers[*]</c>: reads, errors, reconnects, publishes, the last connect / read /
/// publish / error time, a PubSub driver's message counters), the trigger that made the agent report and its priority,
/// and the live PLC values of the industrial-OT component (<c>OpcNodes</c>, <c>AdsSymbols</c>). The backend stores them,
/// but a report that differs from the stored state only in them is no inventory change: an agent with PLC drivers no
/// longer invalidates the inventory caches and broadcasts <c>InventoryUpdated</c> with every report. A driver's state,
/// connection, detail, last error and point counts still count.
/// </summary>
public static class VolatileReportFields
{
    /// <summary>Top-level keys (industrial-OT component) that change with every report.</summary>
    public static readonly IReadOnlySet<string> LiveKeys =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "LastTriggerReason", "TriggerPriority", "OpcNodes", "AdsSymbols" };

    /// <summary>Counters and timestamps of one <c>PlcDrivers</c> entry.</summary>
    public static readonly IReadOnlySet<string> DriverCounters = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "LastConnectedAt", "LastReadAt", "LastPublishedAt", "ReadCount", "ErrorCount", "ReconnectCount", "PublishCount", "LastErrorAt"
    };

    /// <summary>Counters and timestamps of a PubSub driver's <c>PubSub</c> health.</summary>
    public static readonly IReadOnlySet<string> PubSubCounters = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "MessagesReceived", "DataSetMessages", "MetaDataMessages", "Filtered", "DecodeErrors", "SecuredRefused", "AwaitingMetaData",
        "SequenceGaps", "LastMessageAt", "LastDataSetAt"
    };

    /// <summary>
    /// True when both documents hold the same JSON value once the volatile fields are left out of both (both null: equal).
    /// Values compare as <see cref="JsonElement.DeepEquals"/> does: property order, white space and number notation do not
    /// matter.
    /// </summary>
    public static bool SameIgnoringVolatile(JsonDocument? a, JsonDocument? b)
    {
        if (ReferenceEquals(a, b)) return true;
        if (a == null || b == null) return false;
        return JsonElement.DeepEquals(Stable(a.RootElement), Stable(b.RootElement));
    }

    /// <summary>A copy of <paramref name="root"/> without the volatile fields.</summary>
    public static JsonElement Stable(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return root.Clone();
        var copy = JsonNode.Parse(root.GetRawText())!.AsObject();
        RemoveKeys(copy, LiveKeys);
        var drivers = copy.FirstOrDefault(p => string.Equals(p.Key, "PlcDrivers", StringComparison.OrdinalIgnoreCase)).Value;
        if (drivers is JsonArray list)
        {
            foreach (var driver in list.OfType<JsonObject>())
            {
                RemoveKeys(driver, DriverCounters);
                var pubSub = driver.FirstOrDefault(p => string.Equals(p.Key, "PubSub", StringComparison.OrdinalIgnoreCase)).Value;
                if (pubSub is JsonObject counters) RemoveKeys(counters, PubSubCounters);
            }
        }
        return JsonSerializer.SerializeToElement(copy);
    }

    private static void RemoveKeys(JsonObject node, IReadOnlySet<string> keys)
    {
        foreach (var key in node.Select(p => p.Key).Where(keys.Contains).ToList()) node.Remove(key);
    }
}
