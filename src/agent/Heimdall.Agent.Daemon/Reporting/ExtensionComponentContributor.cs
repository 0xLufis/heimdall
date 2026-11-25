namespace Heimdall.Agent.Daemon.Reporting;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Heimdall.Agent.Daemon.Extensions;
using Heimdall.Contracts.Extensions;
using Heimdall.Contracts.Inventory;
using Heimdall.Shared.Protos;

/// <summary>
/// Contributes custom components registered via the agent extension API or installed plugins
/// directly into the agent's scheduled telemetry report.
/// </summary>
public class ExtensionComponentContributor : IMultiComponentContributor
{
    private readonly IExtensionRegistry _registry;

    public ExtensionComponentContributor(IExtensionRegistry registry)
    {
        _registry = registry;
    }

    /// <summary>Every active registration is listed, so a component missing from the report is no longer registered.</summary>
    public string? Family => ReportedInventoryFamilies.Extensions;

    public InventoryComponent? CreateComponent(SystemInfoData data)
    {
        return CreateComponents(data).FirstOrDefault();
    }

    public IEnumerable<InventoryComponent> CreateComponents(SystemInfoData data)
    {
        var activeSubmissions = _registry.GetActiveComponents();
        var components = new List<InventoryComponent>();

        foreach (var sub in activeSubmissions)
        {
            // Build unified component payload integrating metadata and tree parent hints
            object? parsedData = null;
            if (!string.IsNullOrEmpty(sub.DataJson))
            {
                try
                {
                    parsedData = JsonSerializer.Deserialize<JsonElement>(sub.DataJson);
                }
                catch (JsonException)
                {
                    // Not JSON: the extension's raw text is reported as is.
                    parsedData = sub.DataJson;
                }
            }
            else
            {
                parsedData = sub.Data;
            }

            var envelope = new
            {
                Data = parsedData,
                sub.ParentComponentName,
                sub.ParentComponentId,
                sub.MachineId,
                sub.IsSigned,
                sub.IsSandboxed,
                sub.PluginId,
                sub.SubmittedAtUtc
            };

            string envelopeJson = JsonSerializer.Serialize(envelope);

            components.Add(new InventoryComponent
            {
                Name = sub.ComponentName,
                Technology = sub.Technology,
                Type = sub.ComponentType,
                DataJson = envelopeJson
            });
        }

        return components;
    }
}
