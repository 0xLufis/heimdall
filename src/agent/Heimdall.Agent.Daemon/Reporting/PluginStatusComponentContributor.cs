namespace Heimdall.Agent.Daemon.Reporting;

using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using Heimdall.Agent.Daemon.Infrastructure.Plugins;
using Heimdall.Contracts.Inventory;
using Heimdall.Shared.Protos;

/// <summary>
/// Reports every installed and built-in plugin with its lifecycle status (version, previous version, kind,
/// state, health, restarts, last error) as inventory component <c>plugin:&lt;id&gt;</c> (technology
/// <c>HeimdallPlugin</c>, type <c>Plugin</c>, the <see cref="Heimdall.Contracts.Plugins.PluginStatusReport"/> as JSON).
/// Built-in plugins that are switched off are left out. The backend stores it with the client PC's components; no secrets are part of a status report.
/// </summary>
public sealed class PluginStatusComponentContributor : IMultiComponentContributor
{
    public const string Technology = "HeimdallPlugin";
    public const string ComponentType = "Plugin";

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly IPluginHost _host;

    public PluginStatusComponentContributor(IPluginHost host) => _host = host;

    /// <summary>Every plugin the host knows is listed, so a plugin missing from the report has been removed.</summary>
    public string? Family => ReportedInventoryFamilies.Plugins;

    public InventoryComponent? CreateComponent(SystemInfoData data) => CreateComponents(data).FirstOrDefault();

    public IEnumerable<InventoryComponent> CreateComponents(SystemInfoData data) =>
        _host.GetStatuses().Where(status => !status.IsBuiltIn || status.Enabled).Select(status => new InventoryComponent
        {
            Name = "plugin:" + status.PluginId,
            Technology = Technology,
            Type = ComponentType,
            DataJson = JsonSerializer.Serialize(status, JsonOptions)
        }).ToList();
}
