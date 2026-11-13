using System.Runtime.CompilerServices;
using App.Agent.Daemon.Infrastructure.Supervisor;
using App.Agent.Daemon.Lifecycle;
using Xunit;

namespace App.Backend.Tests;

/// <summary>
/// The agent as a Windows service: what the process does after the host stopped and the exit code the
/// service control manager sees. Found on the Windows 10 LTSC test VM (docs/WINDOWS_AGENT_TESTING.md §9).
/// </summary>
public class AgentWindowsServiceTests
{
    private static string RepoRoot([CallerFilePath] string path = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(path)!);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "src", "agent"))) dir = dir.Parent;
        return dir!.FullName;
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray()));

    [Fact]
    public void Program_DoesNotTouchTheServiceProviderAfterRun()
    {
        // app.Run() disposes the host: resolving a service afterwards threw ObjectDisposedException on every
        // stop (crash record, Application log 1000/1026) and the supervised-restart exit code was never set.
        var program = Read("src", "agent", "App.Agent.Daemon", "Program.cs");
        int run = program.IndexOf("app.Run();", StringComparison.Ordinal);
        Assert.True(run > 0, "Program.cs no longer calls app.Run()");

        string afterRun = program[run..];
        int localFunctions = afterRun.IndexOf("static void ", StringComparison.Ordinal);
        string topLevelAfterRun = localFunctions > 0 ? afterRun[..localFunctions] : afterRun;
        Assert.DoesNotContain("app.Services", topLevelAfterRun);
        Assert.Contains("supervisor.RestartRequested", topLevelAfterRun);

        string beforeRun = program[..run];
        Assert.Contains("var supervisor = app.Services.GetRequiredService<App.Agent.Daemon.Infrastructure.Supervisor.DaemonSupervisorService>()", beforeRun);
    }

    [Fact]
    public void ServiceLifetime_SetsTheExitCodeBeforeServiceBaseReportsStopped()
    {
        // ServiceBase reports SERVICE_STOPPED with its ExitCode as soon as OnStop returns, before the process
        // exits, so Environment.ExitCode never reaches the SCM.
        var source = Read("src", "agent", "App.Agent.Daemon", "Lifecycle", "ShutdownSignals.cs");
        int onStop = source.IndexOf("protected override void OnStop()", StringComparison.Ordinal);
        int onShutdown = source.IndexOf("protected override void OnShutdown()", StringComparison.Ordinal);
        Assert.True(onStop > 0 && onShutdown > onStop);
        string body = source[onStop..onShutdown];
        Assert.Contains("ExitCode = ServiceStopExitCode.Resolve(", body);
        Assert.Contains("_supervisor?.RestartRequested", body);
        Assert.Contains("ApplicationStopping.IsCancellationRequested", body);
    }

    [Theory]
    [InlineData(false, true, 75)]  // the agent stopped itself for a supervised restart: a failure for the SCM recovery
    [InlineData(false, false, 0)]  // stopped by itself for another reason
    [InlineData(true, false, 0)]   // operator / installer stopped the service
    [InlineData(true, true, 0)]    // an operator's stop is never turned into a failure
    public void ServiceExitCode_IsTheSupervisedRestartCode_OnlyForTheAgentsOwnRestart(bool requestedByScm, bool restartRequested, int expected)
    {
        Assert.Equal(expected, ServiceStopExitCode.Resolve(requestedByScm, restartRequested, current: 0));
        Assert.Equal(75, DaemonSupervisorService.SupervisedRestartExitCode);
    }
}
