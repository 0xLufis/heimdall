namespace Heimdall.Contracts.Plugins;

using System;
using System.Collections.Generic;
using System.Linq;

/// <summary>
/// The OS-level confinement a process plugin declares in its signed manifest
/// (<see cref="PluginManifest.Confinement"/>). The agent applies it when it starts the plugin's process and
/// refuses to start the plugin where it cannot (unless the agent's own policy allows unconfined plugins).
/// </summary>
public record PluginConfinementOptions
{
    /// <summary>One of <see cref="PluginConfinementLevels.All"/>; null / empty = <see cref="PluginConfinementLevels.Default"/>.</summary>
    public string? Level { get; init; }
}

public static class PluginConfinementLevels
{
    /// <summary>
    /// No OS confinement: the process runs like a child of the agent. The manifest is supplied by the plugin, so
    /// this only takes effect on agents whose own policy opts in (<c>AllowUnconfinedPlugins</c>).
    /// </summary>
    public const string None = "none";
    /// <summary>
    /// The system and other users' data are read-only, private temporary directory, no new privileges, and the
    /// network follows the declared capabilities.
    /// </summary>
    public const string Standard = "standard";
    /// <summary>
    /// Additionally the whole file system is read-only except the plugin's own directories and its declared
    /// <c>fs.write</c> paths, home directories are hidden, devices and kernel interfaces are closed, and without
    /// the <c>process</c> capability no further process may be started.
    /// </summary>
    public const string Strict = "strict";

    public static readonly IReadOnlyList<string> All = new[] { None, Standard, Strict };

    /// <summary>The level of a manifest that declares none: confined.</summary>
    public const string Default = Standard;

    /// <summary>The unprivileged system account a confined plugin process runs as on Linux (both levels).</summary>
    public const string LinuxAccount = "heimdall-plugin";

    /// <summary>The canonical level name, or null for an unknown one. Null / empty is <see cref="Default"/>.</summary>
    public static string? Normalize(string? level)
    {
        if (string.IsNullOrWhiteSpace(level)) return Default;
        return All.FirstOrDefault(l => string.Equals(l, level.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The level a manifest effectively has (an unknown declared level counts as the default; validation reports it).</summary>
    public static string Effective(PluginManifest manifest) => Normalize(manifest.Confinement?.Level) ?? Default;
}

/// <summary>
/// What a manifest's confinement level and capabilities mean, in words a reviewer can check before a plugin is
/// countersigned, and the same facts the agent turns into OS settings (<c>PluginConfinementPlanner</c>).
/// </summary>
public sealed record PluginConfinementSummary(
    string Level,
    bool Declared,
    string Network,
    IReadOnlyList<string> ReadOnlyPaths,
    IReadOnlyList<string> WritablePaths,
    bool MayStartProcesses,
    bool MayShowWindows,
    IReadOnlyList<string> Implies)
{
    /// <summary><c>unrestricted</c>, <c>loopback</c> or <c>none</c>.</summary>
    public static string NetworkOf(IReadOnlyList<string> capabilities)
    {
        var names = capabilities.Select(c => PluginCapabilityNames.Parse(c).Name).ToHashSet();
        if (names.Contains(PluginCapabilityNames.Network)) return "unrestricted";
        // The local extension API is a loopback service.
        return names.Contains(PluginCapabilityNames.NetworkLoopback) || names.Contains(PluginCapabilityNames.LocalApi) ? "loopback" : "none";
    }

    /// <summary>The scopes of a file-system capability; <c>*</c> for the unscoped form (anywhere).</summary>
    public static List<string> Paths(IReadOnlyList<string> capabilities, string name) =>
        capabilities.Select(PluginCapabilityNames.Parse).Where(c => c.Name == name)
            .Select(c => string.IsNullOrWhiteSpace(c.Scope) ? "*" : c.Scope!).Distinct(StringComparer.Ordinal).ToList();

    public static PluginConfinementSummary Of(PluginManifest manifest)
    {
        var capabilities = PluginManifestRules.EffectiveCapabilities(manifest);
        var names = capabilities.Select(c => PluginCapabilityNames.Parse(c).Name).ToHashSet();
        string level = PluginConfinementLevels.Effective(manifest);
        string network = NetworkOf(capabilities);
        var read = Paths(capabilities, PluginCapabilityNames.FileSystemRead);
        var write = Paths(capabilities, PluginCapabilityNames.FileSystemWrite);
        bool process = names.Contains(PluginCapabilityNames.Process);
        bool display = names.Contains(PluginCapabilityNames.Display);

        var implies = new List<string>();
        if (PluginRuntimes.IsLua(manifest))
        {
            // A Lua plugin is no process: the agent's Lua sandbox and capability checks confine it, at every level.
            implies.Add("Lua plugin: runs inside the agent in the Lua sandbox (no os / io / debug / load, time and memory budget per call); no OS confinement applies, the declared level is not used.");
            implies.Add(network switch
            {
                "unrestricted" => "Network: http.request to any host (capability 'network').",
                "loopback" => "Network: http.request to the local host only.",
                _ => "Network: none."
            });
            var readScoped = read.Where(p => p != "*").ToList();
            var writeScoped = write.Where(p => p != "*").ToList();
            implies.Add(readScoped.Count + writeScoped.Count == 0
                ? "File system: its own data directory only (kv store, relative fs paths)."
                : $"File system: its own data directory{(readScoped.Count > 0 ? "; read " + string.Join(", ", readScoped) : string.Empty)}{(writeScoped.Count > 0 ? "; write " + string.Join(", ", writeScoped) : string.Empty)} (scoped grants only; the agent's own directories stay closed).");
            return new PluginConfinementSummary(level, !string.IsNullOrWhiteSpace(manifest.Confinement?.Level), network, readScoped, writeScoped, false, false, implies);
        }
        if (level == PluginConfinementLevels.None)
        {
            implies.Add("No OS confinement: the process can do what the agent's account can. Runs only on agents that opted in (AllowUnconfinedPlugins).");
        }
        else
        {
            implies.Add("No new privileges; private temporary directory; the operating system directories are read-only.");
            implies.Add($"Linux: runs as the unprivileged account '{PluginConfinementLevels.LinuxAccount}' without capabilities; mount and privileged system calls are refused.");
            implies.Add(network switch
            {
                "unrestricted" => "Network: unrestricted (capability 'network').",
                "loopback" => "Network: the local host only.",
                _ => "Network: none."
            });
            if (level == PluginConfinementLevels.Strict)
            {
                implies.Add(write.Contains("*")
                    ? "File system: writable anywhere the account may write (unscoped 'fs.write'); home directories hidden unless declared."
                    : $"File system: read-only except the plugin's own directories{(write.Count > 0 ? " and " + string.Join(", ", write) : string.Empty)}; home directories hidden unless declared.");
                implies.Add(process ? "May start further processes (capability 'process')." : "May not start further processes.");
                implies.Add("Devices and kernel interfaces are closed.");
            }
            else
            {
                implies.Add("File system: home directories are read-only; other writable locations stay writable for the account.");
            }
            if (!display) implies.Add("No access to the interactive desktop.");
        }
        return new PluginConfinementSummary(level, !string.IsNullOrWhiteSpace(manifest.Confinement?.Level), network, read, write, process, display, implies);
    }
}
