namespace Heimdall.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Heimdall.Contracts.Plugins;

/// <summary>
/// Service contract for managing, verifying, installing, and executing agent plugins: the catalogue of
/// installed (signed bundle) and built-in plugins, install / upgrade / rollback / uninstall, and per-plugin
/// settings. Service plugins are run by <see cref="IPluginHost"/>.
/// </summary>
public interface IPluginManager
{
    /// <summary>
    /// Installs a plugin bundle after verifying its cryptographic signature or routing to development sandbox.
    /// A newer version replaces the installed one and keeps it as the previous version; an older one is refused.
    /// </summary>
    Task<PluginInstallResult> InstallPluginAsync(PluginPackageBundle bundle);

    /// <summary>
    /// Executes an installed command plugin.
    /// </summary>
    Task<PluginExecutionResult> ExecutePluginAsync(string pluginId, string[]? arguments = null);

    /// <summary>
    /// Uninstalls a plugin and purges any installed files or sandbox data.
    /// </summary>
    Task<bool> UninstallPluginAsync(string pluginId);

    /// <summary>Makes the previous version current again (the replaced version is kept, so it can be undone).</summary>
    Task<PluginInstallResult> RollbackAsync(string pluginId);

    /// <summary>
    /// Returns the manifests of all currently installed plugins (bundles, not built-ins).
    /// </summary>
    IReadOnlyList<PluginManifest> GetInstalledPlugins();

    /// <summary>Installed and built-in plugins with normalized manifests.</summary>
    IReadOnlyList<PluginDescriptor> GetCatalog();

    PluginDescriptor? Find(string pluginId);

    /// <summary>Raised with the plugin id after an install, upgrade, rollback, uninstall or settings change.</summary>
    event EventHandler<string>? PluginsChanged;

    bool IsEnabled(PluginDescriptor descriptor);

    /// <summary>Why the plugin cannot run now (disabled, incompatible, capability no longer allowed, missing dependency, invalid configuration), or null.</summary>
    string? GetBlockingReason(PluginDescriptor descriptor);

    /// <summary>Effective configuration (schema defaults + configured values); problems are appended.</summary>
    JsonObject ResolveConfiguration(PluginDescriptor descriptor, List<string> problems);

    /// <summary>Changes enabled state and / or merges configuration values (null value = remove), validated against the schema, persisted in agent.json.</summary>
    Task<PluginOperationResult> ConfigureAsync(string pluginId, bool? enabled, JsonObject? configuration);

    /// <summary>
    /// Verifies the cryptographic RSA signature of a plugin manifest against the trusted master public key.
    /// </summary>
    bool VerifySignature(PluginManifest manifest);
}
