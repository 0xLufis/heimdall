using System.Collections.Generic;
using System.Text.Json.Nodes;
using App.Agent.Daemon.Infrastructure.Plugins;
using App.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;
using Xunit;

namespace App.Backend.Tests;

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
    public void RunAsLocalService_IsOnByDefault_AndCanBeTurnedOff()
    {
        var problems = new List<string>();
        Assert.True(KioskBrowserOptions.Parse(new JsonObject(), _ => null, problems).RunAsLocalService);
        Assert.False(KioskBrowserOptions.Parse(new JsonObject { ["runAsLocalService"] = false }, _ => null, problems).RunAsLocalService);
    }
}
#pragma warning restore CA1416
