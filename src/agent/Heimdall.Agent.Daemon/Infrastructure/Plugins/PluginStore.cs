namespace Heimdall.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Heimdall.Agent.Daemon.Infrastructure.Security;
using Heimdall.Contracts.Plugins;
using Heimdall.Contracts.Sanitization;
using Microsoft.Extensions.Logging;

/// <summary>An installed plugin: the active bundle and the one it replaced (kept for rollback).</summary>
public sealed record StoredPlugin(
    string PluginId,
    PluginPackageBundle Current,
    PluginPackageBundle? Previous,
    DateTimeOffset InstalledUtc);

/// <summary>Persistence of installed plugins (current + previous version).</summary>
public interface IPluginStore
{
    IReadOnlyList<StoredPlugin> LoadAll();
    void Save(StoredPlugin plugin);
    void Delete(string pluginId);
}

/// <summary>Keeps plugins in memory only (tests, and agents constructed without a state directory).</summary>
public sealed class InMemoryPluginStore : IPluginStore
{
    private readonly ConcurrentDictionary<string, StoredPlugin> _plugins = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<StoredPlugin> LoadAll() => _plugins.Values.ToList();
    public void Save(StoredPlugin plugin) => _plugins[plugin.PluginId] = plugin;
    public void Delete(string pluginId) => _plugins.TryRemove(pluginId, out _);
}

