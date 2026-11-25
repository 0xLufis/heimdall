namespace Heimdall.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.IO;
using System.Linq;
using Heimdall.Contracts.Plugins;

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

    /// <summary>Name of a plugin's writable directory below its own directory: <c>&lt;root&gt;/&lt;id&gt;/data</c>.</summary>
    public const string DataDirectoryName = "data";

    /// <summary>The plugin's own writable directory, <c>&lt;root&gt;/&lt;id&gt;/data</c> (throws for anything that is not a plugin id).</summary>
    public static string DataDirectory(string root, string pluginId) => Path.Combine(ChildOf(root, pluginId), DataDirectoryName);

    /// <summary>
    /// The root of the tree an absolute Linux data directory of the layout <c>&lt;root&gt;/&lt;id&gt;/data</c> belongs to (the
    /// agent's plugin tree, which also holds the other plugins' data and the stored bundles), or null for a directory of
    /// another layout, or directly below <c>/</c>. Lexical (the confinement planner is pure).
    /// </summary>
    public static string? TreeOfDataDirectory(string? dataDirectory)
    {
        if (string.IsNullOrWhiteSpace(dataDirectory) || !dataDirectory.StartsWith('/')) return null;
        var segments = dataDirectory.TrimEnd('/').Split('/');
        if (segments.Length < 4 || segments[^1] != DataDirectoryName || !PluginIds.IsValid(segments[^2])
            || segments.Skip(1).Any(segment => segment is "" or "." or "..")) return null;
        return string.Join('/', segments[..^2]);
    }
}
