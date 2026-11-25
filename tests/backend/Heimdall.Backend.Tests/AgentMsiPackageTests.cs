using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The agent MSI (<c>deployment/agent/wix/HeimdallAgent.wxs</c>, built by <c>build-agent-msi.ps1</c>) installs the
/// service the way <c>packaging/agent/install-service.ps1</c> does. There is no WiX toolset or Windows on the build
/// host, so these tests pin the WiX source and the build script as text (review main-26): the MSI itself is not built
/// or installed here.
/// </summary>
public class AgentMsiPackageTests
{
    private static readonly XNamespace Wix = "http://wixtoolset.org/schemas/v4/wxs";

    private static string RepoRoot([CallerFilePath] string path = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(path)!);
        while (dir != null && !Directory.Exists(Path.Combine(dir.FullName, "deployment", "agent"))) dir = dir.Parent;
        return dir!.FullName;
    }

    private static string Read(params string[] parts) => File.ReadAllText(Path.Combine(new[] { RepoRoot() }.Concat(parts).ToArray()));

    private static XElement Package() =>
        XDocument.Parse(Read("deployment", "agent", "wix", "HeimdallAgent.wxs")).Root!.Element(Wix + "Package")!;

    [Fact]
    public void Msi_DeclaresNoPropertiesThatNothingReads()
    {
        // SERVER_URL and ENROLLMENT_TOKEN were declared, documented for MDM deployment, and used nowhere.
        Assert.Empty(Package().Elements(Wix + "Property"));
        foreach (string text in new[] { Read("deployment", "agent", "wix", "HeimdallAgent.wxs"), Read("deployment", "agent", "build-agent-msi.ps1") })
        {
            Assert.DoesNotContain("SERVER_URL", text, StringComparison.Ordinal);
            Assert.DoesNotContain("ENROLLMENT_TOKEN", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Msi_RestartsTheServiceLikeInstallServicePs1_AlsoAfterItsOwnRestartExitCode()
    {
        var service = Package().Descendants(Wix + "ServiceInstall").Single();
        Assert.Equal("HeimdallAgent", (string?)service.Attribute("Name"));

        var actions = service.Element(Wix + "ServiceConfigFailureActions")!;
        Assert.Equal("yes", (string?)actions.Attribute("OnInstall"));
        var failures = actions.Elements(Wix + "Failure").Select(f => $"{(string?)f.Attribute("Action")}/{(string?)f.Attribute("Delay")}").ToList();
        Assert.Equal(new[] { "restartService/5000", "restartService/10000", "restartService/60000" }, failures);

        // The same policy as the scripted install: sc.exe failure ... reset= <period> actions= restart/5000/...
        string script = Read("packaging", "agent", "install-service.ps1");
        var sc = Regex.Match(script, @"sc\.exe failure \$ServiceName reset= (\d+) actions= ([a-z0-9/]+)");
        Assert.True(sc.Success, "install-service.ps1 sets recovery actions");
        Assert.Equal(sc.Groups[1].Value, (string?)actions.Attribute("ResetPeriod"));
        Assert.Equal(sc.Groups[2].Value, string.Join("/", failures.Select(f => f.Replace("restartService", "restart", StringComparison.Ordinal))));

        // sc.exe failureflag 1: the supervised restart ends the service with exit code 75, not a crash.
        Assert.Contains("sc.exe failureflag $ServiceName 1", script, StringComparison.Ordinal);
        var config = service.Element(Wix + "ServiceConfig")!;
        Assert.Equal("failedToStopOrReturnedError", (string?)config.Attribute("FailureActionsWhen"));
        Assert.Equal("yes", (string?)config.Attribute("OnInstall"));
    }

    [Fact]
    public void Msi_VersionComesFromTheBuild_SoANewerMsiUpgrades()
    {
        // A fixed Version="1.0.0.0" made every build the same product version: MajorUpgrade never replaced an
        // installed build, and a new product code installed a second product owning the same service.
        var package = Package();
        Assert.Equal("$(var.ProductVersion)", (string?)package.Attribute("Version"));
        var upgrade = package.Element(Wix + "MajorUpgrade")!;
        Assert.Equal("yes", (string?)upgrade.Attribute("AllowSameVersionUpgrades"));

        string build = Read("deployment", "agent", "build-agent-msi.ps1");
        Assert.Contains("-d \"ProductVersion=$Version\"", build, StringComparison.Ordinal);
        Assert.Contains("-p:FileVersion=$Version", build, StringComparison.Ordinal);
        Assert.Contains("$_.FileVersion", build, StringComparison.Ordinal); // default: Directory.Build.props
        Assert.Contains(@"if ($Version -notmatch '^\d+\.\d+\.\d+(\.\d+)?$') {", build, StringComparison.Ordinal);
        Assert.Contains("if ($parts[0] -gt 255 -or $parts[1] -gt 255 -or $parts[2] -gt 65535) {", build, StringComparison.Ordinal);
        Assert.Matches(@"<FileVersion>\d+\.\d+\.\d+\.\d+</FileVersion>", Read("Directory.Build.props"));
    }

    [Fact]
    public void Msi_RestrictsTheConfigurationDirectory_LikeInstallServicePs1()
    {
        // %ProgramData%\Heimdall holds agent.json (credentials) and the local API / spool keys; it inherited
        // %ProgramData%'s "Users: read" on MSI installs.
        var data = Package().Elements(Wix + "StandardDirectory").Single(d => (string?)d.Attribute("Id") == "CommonAppDataFolder")
            .Element(Wix + "Directory")!;
        Assert.Equal("Heimdall", (string?)data.Attribute("Name"));
        string sddl = (string)data.Descendants(Wix + "CreateFolder").Single().Element(Wix + "PermissionEx")!.Attribute("Sddl")!;
        // Protected (no inherited entries), full control for SYSTEM and Administrators, inherited by files and folders.
        Assert.Equal("D:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)", sddl);

        string script = Read("packaging", "agent", "install-service.ps1");
        Assert.Contains("icacls.exe $ConfigDir /inheritance:r /grant:r \"*S-1-5-18:(OI)(CI)F\" \"*S-1-5-32-544:(OI)(CI)F\"", script, StringComparison.Ordinal);
    }

    [Fact]
    public void Msi_InstallsWhereTheScriptsExpect_AndShipsTheUwfScript()
    {
        var program = Package().Elements(Wix + "StandardDirectory").Single(d => (string?)d.Attribute("Id") == "ProgramFiles64Folder");
        var heimdall = program.Element(Wix + "Directory")!;
        var install = heimdall.Element(Wix + "Directory")!;
        Assert.Equal(("Heimdall", "INSTALLFOLDER", "Agent"), ((string?)heimdall.Attribute("Name"), (string?)install.Attribute("Id"), (string?)install.Attribute("Name")));
        // Same directory as install-service.ps1, so the UWF script's default spool directory is right.
        Assert.Contains(@"[string]$InstallDir = ""C:\Program Files\Heimdall\Agent""", Read("packaging", "agent", "install-service.ps1"), StringComparison.Ordinal);
        Assert.Contains(@"'C:\Program Files\Heimdall\Agent\telemetry_spool'", Read("infra", "windows", "oem", "Set-HeimdallUwfExclusions.ps1"), StringComparison.Ordinal);

        var files = install.Descendants(Wix + "File").Select(f => ((string?)f.Attribute("Source"))!.Replace('\\', '/')).ToList();
        Assert.Contains("infra/windows/oem/Set-HeimdallUwfExclusions.ps1", files);
        Assert.All(files, f => Assert.True(File.Exists(Path.Combine(RepoRoot(), f)) || f.StartsWith("dist/", StringComparison.Ordinal), $"{f} does not exist"));

        // Every component is part of the feature.
        var components = Package().Descendants(Wix + "Component").Select(c => (string?)c.Attribute("Id")).ToList();
        var referenced = Package().Element(Wix + "Feature")!.Elements(Wix + "ComponentRef").Select(r => (string?)r.Attribute("Id")).ToList();
        Assert.Equal(components.OrderBy(c => c), referenced.OrderBy(r => r));
    }

    [Fact]
    public void BuildScript_StaysAscii_AndFreeOfPowerShell7OnlySyntax()
    {
        string script = Read("deployment", "agent", "build-agent-msi.ps1");
        Assert.True(script.All(c => c < 128), "build-agent-msi.ps1 is not plain ASCII");
        string code = string.Join('\n', Regex.Replace(script, "<#.*?#>", string.Empty, RegexOptions.Singleline)
            .Split('\n').Where(line => !line.TrimStart().StartsWith('#')));
        foreach (string token in new[] { "??", "?.", "&&", "||", "-Parallel", "-AsHashtable" })
            Assert.DoesNotContain(token, code, StringComparison.Ordinal);
    }
}
