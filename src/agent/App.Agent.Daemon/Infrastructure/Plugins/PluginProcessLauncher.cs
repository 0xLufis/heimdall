namespace App.Agent.Daemon.Infrastructure.Plugins;

using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

/// <summary>A started child process of a plugin (abstracted so supervision is testable without real processes).</summary>
public interface IPluginProcess : IDisposable
{
    int Id { get; }
    bool HasExited { get; }
    /// <summary>Exit code once exited, otherwise null.</summary>
    int? ExitCode { get; }
    Task WaitForExitAsync(CancellationToken cancellationToken);
    /// <summary>Kills the process and its children; no-op once exited.</summary>
    void Kill();
}

/// <summary>Starts plugin processes (service plugins, the kiosk browser).</summary>
public interface IPluginProcessLauncher
{
    /// <summary>
    /// Starts <paramref name="startInfo"/>. Redirected output is drained continuously and passed to
    /// <paramref name="outputLogger"/> (at Debug), so a chatty child can never block on a full pipe.
    /// </summary>
    IPluginProcess Start(ProcessStartInfo startInfo, ILogger? outputLogger = null);

    /// <summary>
    /// Windows, agent running as LocalSystem: starts <paramref name="startInfo"/> as the LocalService account
    /// (<see cref="WindowsServiceAccountProcess"/>). Output is not redirected.
    /// </summary>
    IPluginProcess StartAsLocalService(ProcessStartInfo startInfo) =>
        throw new PlatformNotSupportedException("Starting a process as LocalService is only possible on Windows.");
}

public sealed class SystemPluginProcessLauncher : IPluginProcessLauncher
{
    public IPluginProcess StartAsLocalService(ProcessStartInfo startInfo) =>
        OperatingSystem.IsWindows()
            ? WindowsServiceAccountProcess.Start(startInfo)
            : throw new PlatformNotSupportedException("Starting a process as LocalService is only possible on Windows.");

    public IPluginProcess Start(ProcessStartInfo startInfo, ILogger? outputLogger = null)
    {
        var process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
        if (startInfo.RedirectStandardOutput)
            process.OutputDataReceived += (_, e) => { if (e.Data != null) outputLogger?.LogDebug("[stdout] {Line}", Truncate(e.Data)); };
        if (startInfo.RedirectStandardError)
            process.ErrorDataReceived += (_, e) => { if (e.Data != null) outputLogger?.LogDebug("[stderr] {Line}", Truncate(e.Data)); };
        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException($"Process '{startInfo.FileName}' did not start.");
        }
        if (startInfo.RedirectStandardOutput) process.BeginOutputReadLine();
        if (startInfo.RedirectStandardError) process.BeginErrorReadLine();
        return new SystemPluginProcess(process);
    }

    private static string Truncate(string line) => line.Length <= 2000 ? line : line[..2000] + "...";

    private sealed class SystemPluginProcess : IPluginProcess
    {
        private readonly Process _process;

        public SystemPluginProcess(Process process) => _process = process;

        public int Id => _process.Id;

        public bool HasExited
        {
            get
            {
                try { return _process.HasExited; }
                catch (InvalidOperationException) { return true; }
            }
        }

        public int? ExitCode => HasExited ? SafeExitCode() : null;

        private int? SafeExitCode()
        {
            try { return _process.ExitCode; }
            catch (InvalidOperationException) { return null; }
        }

        public Task WaitForExitAsync(CancellationToken cancellationToken) => _process.WaitForExitAsync(cancellationToken);

        public void Kill()
        {
            try
            {
                if (!_process.HasExited) _process.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException) { /* already exited */ }
            catch (Win32Exception) { /* access denied / exiting */ }
        }

        public void Dispose() => _process.Dispose();
    }
}
