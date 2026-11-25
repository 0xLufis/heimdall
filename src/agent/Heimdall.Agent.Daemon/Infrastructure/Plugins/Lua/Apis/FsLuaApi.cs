namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.Apis;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Heimdall.Contracts.Plugins;
using MoonSharp.Interpreter;

/// <summary>
/// <c>fs</c>: files of the plugin's own data directory (a relative path; always allowed) and below the paths its
/// <b>scoped</b> capabilities grant (<c>fs.read:&lt;path&gt;</c> reads, <c>fs.write:&lt;path&gt;</c> reads and writes). A Lua
/// plugin runs inside the agent with the agent's rights and without OS confinement, so the unscoped forms
/// (<c>fs.read</c> / <c>fs.write</c> = anywhere for a process plugin) grant a Lua plugin nothing beyond its data directory,
/// the agent's own directories (configuration, state with keys and other plugins' data, spool, install directory) stay
/// closed whatever a scope covers, and no path through a symbolic link or junction below the granted directory is
/// followed. Text only (UTF-8), bounded sizes.
/// </summary>
public static class FsLuaApi
{
    public static void Register(Script script, LuaApiContext ctx)
    {
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(ctx);
        var fs = new Table(script);

        fs["read"] = DynValue.NewCallback((_, args) => Guarded(() =>
        {
            var (path, refusal) = Resolve(ctx, "fs.read", LuaApiContext.String(args, 0), write: false);
            if (path == null) return refusal!;
            if (!File.Exists(path)) return LuaApiContext.Refuse("no such file");
            var info = new FileInfo(path);
            if (info.Length > LuaLimits.MaxFileBytes) return LuaApiContext.Refuse($"the file is larger than {LuaLimits.MaxFileBytes} bytes");
            return DynValue.NewString(File.ReadAllText(path, Encoding.UTF8));
        }), "fs.read");

        fs["write"] = DynValue.NewCallback((_, args) => Guarded(() => Write(ctx, "fs.write", args, append: false)), "fs.write");
        fs["append"] = DynValue.NewCallback((_, args) => Guarded(() => Write(ctx, "fs.append", args, append: true)), "fs.append");

        fs["exists"] = DynValue.NewCallback((_, args) => Guarded(() =>
        {
            var (path, refusal) = Resolve(ctx, "fs.exists", LuaApiContext.String(args, 0), write: false);
            if (path == null) return refusal!;
            return DynValue.NewBoolean(File.Exists(path) || Directory.Exists(path));
        }), "fs.exists");

        fs["list"] = DynValue.NewCallback((_, args) => Guarded(() =>
        {
            var (path, refusal) = Resolve(ctx, "fs.list", args.Count == 0 || args[0].IsNil() ? "." : LuaApiContext.String(args, 0), write: false);
            if (path == null) return refusal!;
            if (!Directory.Exists(path)) return LuaApiContext.Refuse("no such directory");
            var list = new Table(script);
            int i = 1;
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos().OrderBy(e => e.Name, StringComparer.Ordinal).Take(LuaLimits.MaxListEntries))
            {
                var row = new Table(script);
                row["name"] = entry.Name;
                bool link = entry.LinkTarget != null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint);
                row["type"] = link ? "link" : entry is DirectoryInfo ? "dir" : "file";
                row["size"] = entry is FileInfo file && !link ? DynValue.NewNumber(file.Length) : DynValue.Nil;
                row["modified"] = LuaApiContext.Iso(entry.LastWriteTimeUtc);
                list[i++] = row;
            }
            return DynValue.NewTable(list);
        }), "fs.list");

        fs["remove"] = DynValue.NewCallback((_, args) => Guarded(() =>
        {
            var (path, refusal) = Resolve(ctx, "fs.remove", LuaApiContext.String(args, 0), write: true);
            if (path == null) return refusal!;
            if (!File.Exists(path)) return DynValue.False;
            File.Delete(path);
            return DynValue.True;
        }), "fs.remove");

        script.Globals["fs"] = fs;
    }

    private static DynValue Write(LuaApiContext ctx, string function, CallbackArguments args, bool append)
    {
        string? content = LuaApiContext.String(args, 1);
        if (content == null && args.Count > 1 && args[1].Type == DataType.Number) content = args[1].ToPrintString();
        if (content == null) return LuaApiContext.Refuse("expected the content as a string");
        int bytes = Encoding.UTF8.GetByteCount(content);
        if (bytes > LuaLimits.MaxFileBytes) return LuaApiContext.Refuse($"the content is larger than {LuaLimits.MaxFileBytes} bytes");
        var (path, refusal) = Resolve(ctx, function, LuaApiContext.String(args, 0), write: true);
        if (path == null) return refusal!;
        if (Directory.Exists(path)) return LuaApiContext.Refuse("the path is a directory");
        if (append && File.Exists(path) && new FileInfo(path).Length + bytes > LuaLimits.MaxAppendedFileBytes)
            return LuaApiContext.Refuse($"the file would grow beyond {LuaLimits.MaxAppendedFileBytes} bytes");
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
        if (append) File.AppendAllText(path, content, new UTF8Encoding(false));
        else File.WriteAllText(path, content, new UTF8Encoding(false));
        return DynValue.True;
    }

    /// <summary>Runs a file operation; an I/O failure answers <c>nil, reason</c> (nothing raises into the script).</summary>
    private static DynValue Guarded(Func<DynValue> operation)
    {
        try
        {
            return operation();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return LuaApiContext.Refuse(ex.Message);
        }
    }

    /// <summary>
    /// The full path the plugin may use for <paramref name="raw"/>, or the refusal (<c>nil, reason</c>). Relative paths
    /// are inside the data directory. Logs a missing capability once per function.
    /// </summary>
    public static (string? Path, DynValue? Refusal) Resolve(LuaApiContext ctx, string function, string? raw, bool write)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        if (string.IsNullOrWhiteSpace(raw) || raw.Contains('\0', StringComparison.Ordinal)) return (null, LuaApiContext.Refuse("expected a path"));
        string dataDirectory = Path.GetFullPath(ctx.Plugin.DataDirectory);
        string full;
        try
        {
            full = Path.GetFullPath(Path.IsPathRooted(raw) ? raw : Path.Combine(dataDirectory, raw));
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return (null, LuaApiContext.Refuse("not a valid path"));
        }

        string? root = null;
        if (IsWithin(full, dataDirectory))
        {
            root = dataDirectory;
            Directory.CreateDirectory(dataDirectory);
        }
        else
        {
            if (!Path.IsPathRooted(raw)) return (null, LuaApiContext.Refuse("a relative path must stay inside the plugin's data directory"));
            foreach (string scope in Scopes(ctx, write))
            {
                if (IsWithin(full, scope)) { root = scope; break; }
            }
            string capability = (write ? PluginCapabilityNames.FileSystemWrite : PluginCapabilityNames.FileSystemRead) + ":" + full;
            if (root == null)
            {
                ctx.Allows(function, capability);   // counted and logged once
                return (null, LuaApiContext.Denied(capability));
            }
            if (ctx.Services.ProtectedDirectories.Any(p => IsWithin(full, Path.GetFullPath(p))))
                return (null, LuaApiContext.Refuse("the agent's own directories are not open to plugins"));
        }

        if (LinkBelow(root, full) is { } link) return (null, LuaApiContext.Refuse($"'{link}' is a link; links are not followed"));
        return (full, null);
    }

    /// <summary>The absolute scopes of the plugin's scoped file capabilities (write: fs.write; read: fs.read and fs.write).</summary>
    private static IEnumerable<string> Scopes(LuaApiContext ctx, bool write)
    {
        foreach (var capability in ctx.Plugin.GrantedCapabilities)
        {
            var (name, scope) = PluginCapabilityNames.Parse(capability);
            if (string.IsNullOrWhiteSpace(scope) || !Path.IsPathRooted(scope)) continue;
            if (scope.Replace('\\', '/').Split('/').Any(segment => segment == "..")) continue;
            if (name == PluginCapabilityNames.FileSystemWrite || (!write && name == PluginCapabilityNames.FileSystemRead))
                yield return Path.TrimEndingDirectorySeparator(Path.GetFullPath(scope));
        }
    }

    /// <summary>The first existing path component strictly below <paramref name="root"/> (down to the target) that is a link, or null.</summary>
    private static string? LinkBelow(string root, string full)
    {
        string relative = Path.GetRelativePath(root, full);
        if (relative == ".") return null;
        string current = root;
        foreach (var segment in relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, segment);
            if (!File.Exists(current) && !Directory.Exists(current) && new FileInfo(current).LinkTarget == null) return null;
            if (PluginSandboxService.IsLink(current)) return current;
        }
        return null;
    }

    private static bool IsWithin(string path, string root)
    {
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        string trimmed = Path.TrimEndingDirectorySeparator(root);
        return path.Equals(trimmed, comparison) || path.StartsWith(trimmed + Path.DirectorySeparatorChar, comparison);
    }
}
