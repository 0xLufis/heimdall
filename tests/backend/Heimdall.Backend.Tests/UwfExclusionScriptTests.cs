using System.Reflection;
using System.Runtime.CompilerServices;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The UWF exclusion script (<c>infra/windows/oem/Set-HeimdallUwfExclusions.ps1</c>) must keep every file the agent
/// persists, is guarded on UWF being present, and ships with the Windows agent package and the dev VM setup.
/// (PowerShell is not run here; this pins the script's contract against <see cref="AgentPaths"/>.)
/// </summary>
public class UwfExclusionScriptTests
{
    private static string RepoRoot([CallerFilePath] string path = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(path)!);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "infra", "windows"))) dir = dir.Parent;
        return dir!.FullName;
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray()));

    [Fact]
    public void Script_IsGuardedOnUwf_AndExcludesConfigStateSpoolAndDpapiKeys()
    {
        var script = Read("infra", "windows", "oem", "Set-HeimdallUwfExclusions.ps1");
        Assert.Contains("UWF_Filter", script);
        Assert.Contains("uwfmgr.exe", script);
        Assert.Contains("file add-exclusion", script);
        Assert.Contains("registry add-exclusion", script);
        Assert.Contains(@"HKLM\SECURITY\Policy\Secrets\$MACHINE.ACC", script);
        Assert.Contains(@"System32\Microsoft\Protect\S-1-5-18", script);
        // Defaults follow AgentPaths on Windows, including the environment overrides.
        Assert.Contains(@"Join-Path $env:ProgramData 'Heimdall'", script);
        Assert.Contains(@"Join-Path $env:ProgramData 'Heimdall\state'", script);
        Assert.Contains(AgentPaths.StateDirEnvVar, script);
        Assert.Contains(AgentPaths.SpoolDirEnvVar, script);
        Assert.Contains(@"telemetry_spool", script);
    }

    [Fact]
    public void EveryPersistedAgentFile_LivesInAnExcludedDirectory_AndIsDocumented()
    {
        var root = Path.Combine(Path.GetTempPath(), "uwf-" + Guid.NewGuid().ToString("N"));
        var paths = AgentPaths.ForRoot(root);
        var excluded = new[] { paths.ConfigDirectory, paths.StateDirectory, paths.SpoolDirectory };
        var files = typeof(AgentPaths).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(p => p.PropertyType == typeof(string) && (p.Name.EndsWith("File") || p.Name.EndsWith("Directory")))
            // Not persisted by the agent: the default location it adopts agent.json from once (read only).
            .Where(p => p.Name != nameof(AgentPaths.InstalledConfigFile))
            .Select(p => (Name: p.Name, Path: (string)p.GetValue(paths)!))
            .ToList();
        Assert.Contains(files, f => f.Name == nameof(AgentPaths.CommandNonceFile));
        Assert.All(files, f => Assert.True(excluded.Any(d => f.Path.StartsWith(d, StringComparison.Ordinal)), $"{f.Name} ({f.Path}) is outside the excluded directories"));

        var script = Read("infra", "windows", "oem", "Set-HeimdallUwfExclusions.ps1");
        var docs = Read("docs", "DEPLOYMENT_HA.md");
        foreach (var f in files.Where(f => f.Name.EndsWith("File")))
        {
            var name = Path.GetFileName(f.Path);
            Assert.Contains(name, script);
            Assert.Contains(name, docs);
        }
    }

    [Fact]
    public void Script_RunsFromTheInstaller_TheDevVmSetup_AndShipsInTheWindowsPackage()
    {
        Assert.Contains("Set-HeimdallUwfExclusions.ps1", Read("packaging", "agent", "install-service.ps1"));
        Assert.Contains(@"C:\OEM\Set-HeimdallUwfExclusions.ps1", Read("infra", "windows", "oem", "setup.ps1"));
        Assert.Contains("Set-HeimdallUwfExclusions.ps1", Read("scripts", "package.sh"));
        Assert.Contains("Set-HeimdallUwfExclusions.ps1", Read("scripts", "package.py"));
    }
}