/// <summary>
/// Installed plugins on disk below <c>&lt;state&gt;/plugins</c>:
/// <c>&lt;id&gt;/plugin.json</c> (current / previous version, install time) and
/// <c>&lt;id&gt;/versions/&lt;version&gt;.json</c> (the bundle as received, signatures included, so the
/// agent re-verifies it at every start). Only the current and the previous version are kept.
/// Files are written atomically and owner-only.
/// </summary>
public sealed class FilePluginStore : IPluginStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true, PropertyNameCaseInsensitive = true };

    private readonly string _root;
    private readonly ILogger? _logger;

    public FilePluginStore(string rootDirectory, ILogger? logger = null)
    {
        _root = rootDirectory;
        _logger = logger;
    }

    private sealed record IndexFile(string PluginId, string CurrentVersion, string? PreviousVersion, DateTimeOffset InstalledUtc);

    /// <summary><c>&lt;root&gt;/&lt;id&gt;</c>, a strict child of the store root (<see cref="PluginDirectories"/>).</summary>
    private string PluginDirectory(string pluginId) => PluginDirectories.ChildOf(_root, pluginId);
    private static string VersionFile(string pluginDirectory, string version) =>
        Path.Combine(pluginDirectory, "versions", StringSanitizer.ToSafeToken(version) + ".json");

    /// <summary>
    /// Every stored plugin, one per id: a plugin found in more than one directory (a copy, a directory of an older agent
    /// version) is loaded from the one installed last, and the others are named in the log (review plugins-15: which
    /// one won used to depend on the directory order).
    /// </summary>
    public IReadOnlyList<StoredPlugin> LoadAll()
    {
        var result = new List<StoredPlugin>();
        if (!Directory.Exists(_root)) return result;
        var directories = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var directory in Directory.EnumerateDirectories(_root))
        {
            try
            {
                string indexPath = Path.Combine(directory, "plugin.json");
                if (AtomicFile.TryRead(indexPath, out var indexBytes, out _) != FileDefect.None) continue;
                var index = JsonSerializer.Deserialize<IndexFile>(indexBytes, JsonOptions);
                if (index == null) continue;
                if (PluginIds.Problem(index.PluginId) is { } idProblem)
                {
                    _logger?.LogWarning("Plugin directory '{Directory}' is skipped: {Problem}", directory, idProblem);
                    continue;
                }
                var current = ReadBundle(VersionFile(directory, index.CurrentVersion));
                if (current == null)
                {
                    _logger?.LogWarning("Installed plugin '{PluginId}' v{Version} has no readable bundle; skipped.", index.PluginId, index.CurrentVersion);
                    continue;
                }
                var previous = index.PreviousVersion == null ? null : ReadBundle(VersionFile(directory, index.PreviousVersion));
                RestrictStoredFiles(directory);
                var plugin = new StoredPlugin(index.PluginId, current, previous, index.InstalledUtc);
                int existing = result.FindIndex(p => string.Equals(p.PluginId, plugin.PluginId, StringComparison.OrdinalIgnoreCase));
                if (existing < 0)
                {
                    result.Add(plugin);
                    directories[plugin.PluginId] = directory;
                    continue;
                }
                bool newer = plugin.InstalledUtc > result[existing].InstalledUtc;
                _logger?.LogWarning("Plugin '{PluginId}' is stored twice ({Kept} is loaded, {Ignored} is not); remove the one not loaded.",
                    plugin.PluginId, newer ? directory : directories[plugin.PluginId], newer ? directories[plugin.PluginId] : directory);
                if (newer)
                {
                    result[existing] = plugin;
                    directories[plugin.PluginId] = directory;
                }
            }
            catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "Plugin directory '{Directory}' could not be read; skipped.", directory);
            }
        }
        return result;
    }

    private static PluginPackageBundle? ReadBundle(string path) =>
        AtomicFile.TryRead(path, out var bytes, out _) == FileDefect.None
            ? JsonSerializer.Deserialize<PluginPackageBundle>(bytes, JsonOptions)
            : null;

    public void Save(StoredPlugin plugin)
    {
        string directory = PluginDirectory(plugin.PluginId);
        // Readable by the service account only, on Windows too (RestrictedFile; AtomicFile's owner-only mode is Unix-only).
        RestrictedFile.Write(VersionFile(directory, plugin.Current.Manifest.Version), JsonSerializer.SerializeToUtf8Bytes(plugin.Current, JsonOptions));
        if (plugin.Previous != null)
            RestrictedFile.Write(VersionFile(directory, plugin.Previous.Manifest.Version), JsonSerializer.SerializeToUtf8Bytes(plugin.Previous, JsonOptions));

        var index = new IndexFile(plugin.PluginId, plugin.Current.Manifest.Version, plugin.Previous?.Manifest.Version, plugin.InstalledUtc);
        RestrictedFile.Write(Path.Combine(directory, "plugin.json"), JsonSerializer.SerializeToUtf8Bytes(index, JsonOptions));

        // Versions older than the previous one are no longer needed.
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { VersionFile(directory, plugin.Current.Manifest.Version) };
        if (plugin.Previous != null) keep.Add(VersionFile(directory, plugin.Previous.Manifest.Version));
        string versions = Path.Combine(directory, "versions");
        foreach (var file in Directory.EnumerateFiles(versions, "*.json"))
        {
            if (!keep.Contains(Path.GetFullPath(file)) && !keep.Contains(file)) AtomicFile.TryDelete(file);
        }
    }

    /// <summary>
    /// Restricts the files of a plugin stored by an older agent, which wrote them with the directory's permissions on
    /// Windows (readable by every local user, review docs-08); files written now are restricted from the start.
    /// </summary>
    private static void RestrictStoredFiles(string directory)
    {
        RestrictedFile.Restrict(Path.Combine(directory, "plugin.json"));
        string versions = Path.Combine(directory, "versions");
        if (!Directory.Exists(versions)) return;
        foreach (var file in Directory.EnumerateFiles(versions, "*.json")) RestrictedFile.Restrict(file);
    }

    /// <summary>Deletes the plugin's directory and every other directory of the store that holds the same plugin.</summary>
    public void Delete(string pluginId)
    {
        var directories = new List<string> { PluginDirectory(pluginId) };
        if (Directory.Exists(_root))
        {
            foreach (var directory in Directory.EnumerateDirectories(_root))
            {
                if (directories.Contains(directory, StringComparer.Ordinal)) continue;
                try
                {
                    if (AtomicFile.TryRead(Path.Combine(directory, "plugin.json"), out var indexBytes, out _) == FileDefect.None
                        && JsonSerializer.Deserialize<IndexFile>(indexBytes, JsonOptions) is { } index
                        && string.Equals(index.PluginId, pluginId, StringComparison.OrdinalIgnoreCase))
                    {
                        directories.Add(directory);
                    }
                }
                catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
                {
                    // Not a plugin directory this store can read: left alone.
                }
            }
        }
        foreach (var directory in directories)
        {
            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger?.LogWarning(ex, "Plugin directory '{Directory}' could not be removed completely.", directory);
            }
        }
    }
}
