namespace App.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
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
        if (!App.Contracts.Sanitization.PathSanitizer.IsWithinRoot(directory, root))
            throw new InvalidOperationException($"LocalService rights are granted only inside '{root}', not on '{directory}'.");
        var info = new DirectoryInfo(directory);
        var security = info.GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(LocalServiceSid, FileSystemRights.Modify,
            InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
        info.SetAccessControl(security);
    }

    public static IPluginProcess Start(ProcessStartInfo startInfo)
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
                return new HandleProcess(new SafeProcessHandle(info.hProcess, ownsHandle: true), (int)info.dwProcessId);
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

    /// <summary>LocalService's own environment, with the start info's variables layered on top (removals honoured).</summary>
    private static string BuildEnvironmentBlock(SafeAccessTokenHandle token, IDictionary<string, string?> overrides)
    {
        var variables = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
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
                    if (eq > 0) variables[entry[..eq]] = entry[(eq + 1)..];
                    offset += (entry.Length + 1) * 2;
                }
            }
            finally
            {
                NativeMethods.DestroyEnvironmentBlock(userBlock);
            }
        }
        // The start info's environment starts as a copy of the agent's (SYSTEM) environment; keep the account's own
        // profile variables (USERPROFILE, APPDATA, TEMP, ...) and only drop what the start info removed.
        var agentEnvironment = Environment.GetEnvironmentVariables();
        foreach (System.Collections.DictionaryEntry pair in agentEnvironment)
        {
            string name = (string)pair.Key;
            if (!overrides.ContainsKey(name)) variables.Remove(name);
        }
        var text = new StringBuilder();
        foreach (var (name, value) in variables) text.Append(name).Append('=').Append(value).Append('\0');
        text.Append('\0');
        return text.ToString();
    }

    private sealed class HandleProcess : IPluginProcess
    {
        private readonly SafeProcessHandle _handle;

        public HandleProcess(SafeProcessHandle handle, int id)
        {
            _handle = handle;
            Id = id;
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

        public void Kill()
        {
            if (HasExited) return;
            try
            {
                using var process = Process.GetProcessById(Id);
                process.Kill(entireProcessTree: true);
            }
            catch (ArgumentException) { /* already gone */ }
            catch (InvalidOperationException) { /* exited meanwhile */ }
            catch (Win32Exception)
            {
                NativeMethods.TerminateProcess(_handle, 1);
            }
        }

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
