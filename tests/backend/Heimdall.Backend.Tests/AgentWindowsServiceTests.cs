using System.Runtime.CompilerServices;
using Heimdall.Agent.Daemon.Infrastructure.Supervisor;
using Heimdall.Agent.Daemon.Lifecycle;
using Xunit;

namespace Heimdall.Backend.Tests;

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
        var program = Read("src", "agent", "Heimdall.Agent.Daemon", "Program.cs");
        int run = program.IndexOf("app.Run();", StringComparison.Ordinal);
        Assert.True(run > 0, "Program.cs no longer calls app.Run()");

        string afterRun = program[run..];
        int localFunctions = afterRun.IndexOf("static void ", StringComparison.Ordinal);
        string topLevelAfterRun = localFunctions > 0 ? afterRun[..localFunctions] : afterRun;
        Assert.DoesNotContain("app.Services", topLevelAfterRun);
        Assert.Contains("supervisor.RestartRequested", topLevelAfterRun);

        string beforeRun = program[..run];
        Assert.Contains("var supervisor = app.Services.GetRequiredService<Heimdall.Agent.Daemon.Infrastructure.Supervisor.DaemonSupervisorService>()", beforeRun);
    }

    [Fact]
    public void ServiceLifetime_SetsTheExitCodeBeforeServiceBaseReportsStopped()
    {
        // ServiceBase reports SERVICE_STOPPED with its ExitCode as soon as OnStop returns, before the process
        // exits, so Environment.ExitCode never reaches the SCM.
        var source = Read("src", "agent", "Heimdall.Agent.Daemon", "Lifecycle", "ShutdownSignals.cs");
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

    private static string ParamBlock(string script)
    {
        int start = script.IndexOf("param (", StringComparison.Ordinal);
        Assert.True(start >= 0, "no param() block");
        int depth = 0;
        for (int i = start + "param ".Length; i < script.Length; i++)
        {
            if (script[i] == '(') depth++;
            else if (script[i] == ')' && --depth == 0) return script[start..(i + 1)];
        }
        throw new InvalidOperationException("unbalanced param() block");
    }

    [Theory]
    [InlineData("packaging", "agent", "install-service.ps1")]
    [InlineData("deployment", "agent", "build-agent-msi.ps1")]
    public void WindowsScripts_DoNotUsePSScriptRootInParamDefaults(params string[] path)
    {
        // Windows PowerShell 5.1 leaves $PSScriptRoot empty there: install-service.ps1 failed with
        // "Binary not found at '\HeimdallAgent.exe'" unless -BinaryPath was given.
        var script = Read(path);
        Assert.DoesNotContain("$PSScriptRoot", ParamBlock(script));
        Assert.Contains("$ScriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }", script);
    }

    [Fact]
    public void InstallService_InstallsTheDefaultConfigWhereTheAgentReadsIt_WithoutOverwriting()
    {
        var script = Read("packaging", "agent", "install-service.ps1");
        Assert.Contains("$BinaryPath = Join-Path $ScriptDir \"HeimdallAgent.exe\"", script);
        // AgentPaths: agent.json lives in %ProgramData%\Heimdall on Windows, not in the install directory.
        Assert.Contains("$ConfigDir = Join-Path $env:ProgramData \"Heimdall\"", script);
        Assert.Contains("$TargetConfig = Join-Path $ConfigDir \"agent.json\"", script);
        Assert.DoesNotContain("Join-Path $InstallDir \"agent.json\"", script);
        Assert.Contains("if (Test-Path $TargetConfig)", script);
        // A reinstall / upgrade stops the running service before it replaces the binary (the file is in use).
        Assert.True(script.IndexOf("Stop-Service -Name $ServiceName", StringComparison.Ordinal) <
                    script.IndexOf("Copy-Item -Path $BinaryPath -Destination $TargetExe", StringComparison.Ordinal));
        Assert.Equal("agent.json", Heimdall.Agent.Daemon.Infrastructure.Persistence.AgentPaths.ConfigFileName);
    }

    [Fact]
    public void PackagingScripts_PointAtTheAgentProjectThatExists()
    {
        Assert.True(File.Exists(Path.Combine(RepoRoot(), "src", "agent", "Heimdall.Agent.Daemon", "Heimdall.Agent.Daemon.csproj")));

        var packagePy = Read("scripts", "package.py");
        Assert.Contains("ROOT_DIR / \"src\" / \"agent\" / \"Heimdall.Agent.Daemon\" / \"Heimdall.Agent.Daemon.csproj\"", packagePy);
        Assert.Contains("ROOT_DIR / \"src\" / \"backend\" / \"Heimdall.Backend.Api\" / \"Heimdall.Backend.Api.csproj\"", packagePy);
        Assert.Contains("ROOT_DIR / \"src\" / \"frontend\" / \"web\"", packagePy);
        Assert.DoesNotContain("ROOT_DIR / \"agent\"", packagePy);

        Assert.Contains("${ROOT_DIR}/src/agent/Heimdall.Agent.Daemon/Heimdall.Agent.Daemon.csproj", Read("scripts", "package.sh"));

        var msi = Read("deployment", "agent", "build-agent-msi.ps1");
        Assert.Contains(@"src\agent\Heimdall.Agent.Daemon\Heimdall.Agent.Daemon.csproj", msi);
        Assert.DoesNotContain(@"..\..\agent\Heimdall.Agent.Daemon", msi);
        // The WiX source takes the binary from dist\agent-msi\publish relative to the repository root.
        Assert.Contains(@"dist\agent-msi\publish\heimdall-agent.exe", Read("deployment", "agent", "wix", "HeimdallAgent.wxs"));
        Assert.Contains(@"Join-Path $RepoRoot ""dist\agent-msi""", msi);
    }

    [Fact]
    public void PackagedDefaultConfig_MapsOntoAgentConfig_WithoutUnknownKeys()
    {
        // It used nested "Agent" / "Scanning" / "Logging" sections, which AgentConfig (flat) kept as unknown
        // properties: the installed agent.json configured nothing.
        string path = Path.Combine(RepoRoot(), "packaging", "agent", "default-config.json");
        var store = new Heimdall.Agent.Daemon.Configuration.AgentConfigStore(Path.Combine(Path.GetTempPath(), "heimdall_defcfg_" + Guid.NewGuid().ToString("N"), "agent.json"));
        Directory.CreateDirectory(Path.GetDirectoryName(store.Path)!);
        try
        {
            File.Copy(path, store.Path);
            var load = store.Load();
            Assert.Equal(Heimdall.Agent.Daemon.Configuration.ConfigOrigin.Primary, load.Origin);
            Assert.True(load.Config.AdditionalProperties == null || load.Config.AdditionalProperties.Count == 0,
                "unknown keys: " + string.Join(", ", load.Config.AdditionalProperties?.Keys ?? Enumerable.Empty<string>()));
            Assert.Empty(load.Issues);
            Assert.Empty(Heimdall.Agent.Daemon.Configuration.AgentConfigValidator.Validate(load.Config));
            Assert.Equal(10, load.Config.HeartbeatIntervalSeconds);
            Assert.Empty(load.Config.PlcDrivers);
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(store.Path)!, recursive: true);
        }
    }

    [Fact]
    public void Validator_WarnsAboutUnknownTopLevelKeys_WithoutRejectingTheConfiguration()
    {
        var config = System.Text.Json.JsonSerializer.Deserialize<Heimdall.Agent.Daemon.AgentConfig>(
            """{ "HeartbeatIntervalSeconds": 15, "Agent": { "HeartbeatIntervalSeconds": 10 }, "Hearbeat": 5 }""")!;
        var issues = Heimdall.Agent.Daemon.Configuration.AgentConfigValidator.Validate(config);
        Assert.Equal(new[] { "Agent", "Hearbeat" }, issues.Where(i => i.IsUnknownSetting).Select(i => i.Field));
        Assert.All(issues, i => Assert.False(i.IsError));
        Assert.Equal(15, config.HeartbeatIntervalSeconds);
    }
}
