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
            return ReadBounded(WalkRoot(ctx, path), path);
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
            // Enumeration stops after the limit before sorting (security review r9 N10: a directory with millions of
            // entries was read whole); a larger directory lists the first entries the file system returns, sorted.
            foreach (var entry in new DirectoryInfo(path).EnumerateFileSystemInfos().Take(LuaLimits.MaxListEntries).OrderBy(e => e.Name, StringComparer.Ordinal))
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
            return DynValue.NewBoolean(RemoveFile(WalkRoot(ctx, path), path));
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
        return WriteText(WalkRoot(ctx, path), path, content, append) is { } problem ? LuaApiContext.Refuse(problem) : DynValue.True;
    }

    /// <summary>
    /// Where the no-follow walk of <paramref name="full"/> starts: the plugin's data directory for a path inside it (the
    /// agent chose that path), else the volume root (as <see cref="Resolve"/> checks links from there).
    /// </summary>
    private static string WalkRoot(LuaApiContext ctx, string full)
    {
        string dataDirectory = Path.GetFullPath(ctx.Plugin.DataDirectory);
        return IsWithin(full, dataDirectory) ? dataDirectory : Path.GetPathRoot(full) ?? dataDirectory;
    }

    /// <summary>
    /// Writes (or appends) <paramref name="content"/> to <paramref name="full"/>, creating missing directories below
    /// <paramref name="root"/>; null, or why not. On Linux no link below <paramref name="root"/> is followed by the open
    /// itself (security review r9 N5: <see cref="Resolve"/> checked the path for links and the write then opened it by path,
    /// so a local user who swapped a directory for a link in between redirected a root write, e.g. into
    /// <c>/etc/cron.d</c>): each directory is opened with <c>O_NOFOLLOW</c> relative to the one above it
    /// (<c>openat</c>), and the file with <c>O_NOFOLLOW | O_NONBLOCK</c>; a link, a FIFO or another non-regular file is
    /// refused. On Windows the opened handle's final path is verified before anything is written (<see cref="WindowsHandles"/>,
    /// security review r10 [E] A1; not run on Windows yet). On macOS and FreeBSD the path is opened as checked (see
    /// <c>docs/api/LUA_AGENT_API.md</c> 4.10 for what remains).
    /// </summary>
    public static string? WriteText(string root, string full, string content, bool append)
    {
        ArgumentNullException.ThrowIfNull(content);
        var encoding = new UTF8Encoding(false);
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsWindows())
        {
            if (append && File.Exists(full) && new FileInfo(full).Length + encoding.GetByteCount(content) > LuaLimits.MaxAppendedFileBytes)
                return $"the file would grow beyond {LuaLimits.MaxAppendedFileBytes} bytes";
            string? directory = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            if (append) File.AppendAllText(full, content, encoding);
            else File.WriteAllText(full, content, encoding);
            return null;
        }

        // Windows: overwriting a program, library or script the system runs is code execution as SYSTEM (the analogue
        // of the execute bit below, security review r10 [E] A1).
        if (OperatingSystem.IsWindows() && WindowsHandles.ExecutableExtensionRefusal(full) is { } executable) return executable;
        using var stream = OpenForWrite(root, full);
        if (!stream.CanSeek) return "not a regular file (a FIFO, socket or device is not written)";
        // Overwriting a program or script the system runs later is code execution as root (security review r9 N6).
        if (OperatingSystem.IsLinux() && (File.GetUnixFileMode(stream.SafeFileHandle) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0)
            return "an executable file is not written";
        byte[] bytes = encoding.GetBytes(content);
        if (append)
        {
            if (stream.Length + bytes.Length > LuaLimits.MaxAppendedFileBytes) return $"the file would grow beyond {LuaLimits.MaxAppendedFileBytes} bytes";
            stream.Seek(0, SeekOrigin.End);
        }
        else
        {
            stream.SetLength(0);
        }
        stream.Write(bytes, 0, bytes.Length);
        return null;
    }

    /// <summary>The file to write, opened without following a link (Linux) or verified by its final path (Windows).</summary>
    private static FileStream OpenForWrite(string root, string full)
    {
        if (OperatingSystem.IsWindows()) return WindowsHandles.Open(root, full, WindowsHandles.Access.Write);
        using var parent = NoFollow.OpenParent(root, full, create: true, out string leaf);
        return NoFollow.OpenFile(parent, leaf, full, write: true);
    }

    /// <summary>
    /// Removes the file <paramref name="full"/> (Linux: <c>unlinkat</c> in the directory opened without following links;
    /// Windows: through a handle whose final path was verified, see <see cref="WindowsHandles"/>).
    /// </summary>
    private static bool RemoveFile(string root, string full)
    {
        if (OperatingSystem.IsWindows()) return WindowsHandles.Delete(root, full);
        if (!OperatingSystem.IsLinux())
        {
            File.Delete(full);
            return true;
        }
        using var parent = NoFollow.OpenParent(root, full, create: false, out string leaf);
        return NoFollow.Unlink(parent, leaf, full);
    }

    /// <summary>
    /// Reads at most <see cref="LuaLimits.MaxFileBytes"/> + 1 bytes, whatever the file says its length is (security review
    /// r8 F6: <c>/dev/zero</c>, a block device or a <c>/proc</c> file report length 0, and reading them whole ran the agent
    /// out of memory). On Linux the file is opened non-blocking, so a FIFO or a terminal cannot hold the call, and a file
    /// that cannot seek (FIFO, socket, terminal) is refused before anything is read.
    /// </summary>
    private static DynValue ReadBounded(string root, string path)
    {
        using var stream = OpenForRead(root, path);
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

    private static FileStream OpenForRead(string root, string path)
    {
        if (OperatingSystem.IsWindows()) return WindowsHandles.Open(root, path, WindowsHandles.Access.Read);
        if (!OperatingSystem.IsLinux()) return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1);
        using var parent = NoFollow.OpenParent(root, path, create: false, out string leaf);
        return NoFollow.OpenFile(parent, leaf, path, write: false);
    }

    /// <summary>
    /// Linux: opening a path without following any link below a trusted root, one component at a time (<c>openat</c> with
    /// <c>O_NOFOLLOW</c>), so the object opened is the one the path names at the moment of the open, whatever was
    /// checked before (security review r9 N5). Flag values are the kernel's generic ones; ARM and ARM64 differ for
    /// <c>O_DIRECTORY</c> / <c>O_NOFOLLOW</c>.
    /// </summary>
    public static class NoFollow
    {
        private const int ReadOnly = 0;
        private const int WriteOnly = 1;
        private const int Create = 0x40;              // O_CREAT
        private const int NonBlocking = 0x800;        // O_NONBLOCK
        private const int CloseOnExec = 0x80000;      // O_CLOEXEC
        private const int PathOnly = 0x200000;        // O_PATH
        private static readonly bool Arm = RuntimeInformation.ProcessArchitecture is Architecture.Arm or Architecture.Arm64 or Architecture.Armv6;
        private static readonly int DirectoryOnly = Arm ? 0x4000 : 0x10000; // O_DIRECTORY
        private static readonly int NoFollowLink = Arm ? 0x8000 : 0x20000; // O_NOFOLLOW
        private const uint NewDirectoryMode = 0x1FF;     // 0777 (less the umask), as Directory.CreateDirectory
        private const uint NewFileMode = 0x1B6;          // 0666 (less the umask), as File.WriteAllText
        private const int ErrNoEntry = 2, ErrNoDevice = 6, ErrExists = 17, ErrNotDirectory = 20, ErrIsDirectory = 21, ErrLoop = 40;

        /// <summary>
        /// The directory that holds <paramref name="full"/>, opened from <paramref name="root"/> (followed: the agent's data
        /// directory or the volume root) through every component below it without following a link; missing directories
        /// are created when <paramref name="create"/>. <paramref name="leaf"/> is the last component.
        /// </summary>
        public static SafeFileHandle OpenParent(string root, string full, bool create, out string leaf)
        {
            string relative = Path.GetRelativePath(root, full);
            var segments = relative.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
            if (relative == "." || segments.Length == 0 || segments.Any(s => s == "..")) throw new IOException($"'{full}' is not below '{root}'");
            leaf = segments[^1];
            var current = Handle(LinuxOpen(root, PathOnly | DirectoryOnly | CloseOnExec), root);
            string shown = root;
            try
            {
                foreach (string segment in segments[..^1])
                {
                    shown = Path.Combine(shown, segment);
                    int fd = LinuxOpenAt(current, segment, PathOnly | DirectoryOnly | NoFollowLink | CloseOnExec, 0);
                    if (fd < 0 && create && Marshal.GetLastPInvokeError() == ErrNoEntry)
                    {
                        if (LinuxMkdirAt(current, segment, NewDirectoryMode) < 0 && Marshal.GetLastPInvokeError() != ErrExists)
                            throw new IOException($"'{shown}' cannot be created (errno {Marshal.GetLastPInvokeError()})");
                        fd = LinuxOpenAt(current, segment, PathOnly | DirectoryOnly | NoFollowLink | CloseOnExec, 0);
                    }
                    var next = Handle(fd, shown);
                    current.Dispose();
                    current = next;
                }
                return current;
            }
            catch
            {
                current.Dispose();
                throw;
            }
        }

        /// <summary>The file <paramref name="leaf"/> in <paramref name="parent"/>, not followed if it is a link, opened non-blocking; created for a write.</summary>
        public static FileStream OpenFile(SafeFileHandle parent, string leaf, string full, bool write)
        {
            int flags = (write ? WriteOnly | Create : ReadOnly) | NoFollowLink | NonBlocking | CloseOnExec;
            SafeFileHandle? handle = Handle(LinuxOpenAt(parent, leaf, flags, NewFileMode), full);
            try
            {
                var stream = new FileStream(handle, write ? FileAccess.Write : FileAccess.Read, 1);
                handle = null;   // the stream owns it now
                return stream;
            }
            finally
            {
                handle?.Dispose();
            }
        }

        /// <summary>Removes the file <paramref name="leaf"/> of <paramref name="parent"/> (a link itself, never its target); false when there is none or it is a directory.</summary>
        public static bool Unlink(SafeFileHandle parent, string leaf, string full)
        {
            if (LinuxUnlinkAt(parent, leaf, 0) == 0) return true;
            int errno = Marshal.GetLastPInvokeError();
            if (errno is ErrNoEntry or ErrIsDirectory) return false;
            throw new IOException($"'{full}' cannot be removed (errno {errno})");
        }

        private static SafeFileHandle Handle(int fd, string shown)
        {
            if (fd >= 0) return new SafeFileHandle((IntPtr)fd, ownsHandle: true);
            int errno = Marshal.GetLastPInvokeError();
            throw errno switch
            {
                ErrLoop or ErrNotDirectory => new IOException($"'{shown}' is a link (or not a directory); links are not followed"),
                ErrNoDevice => new IOException($"'{shown}' is not a regular file (a FIFO, socket or device is not opened)"),
                ErrIsDirectory => new IOException($"'{shown}' is a directory"),
                ErrNoEntry => new FileNotFoundException($"'{shown}' does not exist"),
                _ => new IOException($"'{shown}' cannot be opened (errno {errno})")
            };
        }

        [DllImport("libc", EntryPoint = "open", SetLastError = true)]
        private static extern int LinuxOpen([MarshalAs(UnmanagedType.LPStr)] string pathname, int flags);

        [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
        private static extern int LinuxOpenAt(SafeFileHandle dirfd, [MarshalAs(UnmanagedType.LPStr)] string pathname, int flags, uint mode);

        [DllImport("libc", EntryPoint = "mkdirat", SetLastError = true)]
        private static extern int LinuxMkdirAt(SafeFileHandle dirfd, [MarshalAs(UnmanagedType.LPStr)] string pathname, uint mode);

        [DllImport("libc", EntryPoint = "unlinkat", SetLastError = true)]
        private static extern int LinuxUnlinkAt(SafeFileHandle dirfd, [MarshalAs(UnmanagedType.LPStr)] string pathname, int flags);
    }

    /// <summary>
    /// Windows: the check-then-open race of security review r10 [E] A1 (r9 N5 covered Linux only). On Windows an
    /// unprivileged user creates an NTFS junction in any directory they can write, or an object-manager link under
    /// <c>\RPC Control</c>, so a directory or file in a granted scope swapped for a link after <see cref="Resolve"/> would
    /// redirect a write made as SYSTEM. Every file is therefore opened as follows, and the I/O goes through the handle:
    /// <list type="number">
    /// <item>the trusted root (the plugin's data directory or the volume root) is opened and its final path read
    /// (<c>GetFinalPathNameByHandle</c>), so a short name or a mount in the agent's own root does not count as a
    /// redirection;</item>
    /// <item>each directory below it is opened with <c>FILE_FLAG_OPEN_REPARSE_POINT</c> (a junction is opened as itself,
    /// not followed) and kept open without <c>FILE_SHARE_DELETE</c> until the file is done, so it cannot be renamed or
    /// deleted in between; a missing one is created first (for a write); a reparse point is refused, and so is a final
    /// path other than the root's final path plus the expected relative path;</item>
    /// <item>the file is opened (created for a write) with <c>FILE_FLAG_OPEN_REPARSE_POINT</c>, and refused when it is a
    /// reparse point or its final path is not the expected one. A file created by this open at the wrong place is
    /// deleted through its handle before the refusal; nothing is written or truncated before the check.</item>
    /// </list>
    /// What remains: an empty directory created at a redirected place is not removed; hard links are not detected.
    /// The decision (<see cref="FinalPathRefusal"/>, <see cref="NormalizeFinalPath"/>,
    /// <see cref="ExecutableExtensionRefusal"/>) is pure and unit-tested on every OS. <b>The Win32 calls were written
    /// against the documented API and have NOT been run on Windows</b> (no Windows host in the development or CI
    /// environment of this change); the Windows agent tests must exercise them before a release relies on them.
    /// </summary>
    public static class WindowsHandles
    {
        /// <summary>What a file is opened for.</summary>
        public enum Access { Read, Write, Delete }

        private const uint GenericRead = 0x80000000, GenericWrite = 0x40000000, DeleteAccess = 0x10000, ReadAttributes = 0x80;
        private const uint ShareRead = 1, ShareWrite = 2, ShareDelete = 4;
        private const uint CreateNew = 1, OpenExisting = 3;
        private const uint BackupSemantics = 0x02000000, OpenReparsePoint = 0x00200000;
        private const int ErrFileNotFound = 2, ErrPathNotFound = 3, ErrFileExists = 80, ErrAlreadyExists = 183;
        private const int FileDispositionInfo = 4;

        private static readonly string[] ExecutableExtensions =
        {
            ".exe", ".dll", ".sys", ".drv", ".ocx", ".cpl", ".scr", ".com", ".msi", ".msp", ".ps1", ".psm1", ".psd1", ".bat",
            ".cmd", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh", ".hta", ".lnk", ".pif", ".reg", ".inf"
        };

        /// <summary>
        /// Why a write to <paramref name="full"/> is refused because Windows runs or loads such a file (the analogue of the
        /// Linux execute-bit refusal, r9 N6: a plugin running as SYSTEM that overwrites a DLL or script next to a service
        /// executes code), or null. Pure: unit-tested on every OS.
        /// </summary>
        public static string? ExecutableExtensionRefusal(string full)
        {
            ArgumentNullException.ThrowIfNull(full);
            string name = full.Replace('/', '\\');
            name = name[(name.LastIndexOf('\\') + 1)..];
            int dot = name.LastIndexOf('.');
            if (dot < 0) return null;
            string extension = name[dot..];
            return ExecutableExtensions.Contains(extension, StringComparer.OrdinalIgnoreCase)
                ? $"a '{extension}' file (a program, library or script Windows runs) is not written"
                : null;
        }

        /// <summary>
        /// A path as <c>GetFinalPathNameByHandle</c> (<c>VOLUME_NAME_DOS</c>) returns it, in the form <see cref="Resolve"/>
        /// works with: <c>\\?\C:\a</c> is <c>C:\a</c>, <c>\\?\UNC\server\share\a</c> is <c>\\server\share\a</c>; a trailing
        /// separator is dropped except on a drive root (<c>C:\</c>). Pure.
        /// </summary>
        public static string NormalizeFinalPath(string finalPath)
        {
            ArgumentNullException.ThrowIfNull(finalPath);
            string path = finalPath.Replace('/', '\\');
            if (path.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) path = @"\\" + path[8..];
            else if (path.StartsWith(@"\\?\", StringComparison.Ordinal)) path = path[4..];
            string trimmed = path.TrimEnd('\\');
            return trimmed.Length == 2 && trimmed[1] == ':' ? trimmed + @"\" : trimmed.Length == 0 ? path : trimmed;
        }

        /// <summary>
        /// Why the object opened for <paramref name="full"/> is not the one checked, or null: its final path
        /// (<paramref name="openedFinalPath"/>) must be the final path of the trusted <paramref name="root"/>
        /// (<paramref name="rootFinalPath"/>) followed by the part of <paramref name="full"/> below <paramref name="root"/>,
        /// compared without case. Any junction, symbolic link or mount point on the way changes the final path. Pure.
        /// </summary>
        public static string? FinalPathRefusal(string root, string full, string rootFinalPath, string openedFinalPath)
        {
            ArgumentNullException.ThrowIfNull(root);
            ArgumentNullException.ThrowIfNull(full);
            ArgumentNullException.ThrowIfNull(rootFinalPath);
            ArgumentNullException.ThrowIfNull(openedFinalPath);
            string rootText = NormalizeFinalPath(root), fullText = NormalizeFinalPath(full);
            string rootPrefix = rootText.EndsWith('\\') ? rootText : rootText + @"\";
            if (!fullText.Equals(rootText, StringComparison.OrdinalIgnoreCase) && !fullText.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase))
                return $"'{full}' is not below '{root}'";
            string relative = fullText.Length > rootPrefix.Length ? fullText[rootPrefix.Length..] : string.Empty;
            string rootFinal = NormalizeFinalPath(rootFinalPath);
            string expected = relative.Length == 0 ? rootFinal : (rootFinal.EndsWith('\\') ? rootFinal : rootFinal + @"\") + relative;
            string actual = NormalizeFinalPath(openedFinalPath);
            return actual.Equals(expected, StringComparison.OrdinalIgnoreCase)
                ? null
                : $"'{full}' leads to '{actual}' (a link, junction or mount point on the way); links are not followed";
        }

        /// <summary>Opens <paramref name="full"/> below <paramref name="root"/> as described on the class (Windows only).</summary>
        public static FileStream Open(string root, string full, Access access)
        {
            var held = new List<SafeFileHandle>();
            SafeFileHandle? file = null;
            try
            {
                file = OpenVerified(root, full, access, held);
                var stream = new FileStream(file, access == Access.Read ? FileAccess.Read : FileAccess.Write, 1);
                file = null;   // the stream owns it now
                return stream;
            }
            finally
            {
                file?.Dispose();
                foreach (var handle in held) handle.Dispose();
            }
        }

        /// <summary>Deletes the file <paramref name="full"/> through a verified handle (Windows only); false when there is none.</summary>
        public static bool Delete(string root, string full)
        {
            var held = new List<SafeFileHandle>();
            try
            {
                using SafeFileHandle file = OpenVerified(root, full, Access.Delete, held);
                if ((File.GetAttributes(file) & FileAttributes.Directory) != 0) return false;
                MarkForDeletion(file, full);
                return true;
            }
            catch (FileNotFoundException)
            {
                return false;
            }
            finally
            {
                foreach (var handle in held) handle.Dispose();
            }
        }

        private static SafeFileHandle OpenVerified(string root, string full, Access access, List<SafeFileHandle> held)
        {
            string rootFinal;
            using (var rootHandle = CreateFile(Win32Path(root), ReadAttributes, ShareRead | ShareWrite | ShareDelete, OpenExisting, BackupSemantics, root))
                rootFinal = FinalPath(rootHandle, root);
            string rootText = NormalizeFinalPath(root);
            string relative = NormalizeFinalPath(full)[(rootText.EndsWith('\\') ? rootText.Length : rootText.Length + 1)..];
            string[] segments = relative.Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0 || segments.Any(s => s is "." or "..")) throw new IOException($"'{full}' is not below '{root}'");

            string current = rootText;
            foreach (string segment in segments[..^1])
            {
                current = current.EndsWith('\\') ? current + segment : current + @"\" + segment;
                if (access == Access.Write && !Directory.Exists(current)) Directory.CreateDirectory(current);
                // Kept open without FILE_SHARE_DELETE: the directory cannot be renamed or deleted (and so not replaced by
                // a junction) until the file is done.
                var directory = CreateFile(Win32Path(current), ReadAttributes, ShareRead | ShareWrite, OpenExisting, BackupSemantics | OpenReparsePoint, current);
                held.Add(directory);
                Verify(directory, root, current, rootFinal);
            }

            SafeFileHandle file;
            bool created = false;
            switch (access)
            {
                case Access.Read:
                    file = CreateFile(Win32Path(full), GenericRead, ShareRead | ShareWrite | ShareDelete, OpenExisting, OpenReparsePoint, full);
                    break;
                case Access.Delete:
                    file = CreateFile(Win32Path(full), DeleteAccess | ReadAttributes, ShareRead | ShareWrite | ShareDelete, OpenExisting, OpenReparsePoint, full);
                    break;
                default:
                    // An existing file is opened without DELETE (another program may hold it without FILE_SHARE_DELETE); a
                    // new one with DELETE, so it can be removed again if it landed at the wrong place.
                    file = TryCreateFile(Win32Path(full), GenericWrite | ReadAttributes, ShareRead, OpenExisting, OpenReparsePoint, out int error);
                    if (file.IsInvalid && error == ErrFileNotFound)
                    {
                        file.Dispose();
                        file = CreateFile(Win32Path(full), GenericWrite | ReadAttributes | DeleteAccess, ShareRead, CreateNew, OpenReparsePoint, full);
                        created = true;
                    }
                    else if (file.IsInvalid)
                    {
                        file.Dispose();
                        throw Failure(error, full);
                    }
                    break;
            }
            try
            {
                Verify(file, root, full, rootFinal);
                return file;
            }
            catch
            {
                if (created)
                {
                    try { MarkForDeletion(file, full); } catch (IOException) { /* the refusal below is what matters */ }
                }
                file.Dispose();
                throw;
            }
        }

        private static void Verify(SafeFileHandle handle, string root, string path, string rootFinal)
        {
            if ((File.GetAttributes(handle) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"'{path}' is a link (a junction or symbolic link); links are not followed");
            if (FinalPathRefusal(root, path, rootFinal, FinalPath(handle, path)) is { } refusal) throw new IOException(refusal);
        }

        private static string FinalPath(SafeFileHandle handle, string shown)
        {
            var buffer = new char[1024];
            while (true)
            {
                uint length = GetFinalPathNameByHandle(handle, buffer, (uint)buffer.Length, 0);   // FILE_NAME_NORMALIZED | VOLUME_NAME_DOS
                if (length == 0) throw new IOException($"the final path of '{shown}' cannot be read (error {Marshal.GetLastPInvokeError()})");
                if (length < buffer.Length) return new string(buffer, 0, (int)length);
                buffer = new char[length + 1];
            }
        }

        private static void MarkForDeletion(SafeFileHandle handle, string shown)
        {
            byte delete = 1;   // FILE_DISPOSITION_INFO.DeleteFile
            if (!SetFileInformationByHandle(handle, FileDispositionInfo, ref delete, 1))
                throw new IOException($"'{shown}' cannot be removed (error {Marshal.GetLastPInvokeError()})");
        }

        /// <summary>The extended-length form, so a long path opens and Win32 does not re-normalise a checked path.</summary>
        private static string Win32Path(string full)
        {
            string path = full.Replace('/', '\\');
            return path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        }

        private static SafeFileHandle CreateFile(string path, uint access, uint share, uint disposition, uint flags, string shown)
        {
            var handle = TryCreateFile(path, access, share, disposition, flags, out int error);
            if (!handle.IsInvalid) return handle;
            handle.Dispose();
            throw Failure(error, shown);
        }

        private static SafeFileHandle TryCreateFile(string path, uint access, uint share, uint disposition, uint flags, out int error)
        {
            var handle = CreateFileW(path, access, share, IntPtr.Zero, disposition, flags, IntPtr.Zero);
            error = handle.IsInvalid ? Marshal.GetLastPInvokeError() : 0;
            return handle;
        }

        private static Exception Failure(int error, string shown) => error switch
        {
            ErrFileNotFound or ErrPathNotFound => new FileNotFoundException($"'{shown}' does not exist"),
            ErrFileExists or ErrAlreadyExists => new IOException($"'{shown}' was created by someone else in between; try again"),
            _ => new IOException($"'{shown}' cannot be opened (error {error})")
        };

        [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string lpFileName, uint dwDesiredAccess, uint dwShareMode, IntPtr lpSecurityAttributes, uint dwCreationDisposition, uint dwFlagsAndAttributes, IntPtr hTemplateFile);

        [DllImport("kernel32.dll", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandle(SafeFileHandle hFile, [Out] char[] lpszFilePath, uint cchFilePath, uint dwFlags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetFileInformationByHandle(SafeFileHandle hFile, int fileInformationClass, ref byte lpFileInformation, uint dwBufferSize);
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
            if (ctx.Services.ProtectedDirectories.Any(p => IsWithinClosed(full, Path.GetFullPath(p))))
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
            // The local volumes under another name (\\localhost\C$, \\127.0.0.1\C$, \\<this machine>\...) are not
            // reparse points, so neither the link check nor the prefix checks see them (security review r9 N8).
            if (normal.StartsWith(@"\\", StringComparison.Ordinal) && IsLocalHost(normal[2..].Split('\\')[0]))
                return "a UNC path to this machine is not accepted; use the local path";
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

    /// <summary>Whether a UNC host names this machine: <c>localhost</c>, a loopback or unspecified address, or the machine's own name.</summary>
    public static bool IsLocalHost(string host)
    {
        ArgumentNullException.ThrowIfNull(host);
        string name = host.Trim().TrimEnd('.');
        if (name.Length == 0 || name == ".") return true;
        if (name.Equals("localhost", StringComparison.OrdinalIgnoreCase) || name.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)) return true;
        string machine = Environment.MachineName;
        if (name.Equals(machine, StringComparison.OrdinalIgnoreCase) || name.StartsWith(machine + ".", StringComparison.OrdinalIgnoreCase)) return true;
        // An IPv6 literal in a UNC name is written with '-' for ':' and ends in .ipv6-literal.net.
        string literal = name.EndsWith(".ipv6-literal.net", StringComparison.OrdinalIgnoreCase) ? name[..^".ipv6-literal.net".Length].Replace('-', ':') : name;
        return System.Net.IPAddress.TryParse(literal, out var address)
               && (System.Net.IPAddress.IsLoopback(address) || address.Equals(System.Net.IPAddress.Any) || address.Equals(System.Net.IPAddress.IPv6Any));
    }

    /// <summary>
    /// Directories of the operating system that stay closed to a Lua plugin even inside a granted scope (security review
    /// r8 F1): a plugin runs with the agent's rights (root / SYSTEM), so a write there is code execution on the host and a
    /// read there reaches other processes' secrets (<c>/proc/&lt;pid&gt;/environ</c>, <c>/etc/shadow</c>). The agent's own
    /// directories are closed separately (<see cref="LuaPluginServices.ProtectedDirectories"/>), without exception.
    /// <para>
    /// The rule (security review r10 [E] A2): a directory is listed when the system or a privileged service runs, loads or
    /// reads as configuration what lies in it without an execute bit being needed (crontabs, launchd plists, PHP pages,
    /// package scripts, DLLs found through <c>PATH</c>), or when it holds other users' or processes' secrets. Every
    /// Unix-like host gets one list, the union of the Linux, FreeBSD / TwinCAT/BSD and macOS directories: a directory that
    /// does not exist on one of them costs nothing to close, and an unrecognised Unix is not left with a shorter list. On
    /// macOS the comparison ignores case (APFS and HFS+ are case-insensitive by default, so <c>/LIBRARY</c> is
    /// <c>/Library</c>). A path inside a listed directory is still open when the agent's policy names a directory inside
    /// it (<see cref="PolicyNamesInside"/>).
    /// </para>
    /// </summary>
    public static IReadOnlyList<string> SystemDirectories => LazySystemDirectories.Value;

    // Built on first use: a static initialiser here would run before UnixSystemDirectories (declared below) is set.
    private static readonly Lazy<IReadOnlyList<string>> LazySystemDirectories = new(BuildSystemDirectories);

    /// <summary>The operating system family the system-directory rule is decided for (injected by tests).</summary>
    public enum HostOs { Linux, FreeBsd, MacOs, Windows }

    /// <summary>The family of the running host; any Unix that is neither FreeBSD nor macOS counts as Linux (same list).</summary>
    public static HostOs CurrentHostOs =>
        OperatingSystem.IsWindows() ? HostOs.Windows : OperatingSystem.IsMacOS() ? HostOs.MacOs : OperatingSystem.IsFreeBSD() ? HostOs.FreeBsd : HostOs.Linux;

    /// <summary>Directories of a Unix-like host (Linux, FreeBSD / TwinCAT/BSD, macOS; see <see cref="SystemDirectories"/> for the rule).</summary>
    public static IReadOnlyList<string> UnixSystemDirectories { get; } = new[]
    {
        // Linux and every Unix
        "/etc", "/proc", "/sys", "/dev", "/boot", "/efi", "/root", "/home", "/usr", "/bin", "/sbin", "/lib", "/lib32", "/lib64",
        "/libx32", "/run", "/opt", "/srv", "/snap",
        "/var/run", "/var/spool", "/var/lib", "/var/log", "/var/cache", "/var/mail", "/var/www", "/var/backups", "/var/opt",
        // FreeBSD / TwinCAT/BSD (/usr/local/etc, the TwinCAT configuration, is under /usr)
        "/var/cron", "/var/at", "/var/db", "/var/audit", "/var/yp", "/rescue", "/libexec", "/compat",
        // macOS: /etc, /var and /tmp are links into /private (refused as links anyway; /private is the real path)
        "/private", "/Library", "/System", "/Applications", "/Users", "/Volumes", "/Network", "/cores", "/var/root"
    };

    /// <summary>
    /// The system directories of <paramref name="os"/>. Windows: the Windows directory, both Program Files, all of
    /// ProgramData (Microsoft, Beckhoff and every vendor's configuration: OPC, Siemens, Rockwell), the system drive's
    /// Users, TwinCAT, inetpub, PerfLogs, System Volume Information, $Recycle.Bin, Recovery and Boot, and every absolute
    /// directory on <paramref name="pathVariable"/> that is not a volume root (a DLL or EXE planted there is loaded by
    /// SYSTEM services). <paramref name="folder"/> resolves a special folder (as
    /// <see cref="Environment.GetFolderPath(Environment.SpecialFolder)"/>, already a full path). Pure: unit-tested on
    /// every OS.
    /// </summary>
    public static IReadOnlyList<string> SystemDirectoriesFor(HostOs os, Func<Environment.SpecialFolder, string>? folder = null, string? pathVariable = null)
    {
        if (os != HostOs.Windows) return UnixSystemDirectories;
        ArgumentNullException.ThrowIfNull(folder);
        string windows = folder(Environment.SpecialFolder.Windows);
        string systemDrive = windows.Length >= 3 && windows[1] == ':' ? $"{windows[0]}:\\" : @"C:\";
        var list = new List<string>
        {
            windows,
            folder(Environment.SpecialFolder.ProgramFiles),
            folder(Environment.SpecialFolder.ProgramFilesX86),
            folder(Environment.SpecialFolder.CommonApplicationData),
            systemDrive + "Users",
            systemDrive + "TwinCAT",
            systemDrive + "inetpub",
            systemDrive + "PerfLogs",
            systemDrive + "System Volume Information",
            systemDrive + "$Recycle.Bin",
            systemDrive + "Recovery",
            systemDrive + "Boot"
        };
        foreach (string entry in (pathVariable ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string directory = entry.Trim('"').Replace('/', '\\').TrimEnd('\\');
            // Only absolute local or UNC directories; a volume root (C:\) on PATH would close the whole drive, and an
            // unexpanded %VAR% is not a path.
            bool absolute = (directory.Length > 2 && directory[1] == ':' && directory[2] == '\\') || directory.StartsWith(@"\\", StringComparison.Ordinal);
            if (absolute && !directory.Contains('%', StringComparison.Ordinal) && !directory.Split('\\').Contains("..")) list.Add(directory);
        }
        return list.Where(d => !string.IsNullOrWhiteSpace(d))
            .Select(d => d.Length > 3 ? d.TrimEnd('\\') : d)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static IReadOnlyList<string> BuildSystemDirectories()
    {
        if (!OperatingSystem.IsWindows()) return SystemDirectoriesFor(CurrentHostOs);
        string path = Environment.ExpandEnvironmentVariables(Environment.GetEnvironmentVariable("PATH") ?? string.Empty);
        return SystemDirectoriesFor(HostOs.Windows, f => Environment.GetFolderPath(f), path)
            .Select(d => Path.TrimEndingDirectorySeparator(Path.GetFullPath(d)))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    /// <summary>The system directory (<see cref="SystemDirectories"/>) <paramref name="full"/> lies in, or null.</summary>
    public static string? SystemDirectoryOf(string full) => SystemDirectoryOf(full, SystemDirectories, CurrentHostOs);

    /// <summary>The directory of <paramref name="directories"/> that <paramref name="full"/> lies in, compared as <paramref name="os"/> names files, or null.</summary>
    public static string? SystemDirectoryOf(string full, IReadOnlyList<string> directories, HostOs os)
    {
        ArgumentNullException.ThrowIfNull(full);
        ArgumentNullException.ThrowIfNull(directories);
        char separator = os == HostOs.Windows ? '\\' : '/';
        var comparison = os is HostOs.Windows or HostOs.MacOs ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        return directories.FirstOrDefault(d => IsWithin(full, d, separator, comparison));
    }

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
            // Strictly inside: fs.write:/etc names the system directory itself, not a directory inside it (r9 N7).
            if (IsWithin(granted, system) && !IsWithin(system, granted) && IsWithin(full, granted)) return true;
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
        return IsWithin(path, root, Path.DirectorySeparatorChar, comparison);
    }

    /// <summary>
    /// <see cref="IsWithin(string, string)"/> for a directory that stays closed (the agent's own or a system directory):
    /// on macOS too the case is ignored, since its default file systems are case-insensitive (<c>/LIBRARY</c> is
    /// <c>/Library</c>). Grants keep the exact comparison, so a scope never widens to a differently cased directory.
    /// </summary>
    private static bool IsWithinClosed(string path, string root) =>
        IsWithin(path, root, Path.DirectorySeparatorChar, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    private static bool IsWithin(string path, string root, char separator, StringComparison comparison)
    {
        // As Path.TrimEndingDirectorySeparator, which keeps a root ("/", "C:\\") as it is.
        string trimmed = root.TrimEnd(separator);
        if (trimmed.Length == 0 || (separator == '\\' && trimmed.Length == 2 && trimmed[1] == ':')) trimmed = root;
        return path.Equals(trimmed, comparison) || path.StartsWith(trimmed + separator, comparison);
    }
}
