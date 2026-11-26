using System.Collections.Generic;
using System.Text.Json.Nodes;
using Heimdall.Agent.Daemon.Infrastructure.Plugins;
using Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;
using Xunit;

namespace Heimdall.Backend.Tests;

/// <summary>
/// The kiosk browser as LocalService (Windows service agents): Edge / Chrome exit with code 1002 when started as
/// LocalSystem (seen on the Windows 10 LTSC test VM, Edge 157). The P/Invoke launch itself runs only on Windows and
/// was verified on that VM; these tests cover the platform-independent parts.
/// </summary>
#pragma warning disable CA1416 // BuildCommandLine is pure string handling, valid on every platform
public class WindowsServiceAccountProcessTests
{
    [Theory]
    [InlineData(new[] { "--headless=new" }, "\"C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe\" --headless=new")]
    [InlineData(new[] { "--user-data-dir=C:\\ProgramData\\Heimdall\\state\\plugins\\k\\data\\browser profile" }, "\"C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe\" \"--user-data-dir=C:\\ProgramData\\Heimdall\\state\\plugins\\k\\data\\browser profile\"")]
    [InlineData(new[] { "" }, "\"C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe\" \"\"")]
    [InlineData(new[] { "say \"hi\"" }, "\"C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe\" \"say \\\"hi\\\"\"")]
    [InlineData(new[] { "C:\\dir with space\\" }, "\"C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe\" \"C:\\dir with space\\\\\"")]
    public void CommandLine_QuotesLikeCommandLineToArgvW(string[] arguments, string expected) =>
        Assert.Equal(expected, WindowsServiceAccountProcess.BuildCommandLine("C:\\Program Files (x86)\\Microsoft\\Edge\\Application\\msedge.exe", arguments));

    [Theory]
    [InlineData("/opt/heimdall/agent")]                                          // the agent's binaries
    [InlineData("/var/lib/heimdall/plugins/heimdall.kiosk-browser/data/../../..")] // out of the data directory again
    [InlineData("/var/lib/heimdall/plugins/heimdall.kiosk-browser/database")]      // a sibling with the same prefix
    public void LocalServiceRights_AreGrantedOnlyInsideTheDataDirectory(string directory)
    {
        // Review plugins-05: the agent (LocalSystem) granted LocalService Modify on whatever userDataDir named. The
        // check comes before any ACL call, so it holds (and is testable) on every platform.
        var error = Assert.Throws<InvalidOperationException>(() =>
            WindowsServiceAccountProcess.GrantLocalServiceModify(directory, "/var/lib/heimdall/plugins/heimdall.kiosk-browser/data"));
        Assert.Contains("only inside", error.Message);
    }

    [Fact]
    public void LocalServiceEnvironment_KeepsTheAccountProfile_LayersTheStartInfo_AndNeverCarriesAgentSecrets()
    {
        // Review plugins-18: the block never applied the start info's variables, and dropped secrets only when they
        // were in the agent's own environment; CreateEnvironmentBlock reads machine variables afresh.
        var account = new Dictionary<string, string>
        {
            ["USERPROFILE"] = @"C:\Windows\ServiceProfiles\LocalService",
            ["TEMP"] = @"C:\Windows\ServiceProfiles\LocalService\AppData\Local\Temp",
            ["Path"] = @"C:\Windows\system32",
            ["HEIMDALL_TERMINAL_TOKEN"] = "set-machine-wide-after-the-agent-started",
            ["HEIMDALL_AGENT_KEY"] = "machine-wide-too",
            ["COMPUTERNAME"] = "IPC-LINE01"
        };
        var agent = new System.Collections.Hashtable
        {
            ["USERPROFILE"] = @"C:\Windows\system32\config\systemprofile",
            ["TEMP"] = @"C:\Windows\TEMP",
            ["Path"] = @"C:\Windows\system32",
            ["HEIMDALL_LOCAL_API_KEY"] = "agent-only",
            ["AGENT_ONLY"] = "x",
            ["COMPUTERNAME"] = "IPC-LINE01"
        };
        // The start info: a copy of the agent's environment with the caller's changes.
        var startInfo = new Dictionary<string, string?>
        {
            ["USERPROFILE"] = @"C:\Windows\system32\config\systemprofile",
            ["TEMP"] = @"C:\Windows\TEMP",
            ["PATH"] = @"C:\Windows\system32;C:\Tools",   // changed (Windows names are case-insensitive)
            ["HTTPS_PROXY"] = "http://proxy.plant.local:3128", // added
            ["HEIMDALL_AGENT_KEY"] = "set-by-mistake",         // a secret set by a caller is dropped too
            ["COMPUTERNAME"] = null                            // explicitly removed
            // AGENT_ONLY and HEIMDALL_LOCAL_API_KEY removed
        };

        var merged = WindowsServiceAccountProcess.MergeEnvironment(account, agent, startInfo);

        Assert.Equal(@"C:\Windows\ServiceProfiles\LocalService", merged["USERPROFILE"]); // the account's own profile
        Assert.Equal(@"C:\Windows\ServiceProfiles\LocalService\AppData\Local\Temp", merged["TEMP"]);
        Assert.Equal(@"C:\Windows\system32;C:\Tools", merged["Path"]);
        Assert.Equal("http://proxy.plant.local:3128", merged["HTTPS_PROXY"]);
        Assert.False(merged.ContainsKey("AGENT_ONLY"));
        Assert.False(merged.ContainsKey("COMPUTERNAME"));
        Assert.DoesNotContain(merged.Keys, name => name.StartsWith("HEIMDALL_", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void LocalServiceEnvironment_KeepsOnlyThePluginSecretsTheStartInfoGranted()
    {
        // Security review r9 N2: a machine-wide plugin secret reached the account block whatever the plugin was granted.
        var account = new Dictionary<string, string>
        {
            ["HEIMDALL_PLUGIN_SECRET_OTHER"] = "machine-wide",
            ["HEIMDALL_PLUGIN_SECRET_API_TOKEN"] = "machine-wide-too"
        };
        var agent = new System.Collections.Hashtable { ["HEIMDALL_PLUGIN_SECRET_API_TOKEN"] = "granted" };
        var startInfo = new Dictionary<string, string?> { ["HEIMDALL_PLUGIN_SECRET_API_TOKEN"] = "granted" }; // unchanged from the agent's

        var merged = WindowsServiceAccountProcess.MergeEnvironment(account, agent, startInfo);

        Assert.Equal("granted", merged["HEIMDALL_PLUGIN_SECRET_API_TOKEN"]);
        Assert.False(merged.ContainsKey("HEIMDALL_PLUGIN_SECRET_OTHER"));
    }

    [Fact]
    public void RunAsLocalService_IsOnByDefault_AndCanBeTurnedOff()
    {
        var problems = new List<string>();
        Assert.True(KioskBrowserOptions.Parse(new JsonObject(), _ => null, problems).RunAsLocalService);
        Assert.False(KioskBrowserOptions.Parse(new JsonObject { ["runAsLocalService"] = false }, _ => null, problems).RunAsLocalService);
    }
}
#pragma warning restore CA1416
