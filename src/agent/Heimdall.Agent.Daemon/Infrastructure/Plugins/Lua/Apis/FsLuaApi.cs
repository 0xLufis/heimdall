namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua.Apis;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Heimdall.Contracts.Plugins;
using Microsoft.Win32.SafeHandles;
using MoonSharp.Interpreter;

/// <summary>
/// <c>fs</c>: files of the plugin's own data directory (a relative path; always allowed) and below the paths its
/// <b>scoped</b> capabilities grant (<c>fs.read:&lt;path&gt;</c> reads, <c>fs.write:&lt;path&gt;</c> reads and writes). A Lua
/// plugin runs inside the agent with the agent's rights and without OS confinement, so the unscoped forms
/// (<c>fs.read</c> / <c>fs.write</c> = anywhere for a process plugin) grant a Lua plugin nothing beyond its data directory,
/// the agent's own directories (configuration, state with keys and other plugins' data, spool, install directory) stay
/// closed whatever a scope covers, the operating system's directories (<see cref="SystemDirectories"/>) stay closed unless
/// the agent's own policy names a directory inside them, and no path through a symbolic link or junction (anywhere on
/// the way from the volume root, for a path outside the data directory) is followed. Text only (UTF-8), bounded sizes.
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
            return ReadBounded(path);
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

    /// <summary>
    /// Reads at most <see cref="LuaLimits.MaxFileBytes"/> + 1 bytes, whatever the file says its length is (security review
    /// r8 F6: <c>/dev/zero</c>, a block device or a <c>/proc</c> file report length 0, and reading them whole ran the agent
    /// out of memory). On Linux the file is opened non-blocking, so a FIFO or a terminal cannot hold the call, and a file
    /// that cannot seek (FIFO, socket, terminal) is refused before anything is read.
    /// </summary>
    private static DynValue ReadBounded(string path)
    {
        using var stream = OpenForRead(path);
        if (!stream.CanSeek) return LuaApiContext.Refuse("not a regular file (a FIFO, socket or device is not read)");
        var buffer = new byte[LuaLimits.MaxFileBytes + 1];
        int total = 0;
        while (total < buffer.Length)
        {
            int read = stream.Read(buffer, total, buffer.Length - total);
            if (read <= 0) break;
            total += read;
        }
        if (total > LuaLimits.MaxFileBytes) return LuaApiContext.Refuse($"the file is larger than {LuaLimits.MaxFileBytes} bytes");
        using var reader = new StreamReader(new MemoryStream(buffer, 0, total), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return DynValue.NewString(reader.ReadToEnd());
    }

    private static FileStream OpenForRead(string path)
    {
        if (!OperatingSystem.IsLinux()) return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        int fd = LinuxOpen(path, LinuxReadOnly | LinuxNonBlocking | LinuxCloseOnExec);
        if (fd < 0) throw new IOException($"the file cannot be opened (errno {Marshal.GetLastPInvokeError()})");
        SafeFileHandle? handle = null;
        try
        {
            handle = new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            var stream = new FileStream(handle, FileAccess.Read, 1);
            handle = null;   // the stream owns it now
            return stream;
        }
        finally
        {
            handle?.Dispose();
        }
    }

    private const int LinuxReadOnly = 0;
    private const int LinuxNonBlocking = 0x800;     // O_NONBLOCK (x86, x86-64, ARM, ARM64)
    private const int LinuxCloseOnExec = 0x80000;   // O_CLOEXEC

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int LinuxOpen([MarshalAs(UnmanagedType.LPStr)] string pathname, int flags);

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

        // Windows resolves names the lexical checks below do not see (security review r8 F8): refuse those forms.
        if (OperatingSystem.IsWindows() && WindowsPathRefusal(raw, full) is { } windowsRefusal) return (null, LuaApiContext.Refuse(windowsRefusal));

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
            if (SystemDirectoryOf(full) is { } system && !PolicyNamesInside(ctx, full, system, write))
                return (null, LuaApiContext.Refuse($"'{system}' is a system directory; it is open to a Lua plugin only below a directory inside it that the agent's AllowedPluginCapabilities names (e.g. {(write ? PluginCapabilityNames.FileSystemWrite : PluginCapabilityNames.FileSystemRead)}:{Path.Combine(system, "<dir>")})"));
            // Outside the data directory every component from the volume root on is checked, not only those below the
            // scope: a scope that is itself a link (or lies below one) would otherwise lead into a closed directory.
            if (LinkBelow(Path.GetPathRoot(full) ?? root, full) is { } scopeLink) return (null, LuaApiContext.Refuse($"'{scopeLink}' is a link; links are not followed"));
            return (full, null);
        }

        if (LinkBelow(root, full) is { } link) return (null, LuaApiContext.Refuse($"'{link}' is a link; links are not followed"));
        return (full, null);
    }

    private static readonly System.Text.RegularExpressions.Regex ShortNameSegment = new(@"~[0-9]", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    private static readonly System.Text.RegularExpressions.Regex ReservedDeviceName = new(
        @"^(CON|PRN|AUX|NUL|COM[0-9\u00B9\u00B2\u00B3]|LPT[0-9\u00B9\u00B2\u00B3]|CONIN\$|CONOUT\$|CLOCK\$)(\..*)?$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>
    /// Why a Windows path is refused before any check by prefix (security review r8 F8), or null. The prefix checks
    /// compare text, while Windows also opens a path by names that differ from it: an alternate data stream or index
    /// (<c>C:\ProgramData\Heimdall::$INDEX_ALLOCATION\state</c> is the directory <c>Heimdall</c>), an 8.3 short name
    /// (<c>C:\PROGRA~3\Heimdall</c>), a device or extended-length path (<c>\\.\</c>, <c>\\?\</c>, <c>\??\</c>), a
    /// reserved device name (<c>NUL</c>, <c>COM1.txt</c>), and a segment Windows trims (a trailing dot or space:
    /// <c>Heimdall.</c> is <c>Heimdall</c>). Each form is refused in the script's text and in the full path, so the canonical
    /// path is the only one that reaches the checks (names: in the script's text; device prefixes and streams: also in the
    /// full path). Pure text: unit-tested on every OS, applied on Windows.
    /// </summary>
    public static string? WindowsPathRefusal(string raw, string full)
    {
        ArgumentNullException.ThrowIfNull(raw);
        ArgumentNullException.ThrowIfNull(full);
        foreach (string path in new[] { raw, full })
        {
            string normal = path.Replace('/', '\\');
            if (normal.StartsWith(@"\\?\", StringComparison.Ordinal) || normal.StartsWith(@"\\.\", StringComparison.Ordinal) || normal.StartsWith(@"\??\", StringComparison.Ordinal))
                return "device and extended-length paths (\\\\?\\, \\\\.\\) are not accepted";
            int start = normal.Length >= 2 && normal[1] == ':' ? 2 : 0;
            if (normal.IndexOf(':', start) >= 0) return "a ':' after the drive (an alternate data stream) is not accepted";
            // Names: in the script's own text (a relative path is below the agent's data directory, whose own path the
            // agent chose and may itself contain a short name, e.g. a temp directory under C:\Users\RUNNER~1).
            if (!ReferenceEquals(path, raw)) continue;
            foreach (string segment in normal.Split('\\', StringSplitOptions.RemoveEmptyEntries))
            {
                if (segment is "." or "..") continue;
                if (segment.EndsWith('.') || segment.EndsWith(' ')) return $"'{segment}' ends with a dot or a space, which Windows drops; use the name without it";
                if (ShortNameSegment.IsMatch(segment)) return $"'{segment}' looks like an 8.3 short name; use the long name";
                if (ReservedDeviceName.IsMatch(segment.TrimEnd())) return $"'{segment}' is a reserved device name";
            }
        }
        return null;
    }

    /// <summary>
    /// Directories of the operating system that stay closed to a Lua plugin even inside a granted scope (security review
    /// r8 F1): a plugin runs with the agent's rights (root / SYSTEM), so a write there is code execution on the host and a
    /// read there reaches other processes' secrets (<c>/proc/&lt;pid&gt;/environ</c>, <c>/etc/shadow</c>). The agent's own
    /// directories are closed separately (<see cref="LuaPluginServices.ProtectedDirectories"/>), without exception.
    /// </summary>
    public static IReadOnlyList<string> SystemDirectories { get; } = BuildSystemDirectories();

    private static string[] BuildSystemDirectories()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new[]
            {
                "/etc", "/proc", "/sys", "/dev", "/boot", "/root", "/home", "/usr", "/bin", "/sbin", "/lib", "/lib32", "/lib64",
                "/libx32", "/run", "/var/run", "/var/spool/cron", "/var/lib/systemd", "/snap"
            };
        }
        string systemDrive = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.Windows)) is { Length: > 0 } drive ? drive : @"C:\";
        var list = new List<string>
        {
            Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft"),
            Path.Combine(systemDrive, "Users"),
            Path.Combine(systemDrive, "TwinCAT"),
            Path.Combine(systemDrive, "System Volume Information"),
            Path.Combine(systemDrive, "$Recycle.Bin"),
            Path.Combine(systemDrive, "Recovery"),
            Path.Combine(systemDrive, "Boot")
        };
        return list.Where(d => !string.IsNullOrWhiteSpace(d)).Select(d => Path.TrimEndingDirectorySeparator(Path.GetFullPath(d))).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>The system directory (<see cref="SystemDirectories"/>) <paramref name="full"/> lies in, or null.</summary>
    public static string? SystemDirectoryOf(string full) => SystemDirectories.FirstOrDefault(d => IsWithin(full, d));

    /// <summary>
    /// Whether the agent's policy itself (<c>AllowedPluginCapabilities</c>, set on the host) names a directory inside
    /// <paramref name="system"/> that covers <paramref name="full"/>: <c>fs.read:/etc/recipes</c> opens <c>/etc/recipes</c>
    /// for reading; a wider grant (<c>fs.read:/</c>, <c>*</c>, an unscoped <c>fs.read</c>) never opens a system directory.
    /// </summary>
    private static bool PolicyNamesInside(LuaApiContext ctx, string full, string system, bool write)
    {
        foreach (var grant in ctx.Services.Configuration.Config.AllowedPluginCapabilities ?? new List<string>())
        {
            if (string.IsNullOrWhiteSpace(grant)) continue;
            var (name, scope) = PluginCapabilityNames.Parse(grant.Trim());
            if (string.IsNullOrWhiteSpace(scope) || !Path.IsPathRooted(scope)) continue;
            if (scope.Replace('\\', '/').Split('/').Any(segment => segment == "..")) continue;
            if (name != PluginCapabilityNames.FileSystemWrite && (write || name != PluginCapabilityNames.FileSystemRead)) continue;
            string granted;
            try { granted = Path.TrimEndingDirectorySeparator(Path.GetFullPath(scope)); }
            catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { continue; }
            if (IsWithin(granted, system) && IsWithin(full, granted)) return true;
        }
        return false;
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
