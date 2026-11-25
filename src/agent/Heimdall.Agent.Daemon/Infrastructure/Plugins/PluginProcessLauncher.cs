namespace Heimdall.Agent.Daemon.Infrastructure.Plugins;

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

/// <summary>
/// Ends a plugin process and its descendants and never throws (review plugins-21): <see cref="Process.Kill(bool)"/>
/// reports a descendant it could not end (a root grandchild of a non-root agent, a protected process on Windows) as an
/// <see cref="AggregateException"/>, which on the execution timeout's timer thread ended the agent. When the tree cannot
/// be ended, the root process is killed at least; every failure goes to <c>onFailure</c>.
/// </summary>
public static class PluginProcessKill
{
    public static void Kill(Process process, Action<Exception>? onFailure = null) =>
        Kill(() => process.HasExited, () => process.Kill(entireProcessTree: true), () => process.Kill(), onFailure);

    public static void Kill(Func<bool> hasExited, Action killTree, Action killRoot, Action<Exception>? onFailure = null)
    {
        try
        {
            if (!hasExited()) killTree();
        }
        catch (InvalidOperationException)
        {
            // Exited meanwhile (or never started): nothing to end.
        }
        catch (Exception treeFailure)
        {
            onFailure?.Invoke(treeFailure);
            try
            {
                if (!hasExited()) killRoot();
            }
            catch (Exception rootFailure)
            {
                onFailure?.Invoke(rootFailure);
            }
        }
    }

    /// <summary>
    /// <see cref="Kill(Func{bool}, Action, Action, Action{Exception}?)"/> for a process the agent holds by handle and knows by
    /// id (the kiosk's LocalService browser, <see cref="WindowsServiceAccountProcess"/>): <paramref name="killTreeById"/> ends
    /// the tree (an id that no longer names a process, <see cref="ArgumentException"/>, is nothing to end), and when that
    /// fails in any way (an <see cref="AggregateException"/> for a descendant it could not end, access denied)
    /// <paramref name="killRoot"/> ends the process itself, throwing when it cannot. Never throws.
    /// </summary>
    public static void KillById(int id, Func<bool> hasExited, Action<int> killTreeById, Action killRoot, Action<Exception>? onFailure = null) =>
        Kill(hasExited, () =>
        {
            try
            {
                killTreeById(id);
            }
            catch (ArgumentException)
            {
                // No process has this id any more: it is gone.
            }
        }, killRoot, onFailure);
}

public sealed class SystemPluginProcessLauncher : IPluginProcessLauncher
{
    private readonly ILogger? _logger;

    /// <param name="logger">Where a kill that could not end a whole process tree is reported (it falls back to the root).</param>
    public SystemPluginProcessLauncher(ILogger? logger = null) => _logger = logger;

    private void KillFailed(Exception ex) => _logger?.LogWarning(ex, "Could not end a plugin process tree completely; its root process was killed instead.");

    public IPluginProcess StartAsLocalService(ProcessStartInfo startInfo) =>
        OperatingSystem.IsWindows()
            ? WindowsServiceAccountProcess.Start(startInfo, KillFailed)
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
        return new SystemPluginProcess(process, KillFailed);
    }

    private static string Truncate(string line) => line.Length <= 2000 ? line : Heimdall.Contracts.Sanitization.StringSanitizer.Truncate(line, 2000) + "...";

    private sealed class SystemPluginProcess : IPluginProcess
    {
        private readonly Process _process;
        private readonly Action<Exception> _onKillFailure;

        public SystemPluginProcess(Process process, Action<Exception> onKillFailure)
        {
            _process = process;
            _onKillFailure = onKillFailure;
        }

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

        public void Kill() => PluginProcessKill.Kill(_process, _onKillFailure);

        public void Dispose() => _process.Dispose();
    }
}
