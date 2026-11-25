namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.Lua;

using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;

/// <summary>CPU, memory and disk readings of this host. Every value is null when it cannot be read: never a guess.</summary>
public sealed record SystemMetrics(
    double? CpuPercent,
    long? MemoryTotalBytes,
    long? MemoryAvailableBytes,
    string? DiskPath,
    long? DiskTotalBytes,
    long? DiskFreeBytes,
    double? UptimeSeconds,
    long? ProcessWorkingSetBytes);

/// <summary>Reads <see cref="SystemMetrics"/> (<c>system.metrics()</c>).</summary>
public interface ISystemMetricsProbe
{
    /// <summary>The current readings; <paramref name="diskPath"/> selects the volume reported.</summary>
    SystemMetrics Read(string diskPath);
}

/// <summary>
/// Reads the metrics from the operating system: Linux <c>/proc/stat</c> and <c>/proc/meminfo</c>, Windows
/// <c>GetSystemTimes</c> and <c>GlobalMemoryStatusEx</c>, the volume through <see cref="DriveInfo"/>. CPU load is the
/// share of busy time between two readings: the first reading has none (null), and readings closer together than
/// <see cref="MinCpuInterval"/> repeat the previous value. Other platforms report null for what they cannot read.
/// </summary>
public sealed class SystemMetricsProbe : ISystemMetricsProbe
{
    /// <summary>Shortest interval between two CPU readings; a closer one repeats the last value.</summary>
    public static readonly TimeSpan MinCpuInterval = TimeSpan.FromMilliseconds(250);

    private readonly object _cpuGate = new();
    private ulong _previousIdle;
    private ulong _previousTotal;
    private long _previousAt;
    private double? _lastCpu;

    public SystemMetrics Read(string diskPath)
    {
        var (total, available) = ReadMemory();
        var (root, diskTotal, diskFree) = ReadDisk(diskPath);
        long? workingSet = null;
        try
        {
            using var self = Process.GetCurrentProcess();
            workingSet = self.WorkingSet64;
        }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
        {
            // stays null
        }
        return new SystemMetrics(ReadCpu(), total, available, root, diskTotal, diskFree, Environment.TickCount64 / 1000.0, workingSet);
    }

    private double? ReadCpu()
    {
        lock (_cpuGate)
        {
            long now = Stopwatch.GetTimestamp();
            if (_previousAt != 0 && Stopwatch.GetElapsedTime(_previousAt, now) < MinCpuInterval) return _lastCpu;
            if (ReadCpuTimes() is not { } times) return null;
            var (idle, total) = times;
            double? usage = null;
            if (_previousTotal > 0 && total > _previousTotal && idle >= _previousIdle)
            {
                ulong totalDelta = total - _previousTotal;
                ulong idleDelta = idle - _previousIdle;
                if (idleDelta <= totalDelta) usage = Math.Round((double)(totalDelta - idleDelta) / totalDelta * 100.0, 1);
            }
            _previousIdle = idle;
            _previousTotal = total;
            _previousAt = now;
            _lastCpu = usage;
            return usage;
        }
    }

    /// <summary>Cumulative idle and total CPU time, or null.</summary>
    private static (ulong Idle, ulong Total)? ReadCpuTimes()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (!NativeMethods.GetSystemTimes(out var idle, out var kernel, out var user)) return null;
                // Kernel time includes the idle time.
                return (ToUInt64(idle), ToUInt64(kernel) + ToUInt64(user));
            }
            if (OperatingSystem.IsLinux())
            {
                var line = File.ReadLines("/proc/stat").FirstOrDefault(l => l.StartsWith("cpu ", StringComparison.Ordinal));
                if (line == null) return null;
                var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 5) return null;
                ulong total = 0;
                for (int i = 1; i < parts.Length; i++)
                    if (ulong.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out var v)) total += v;
                // idle + iowait
                ulong idleTime = ulong.Parse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture);
                if (parts.Length > 5 && ulong.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out var iowait)) idleTime += iowait;
                return (idleTime, total);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or FormatException or OverflowException)
        {
            return null;
        }
        return null;
    }

    private static (long? Total, long? Available) ReadMemory()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                var status = new NativeMethods.MemoryStatusEx { Length = (uint)Marshal.SizeOf<NativeMethods.MemoryStatusEx>() };
                return NativeMethods.GlobalMemoryStatusEx(ref status) ? ((long)status.TotalPhys, (long)status.AvailPhys) : (null, null);
            }
            if (OperatingSystem.IsLinux())
            {
                long? total = null, available = null;
                foreach (var line in File.ReadLines("/proc/meminfo"))
                {
                    if (line.StartsWith("MemTotal:", StringComparison.Ordinal)) total = Kilobytes(line);
                    else if (line.StartsWith("MemAvailable:", StringComparison.Ordinal)) available = Kilobytes(line);
                }
                return (total, available);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // unreadable: null
        }
        return (null, null);
    }

    private static long? Kilobytes(string line)
    {
        var parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var kb) ? kb * 1024 : null;
    }

    private static (string? Root, long? Total, long? Free) ReadDisk(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            // The volume holding the path: the drive whose root is the longest prefix of it.
            var drive = DriveInfo.GetDrives()
                .Where(d => d.IsReady && full.StartsWith(d.RootDirectory.FullName, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
                .OrderByDescending(d => d.RootDirectory.FullName.Length)
                .FirstOrDefault();
            return drive == null ? (null, null, null) : (drive.RootDirectory.FullName, drive.TotalSize, drive.AvailableFreeSpace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or System.Security.SecurityException)
        {
            return (null, null, null);
        }
    }

    private static ulong ToUInt64(System.Runtime.InteropServices.ComTypes.FILETIME time) => ((ulong)(uint)time.dwHighDateTime << 32) | (uint)time.dwLowDateTime;

    private static class NativeMethods
    {
        [StructLayout(LayoutKind.Sequential)]
        internal struct MemoryStatusEx
        {
            public uint Length;
            public uint MemoryLoad;
            public ulong TotalPhys;
            public ulong AvailPhys;
            public ulong TotalPageFile;
            public ulong AvailPageFile;
            public ulong TotalVirtual;
            public ulong AvailVirtual;
            public ulong AvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool GetSystemTimes(
            out System.Runtime.InteropServices.ComTypes.FILETIME idleTime,
            out System.Runtime.InteropServices.ComTypes.FILETIME kernelTime,
            out System.Runtime.InteropServices.ComTypes.FILETIME userTime);
    }
}
