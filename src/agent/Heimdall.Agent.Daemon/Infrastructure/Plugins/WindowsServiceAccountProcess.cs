namespace Heimdall.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

/// <summary>
/// Starts a process as the built-in LocalService account from an agent running as LocalSystem.
///
/// Why: Chromium-family browsers (verified with Edge 157 on Windows 10 LTSC, 2026-11-14) refuse to start as
/// LocalSystem: <c>msedge.exe --headless=new</c> exits with code 1002 before opening DevTools, with or without
/// <c>--no-sandbox</c>. The same command runs as LocalService / NetworkService in session 0. LocalService also keeps
/// the browser away from the SYSTEM token. LocalSystem may log LocalService on without a password
/// (<c>LogonUser("LocalService", "NT AUTHORITY", null, LOGON32_LOGON_SERVICE)</c>) and holds the privileges
/// <c>CreateProcessAsUser</c> needs (SeAssignPrimaryTokenPrivilege, SeIncreaseQuotaPrivilege).
///
/// Output is not redirected (the browser logs nothing the agent needs); supervision uses the process handle.
/// </summary>
[SupportedOSPlatform("windows")]
public static class WindowsServiceAccountProcess
{
    /// <summary>Well-known SID of NT AUTHORITY\LOCAL SERVICE.</summary>
    public static readonly SecurityIdentifier LocalServiceSid = new(WellKnownSidType.LocalServiceSid, null);

