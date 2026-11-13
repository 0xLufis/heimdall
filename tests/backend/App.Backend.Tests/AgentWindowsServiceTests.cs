using System.Runtime.CompilerServices;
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
}
