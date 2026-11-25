namespace Heimdall.Agent.Daemon.Lifecycle;

using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Threading;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Hosting.WindowsServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

/// <summary>
/// Remembers what told the process to stop: a POSIX signal (SIGTERM, SIGINT, SIGQUIT, SIGHUP - on
/// Windows consoles .NET maps CTRL_SHUTDOWN/LOGOFF to SIGTERM, CTRL_C to SIGINT, CTRL_BREAK to
/// SIGQUIT and CTRL_CLOSE to SIGHUP) or a Windows service control (STOP vs SHUTDOWN, which is what
/// separates "operator stopped the service" from "the OS is going down"). The handlers only record;
/// stopping the host stays with the host lifetime.
/// </summary>
public sealed class ShutdownSignalMonitor : IDisposable
{
    private readonly PosixSignalRegistration?[] _registrations;
    private string? _lastSignal;

    public ShutdownSignalMonitor(bool registerPosixSignals = true)
    {
        _registrations = registerPosixSignals
            ? new[]
            {
                TryRegister(PosixSignal.SIGTERM, LifecycleContract.Signal.SigTerm),
                TryRegister(PosixSignal.SIGINT, LifecycleContract.Signal.SigInt),
                TryRegister(PosixSignal.SIGQUIT, LifecycleContract.Signal.SigQuit),
                TryRegister(PosixSignal.SIGHUP, LifecycleContract.Signal.SigHup)
            }
            : Array.Empty<PosixSignalRegistration?>();
    }

    /// <summary>The most recent stop trigger, or null when the host stopped by itself.</summary>
    public string? LastSignal => Volatile.Read(ref _lastSignal);

    public void Record(string signal) => Volatile.Write(ref _lastSignal, signal);

    private PosixSignalRegistration? TryRegister(PosixSignal signal, string name)
    {
        try
        {
            // Cancel is left untouched: the host lifetime's own handler still performs the stop.
            return PosixSignalRegistration.Create(signal, _ => Record(name));
        }
        catch (PlatformNotSupportedException)
        {
            return null; // signal not supported on this platform
        }
    }

    public void Dispose()
    {
        foreach (var registration in _registrations) registration?.Dispose();
    }
}

/// <summary>
/// The Windows service lifetime, extended to record whether the service control manager sent
/// SERVICE_CONTROL_STOP (operator / installer stopped the service) or SERVICE_CONTROL_SHUTDOWN
/// (the OS is shutting down or restarting), and to hand a supervised restart to the SCM.
/// Registered in <c>Program.cs</c> when running as a service.
/// </summary>
/// <remarks>
/// <see cref="ServiceBase.OnStop"/> runs for an SCM stop and also when the host stopped by itself (the
/// lifetime then calls <c>ServiceBase.Stop</c>); <c>ServiceBase</c> reports SERVICE_STOPPED with
/// <see cref="ServiceBase.ExitCode"/> right after it, before the process exits, so the SCM never sees
/// <c>Environment.ExitCode</c>. A supervised restart therefore sets the service exit code here: a non-zero
/// Win32 exit code is a failure for the recovery actions (<c>sc failureflag ... 1</c>), which start the
/// service again.
/// </remarks>
[SupportedOSPlatform("windows")]
public sealed class AgentWindowsServiceLifetime : WindowsServiceLifetime
{
    private readonly ShutdownSignalMonitor _signals;
    private readonly IHostApplicationLifetime _applicationLifetime;
    private readonly Heimdall.Agent.Daemon.Infrastructure.Supervisor.IDaemonSupervisor? _supervisor;

    public AgentWindowsServiceLifetime(
        IHostEnvironment environment,
        IHostApplicationLifetime applicationLifetime,
        ILoggerFactory loggerFactory,
        IOptions<HostOptions> optionsAccessor,
        IOptions<WindowsServiceLifetimeOptions> windowsServiceOptionsAccessor,
        ShutdownSignalMonitor signals,
        Heimdall.Agent.Daemon.Infrastructure.Supervisor.IDaemonSupervisor? supervisor = null)
        : base(environment, applicationLifetime, loggerFactory, optionsAccessor, windowsServiceOptionsAccessor)
    {
        _signals = signals;
        _applicationLifetime = applicationLifetime;
        _supervisor = supervisor;
        CanShutdown = true;
    }

    protected override void OnStop()
    {
        // Already stopping: the host stopped by itself (supervised restart, fault) and the lifetime is
        // now completing the service stop; the SCM did not ask for it.
        bool requestedByScm = !_applicationLifetime.ApplicationStopping.IsCancellationRequested;
        if (requestedByScm) _signals.Record(LifecycleContract.Signal.ServiceControlStop);

        base.OnStop(); // waits for the host to stop; ServiceBase reports SERVICE_STOPPED after this returns

        ExitCode = ServiceStopExitCode.Resolve(requestedByScm, _supervisor?.RestartRequested == true, ExitCode);
    }

    protected override void OnShutdown()
    {
        _signals.Record(LifecycleContract.Signal.ServiceControlShutdown);
        base.OnShutdown();
    }
}

/// <summary>The service exit code a Windows service agent reports with SERVICE_STOPPED.</summary>
public static class ServiceStopExitCode
{
    /// <summary>
    /// <see cref="Heimdall.Agent.Daemon.Infrastructure.Supervisor.DaemonSupervisorService.SupervisedRestartExitCode"/>
    /// when the agent stopped itself for a supervised restart (so the SCM recovery actions start it again),
    /// otherwise <paramref name="current"/>. An operator's stop is never turned into a failure.
    /// </summary>
    public static int Resolve(bool requestedByScm, bool restartRequested, int current) =>
        !requestedByScm && restartRequested
            ? Heimdall.Agent.Daemon.Infrastructure.Supervisor.DaemonSupervisorService.SupervisedRestartExitCode
            : current;
}
