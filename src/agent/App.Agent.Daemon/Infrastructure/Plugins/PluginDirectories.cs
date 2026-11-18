namespace App.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.IO;
using App.Contracts.Plugins;

/// <summary>
/// The directories the agent derives from a plugin id: its stored versions, its sandbox and its data directory.
/// Each one is the canonical (lower-case) id directly below its root, checked after <see cref="Path.GetFullPath(string)"/>:
/// an id that is not a plugin id (<see cref="PluginIds"/>), or a result that is not a strict child of the root, throws
/// instead of naming the root itself or a directory above it (an id <c>..</c> used to resolve to the agent's install
/// directory, which an uninstall then deleted).
/// </summary>
public static class PluginDirectories
{
    /// <summary><c>&lt;root&gt;/&lt;id&gt;</c> for a valid plugin id; throws <see cref="ArgumentException"/> otherwise.</summary>
    public static string ChildOf(string root, string pluginId)
    {
        string id = PluginIds.Canonicalize(pluginId)
            ?? throw new ArgumentException(PluginIds.Problem(pluginId?.Trim().ToLowerInvariant()) ?? "Not a plugin id.", nameof(pluginId));
        string fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string child = Path.GetFullPath(Path.Combine(fullRoot, id));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!string.Equals(Path.GetDirectoryName(child), fullRoot, comparison) || string.Equals(child, fullRoot, comparison))
            throw new ArgumentException($"The directory of plugin '{PluginIds.Shown(pluginId)}' would not be a child of '{fullRoot}'.", nameof(pluginId));
        return child;
    }
}
