namespace Heimdall.Agent.Daemon.Infrastructure.Plugins;

using System.Threading.Tasks;
using Heimdall.Contracts.Plugins;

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

    /// <summary>
    /// The OS confinement the manifest declares, for this host and the agent's policy: the start info to launch
    /// (wrapped where the mechanism wraps the command) and the plan. A plan with a refusal must not be launched.
    /// </summary>
    PluginConfinement Confine(PluginManifest manifest, System.Diagnostics.ProcessStartInfo startInfo, string sandboxDir, string? dataDirectory);

    /// <summary>The confinement plan of a manifest without starting anything (install checks, status).</summary>
    PluginConfinementPlan PlanConfinement(PluginManifest manifest, string? dataDirectory = null);
}
