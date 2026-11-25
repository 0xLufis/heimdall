namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;

using System;
using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using Microsoft.Win32.SafeHandles;

/// <summary>Who listens on the loopback DevTools port of a window the agent did not start (delegated mode).</summary>
public interface IDevToolsListenerProbe
{
    /// <summary>
    /// Null when the process listening on <c>127.0.0.1:<paramref name="port"/></c> is Edge or Chrome from Program Files
    /// running in an interactive session, i.e. the window the tray runner opened; otherwise why the terminal token
    /// must not be sent there.
    /// </summary>
    string? CheckTrayBrowser(int port);
}

/// <summary>
/// Windows: the owner of the listening socket (GetExtendedTcpTable), its image and its session (review plugins-10:
/// anything that answered on the fixed port was taken for the tray's browser and sent the token). Elsewhere there is
/// no tray, and an agent without root cannot see other users' sockets, so the answer is always no.
/// </summary>
public sealed class DevToolsListenerProbe : IDevToolsListenerProbe
{
    private readonly Func<string, string?> _getEnvironmentVariable;

    public DevToolsListenerProbe(Func<string, string?>? getEnvironmentVariable = null)
    {
        _getEnvironmentVariable = getEnvironmentVariable ?? Environment.GetEnvironmentVariable;
    }

    public string? CheckTrayBrowser(int port) => OperatingSystem.IsWindows()
        ? CheckOnWindows(port)
        : "only a Windows agent can tell which process listens on the DevTools port (the tray hand-off is Windows-only)";

    [SupportedOSPlatform("windows")]
    private string? CheckOnWindows(int port)
    {
        byte[]? table = ReadIpv4ListenerTable();
        if (table == null) return "the TCP listener table could not be read";
        if (FindLoopbackListener(table, port) is not { } pid) return $"nothing listens on 127.0.0.1:{port}";
        string? image = ImagePathOf(pid);
        if (image == null || !BrowserLocator.IsProgramFilesBrowser(image, _getEnvironmentVariable))
            return $"DevTools port {port} belongs to process {pid} ({image ?? "image unknown"}), not to Edge or Chrome from Program Files";
        if (!NativeMethods.ProcessIdToSessionId((uint)pid, out uint session) || session == 0)
            return $"DevTools port {port} belongs to a browser outside the interactive sessions (process {pid})";
        return null;
    }

    /// <summary>
    /// The owning process of the IPv4 listener that a connection to <c>127.0.0.1:<paramref name="port"/></c> reaches, from
    /// a MIB_TCPTABLE_OWNER_PID (GetExtendedTcpTable, TCP_TABLE_OWNER_PID_LISTENER): a socket bound to 127.0.0.1 takes
    /// precedence over one bound to 0.0.0.0. Null when there is none.
    /// </summary>
    public static int? FindLoopbackListener(ReadOnlySpan<byte> table, int port)
    {
        if (table.Length < 4) return null;
        uint count = BinaryPrimitives.ReadUInt32LittleEndian(table);
        int? wildcard = null;
        for (long i = 0; i < count; i++)
        {
            long offset = 4 + i * RowSize;
            if (offset + RowSize > table.Length) break;
            var row = table.Slice((int)offset, RowSize);
            // MIB_TCPROW_OWNER_PID: dwState, dwLocalAddr, dwLocalPort, dwRemoteAddr, dwRemotePort, dwOwningPid.
            // Address and port are in network byte order; the port is in the first two bytes of its DWORD.
            if (BinaryPrimitives.ReadUInt32LittleEndian(row) != MibTcpStateListen) continue;
            if (((row[8] << 8) | row[9]) != port) continue;
            int pid = unchecked((int)BinaryPrimitives.ReadUInt32LittleEndian(row[20..]));
            var address = row.Slice(4, 4);
            if (address[0] == 127 && address[1] == 0 && address[2] == 0 && address[3] == 1) return pid;
            if (address[0] == 0 && address[1] == 0 && address[2] == 0 && address[3] == 0) wildcard = pid;
        }
        return wildcard;
    }

    private const int RowSize = 24;
    private const uint MibTcpStateListen = 2;
    private const int AfInet = 2;
    private const int TcpTableOwnerPidListener = 3;
    private const uint NoError = 0;
    private const uint ErrorInsufficientBuffer = 122;
    private const uint ProcessQueryLimitedInformation = 0x1000;

    [SupportedOSPlatform("windows")]
    private static byte[]? ReadIpv4ListenerTable()
    {
        int size = 0;
        uint result = NativeMethods.GetExtendedTcpTable(IntPtr.Zero, ref size, false, AfInet, TcpTableOwnerPidListener, 0);
        // The table can grow between the size query and the read: retry a few times with the new size.
        for (int attempt = 0; attempt < 4 && result == ErrorInsufficientBuffer; attempt++)
        {
            IntPtr buffer = Marshal.AllocHGlobal(size);
            try
            {
                result = NativeMethods.GetExtendedTcpTable(buffer, ref size, false, AfInet, TcpTableOwnerPidListener, 0);
                if (result == NoError)
                {
                    var table = new byte[size];
                    Marshal.Copy(buffer, table, 0, size);
                    return table;
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static string? ImagePathOf(int pid)
    {
        using var process = NativeMethods.OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process.IsInvalid) return null;
        var buffer = new StringBuilder(1024);
        int size = buffer.Capacity;
        return NativeMethods.QueryFullProcessImageNameW(process, 0, buffer, ref size) ? buffer.ToString(0, size) : null;
    }

    private static class NativeMethods
    {
        [DllImport("iphlpapi.dll", SetLastError = true)]
        public static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int addressFamily, int tableClass, uint reserved);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern SafeProcessHandle OpenProcess(uint access, bool inheritHandle, int processId);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder exeName, ref int size);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ProcessIdToSessionId(uint processId, out uint sessionId);
    }
}
