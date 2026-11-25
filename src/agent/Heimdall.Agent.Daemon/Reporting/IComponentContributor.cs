namespace Heimdall.Agent.Daemon.Reporting;

using System.Collections.Generic;
using Heimdall.Contracts.Inventory;
using Heimdall.Shared.Protos;

/// <summary>
/// Contributor that constructs an InventoryComponent for an endpoint subsystem.
/// </summary>
public interface IComponentContributor
{
    /// <summary>
    /// Constructs an inventory component from gathered system info. Returns null if data is absent.
    /// </summary>
    InventoryComponent? CreateComponent(SystemInfoData data);

    /// <summary>
    /// The inventory family (<see cref="ReportedInventoryFamilies"/>) of this contributor's components, or null when they
    /// are not stored as inventory items (events, live CPU / RAM). A contributor that does not say reports extensions.
    /// </summary>
    string? Family => ReportedInventoryFamilies.Extensions;

    /// <summary>
    /// Whether the components created from <paramref name="data"/> are all this family has on the device right now (none at
    /// all included). Only then does the report declare the family complete (<c>SystemInfoRequest.coverage</c>), and only
    /// then does the backend remove stored items of the family that the report does not name. False when the slice was not
    /// collected this cycle or a probe read nothing.
    /// </summary>
    bool IsComplete(SystemInfoData data) => true;
}

/// <summary>
/// Contributor that can yield multiple inventory components from custom sources, plugins, or extensions.
/// </summary>
public interface IMultiComponentContributor : IComponentContributor
{
    /// <summary>
    /// Constructs zero or more inventory components.
    /// </summary>
    IEnumerable<InventoryComponent> CreateComponents(SystemInfoData data);
}
