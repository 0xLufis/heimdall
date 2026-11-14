namespace App.Agent.Daemon.Infrastructure.Plugins;

using System.Threading.Tasks;
using App.Contracts.Plugins;

/// <summary>
/// Service contract for executing plugins within an isolated sandbox boundary.
/// Enforces development-only execution for unsigned plugins while strictly disallowing
/// unsigned code in production.
/// </summary>
public interface IPluginSandboxService
{
    /// <summary>
    /// Executes a plugin inside an isolated development sandbox.
    /// Throws or fails if current environment is Production and the plugin is unsigned.
    /// </summary>
    Task<PluginExecutionResult> ExecuteSandboxedAsync(PluginPackageBundle bundle, string[]? arguments = null);

    /// <summary>
    /// Cleans up and purges sandbox files for a given plugin identifier.
    /// </summary>
    void PurgeSandbox(string pluginId);

    /// <summary>
    /// Returns the absolute sandbox directory path for a plugin.
    /// </summary>
    string GetSandboxDirectory(string pluginId);

    /// <summary>Writes the bundle's files into the sandbox and resolves the entrypoint (service plugins stage once per start).</summary>
    Task<PluginStaging> StageAsync(PluginPackageBundle bundle);

    /// <summary>The start info for a staged plugin (interpreter, sanitized arguments, scrubbed environment).</summary>
    System.Diagnostics.ProcessStartInfo CreateStartInfo(PluginManifest manifest, string sandboxDir, string entrypointPath, string[]? arguments);
}