    /// <summary>
    /// Gives LocalService modify rights on <paramref name="directory"/> (inherited), e.g. the browser profile, but only
    /// inside <paramref name="root"/> (the plugin's data directory): the agent, running as LocalSystem, never opens up
    /// a directory elsewhere (review plugins-05). The grant stays on the directory.
    /// </summary>
    public static void GrantLocalServiceModify(string directory, string root)
    {
        if (!Heimdall.Contracts.Sanitization.PathSanitizer.IsWithinRoot(directory, root))
            throw new InvalidOperationException($"LocalService rights are granted only inside '{root}', not on '{directory}'.");
        var info = new DirectoryInfo(directory);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(LocalServiceSid, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    /// <param name="startInfo">What to start.</param>
    /// <param name="onKillFailure">Where a kill that could not end the whole process tree is reported (it ends the process itself).</param>
    public static IPluginProcess Start(ProcessStartInfo startInfo, Action<Exception>? onKillFailure = null)
    {
        if (!NativeMethods.LogonUserW("LocalService", "NT AUTHORITY", null, LOGON32_LOGON_SERVICE, LOGON32_PROVIDER_DEFAULT, out var token))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "LogonUser(LocalService) failed (the agent must run as LocalSystem).");
        using (token)
        {
            IntPtr environment = Marshal.StringToHGlobalUni(BuildEnvironmentBlock(token, startInfo.Environment));
            try
            {
                var startup = new STARTUPINFOW { cb = Marshal.SizeOf<STARTUPINFOW>(), lpDesktop = null };
                var commandLine = new StringBuilder(BuildCommandLine(startInfo.FileName, startInfo.ArgumentList), 32768);
                uint flags = CREATE_UNICODE_ENVIRONMENT | CREATE_NO_WINDOW;
                string? workingDirectory = string.IsNullOrEmpty(startInfo.WorkingDirectory) ? null : startInfo.WorkingDirectory;
                if (!NativeMethods.CreateProcessAsUserW(token, startInfo.FileName, commandLine, IntPtr.Zero, IntPtr.Zero, false,
                        flags, environment, workingDirectory, ref startup, out var info))
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), $"CreateProcessAsUser({Path.GetFileName(startInfo.FileName)}) as LocalService failed.");
                }
                NativeMethods.CloseHandle(info.hThread);
                return new HandleProcess(new SafeProcessHandle(info.hProcess, ownsHandle: true), (int)info.dwProcessId, onKillFailure);
            }
            finally
            {
                Marshal.FreeHGlobal(environment);
            }
        }
    }

    /// <summary>Windows command-line quoting (CommandLineToArgvW rules), as <see cref="ProcessStartInfo.ArgumentList"/> does.</summary>
    public static string BuildCommandLine(string fileName, IEnumerable<string> arguments)
    {
        var sb = new StringBuilder();
        AppendQuoted(sb, fileName);
        foreach (var argument in arguments)
        {
            sb.Append(' ');
            AppendQuoted(sb, argument);
        }
        return sb.ToString();
    }

    private static void AppendQuoted(StringBuilder sb, string argument)
    {
        if (argument.Length > 0 && argument.IndexOfAny(new[] { ' ', '\t', '"' }) < 0)
        {
            sb.Append(argument);
            return;
        }
        sb.Append('"');
        int backslashes = 0;
        foreach (char c in argument)
        {
            if (c == '\\') { backslashes++; continue; }
            if (c == '"') sb.Append('\\', backslashes * 2 + 1);
            else sb.Append('\\', backslashes);
            backslashes = 0;
            sb.Append(c);
        }
        sb.Append('\\', backslashes * 2);
        sb.Append('"');
    }

    /// <summary>The environment block for <see cref="Start"/>: see <see cref="MergeEnvironment"/>.</summary>
    private static string BuildEnvironmentBlock(SafeAccessTokenHandle token, IDictionary<string, string?> startInfoEnvironment)
    {
        var account = new List<KeyValuePair<string, string>>();
        if (NativeMethods.CreateEnvironmentBlock(out var userBlock, token, false))
        {
            try
            {
                int offset = 0;
                while (true)
                {
                    string entry = Marshal.PtrToStringUni(IntPtr.Add(userBlock, offset)) ?? string.Empty;
                    if (entry.Length == 0) break;
                    int eq = entry.IndexOf('=', 1);
                    if (eq > 0) account.Add(new KeyValuePair<string, string>(entry[..eq], entry[(eq + 1)..]));
                    offset += (entry.Length + 1) * 2;
                }
            }
            finally
            {
                NativeMethods.DestroyEnvironmentBlock(userBlock);
            }
        }
        var text = new StringBuilder();
        foreach (var (name, value) in MergeEnvironment(account, Environment.GetEnvironmentVariables(), startInfoEnvironment))
            text.Append(name).Append('=').Append(value).Append('\0');
        text.Append('\0');
        return text.ToString();
    }

    /// <summary>
    /// The environment of a process started as LocalService: LocalService's own block (<paramref name="account"/>, with its
    /// profile variables USERPROFILE, APPDATA, TEMP ...), and on top of it the start info's changes. The start info
    /// begins as a copy of the agent's environment (<paramref name="agent"/>): a variable it removed is removed, one it
    /// added or changed is set, one it left as it was keeps the account's value. The agent's secrets
    /// (<see cref="PluginSandboxService.ScrubbedEnvironmentVariables"/>) are removed from the result whatever their
    /// source (review plugins-18): CreateEnvironmentBlock reads the machine variables afresh, so a secret set
    /// machine-wide after the agent started is in the account block although the agent's own environment lacks it.
    /// </summary>
    public static SortedDictionary<string, string> MergeEnvironment(IEnumerable<KeyValuePair<string, string>> account,
        System.Collections.IDictionary agent, IDictionary<string, string?> startInfo)
    {
        var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in account) variables[name] = value;

        var inherited = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (System.Collections.DictionaryEntry pair in agent) inherited[(string)pair.Key] = pair.Value as string;
        var given = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (name, value) in startInfo) given[name] = value;

        foreach (string name in inherited.Keys)
        {
            if (!given.ContainsKey(name)) variables.Remove(name);
        }
        foreach (var (name, value) in given)
        {
            if (value == null) variables.Remove(name);
            else if (!inherited.TryGetValue(name, out var before) || !string.Equals(before, value, StringComparison.Ordinal)) variables[name] = value;
        }
        // Agent and plugin secrets go whatever their source; a plugin secret the start info names (granted to this
        // plugin, PluginSandboxService.GrantSecrets) is set again, even when its value equals the agent's.
        foreach (string name in variables.Keys.Where(PluginSandboxService.IsScrubbed).ToList()) variables.Remove(name);
        foreach (var (name, value) in given)
        {
            if (value != null && name.StartsWith(LuaPluginSecretProvider.Prefix, StringComparison.OrdinalIgnoreCase)) variables[name] = value;
        }
        return variables;
    }

    private sealed class HandleProcess : IPluginProcess
    {
        private readonly SafeProcessHandle _handle;
        private readonly Action<Exception>? _onKillFailure;

        public HandleProcess(SafeProcessHandle handle, int id, Action<Exception>? onKillFailure)
        {
            _handle = handle;
            Id = id;
            _onKillFailure = onKillFailure;
        }

        public int Id { get; }

        public bool HasExited => NativeMethods.WaitForSingleObject(_handle, 0) == WAIT_OBJECT_0;

        public int? ExitCode => HasExited && NativeMethods.GetExitCodeProcess(_handle, out uint code) ? unchecked((int)code) : null;

        public async Task WaitForExitAsync(CancellationToken cancellationToken)
        {
            while (!HasExited)
            {
                await Task.Delay(250, cancellationToken).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// Ends the browser and its children, else at least the browser itself by its handle; never throws. A descendant
        /// the tree kill cannot end comes as an <see cref="AggregateException"/>, which escaped here (the gap review
        /// plugins-21 closed for the other plugin processes); every failure is reported.
        /// </summary>
        public void Kill() => PluginProcessKill.KillById(Id, () => HasExited,
            id =>
            {
                using var process = Process.GetProcessById(id);
                process.Kill(entireProcessTree: true);
            },
            () =>
            {
                if (!NativeMethods.TerminateProcess(_handle, 1))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "TerminateProcess of the LocalService process failed.");
            },
            _onKillFailure);

        public void Dispose() => _handle.Dispose();
    }

    private const int LOGON32_LOGON_SERVICE = 5;
    private const int LOGON32_PROVIDER_DEFAULT = 0;
    private const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
    private const uint CREATE_NO_WINDOW = 0x08000000;
    private const uint WAIT_OBJECT_0 = 0;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFOW
    {
        public int cb;
        public string? lpReserved;
        public string? lpDesktop;
        public string? lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess;
        public IntPtr hThread;
        public uint dwProcessId;
        public uint dwThreadId;
    }

    private static class NativeMethods
    {
        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool LogonUserW(string user, string domain, string? password, int logonType, int logonProvider, out SafeAccessTokenHandle token);

        [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        public static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string? applicationName, StringBuilder commandLine,
            IntPtr processAttributes, IntPtr threadAttributes, bool inheritHandles, uint creationFlags, IntPtr environment,
            string? currentDirectory, ref STARTUPINFOW startupInfo, out PROCESS_INFORMATION processInformation);

        [DllImport("userenv.dll", SetLastError = true)]
        public static extern bool CreateEnvironmentBlock(out IntPtr environment, SafeAccessTokenHandle token, bool inherit);

        [DllImport("userenv.dll", SetLastError = true)]
        public static extern bool DestroyEnvironmentBlock(IntPtr environment);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool CloseHandle(IntPtr handle);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool GetExitCodeProcess(SafeProcessHandle handle, out uint exitCode);

        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool TerminateProcess(SafeProcessHandle handle, uint exitCode);
    }
}
