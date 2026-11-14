using System.Collections.Generic;
using App.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;
using Xunit;

namespace App.Backend.Tests;

/// <summary>
/// The kiosk commands (navigate, reload, screenshot) must act on the kiosk tab even when the browser profile has
/// other tabs: seen live on a workstation where a policy-installed extension opened its own sign-in tab in the fresh
/// kiosk profile, so the screenshot showed that tab instead of the kiosk page.
/// </summary>
public class KioskPageSelectionTests
{
    private static CdpTarget Page(string id, string url) => new(id, "page", url, "", $"ws://127.0.0.1:9230/devtools/page/{id}");

    [Fact]
    public void PrefersThePageOnTheKioskOrigin_OverAnExtensionTabListedFirst()
    {
        var targets = new List<CdpTarget>
        {
            Page("ext", "https://claude.ai/oauth/authorize?client_id=x"),
            new("bg", "background_page", "chrome-extension://abc/offscreen.html", "", "ws://127.0.0.1:9230/devtools/page/bg"),
            Page("kiosk", "http://localhost:3000/terminal/machine/L01-OP100?overlay=0"),
        };
        Assert.Equal("kiosk", CdpClient.SelectPage(targets, "http://localhost:3000")!.Id);
    }

    [Fact]
    public void BeforeTheFirstNavigation_PicksTheBlankStartPage_NotAForeignTab()
    {
        var targets = new List<CdpTarget> { Page("ext", "https://claude.ai/oauth/authorize"), Page("blank", "about:blank") };
        Assert.Equal("blank", CdpClient.SelectPage(targets, "https://heimdall.plant.local")!.Id);
    }

    [Fact]
    public void WithoutAnOrigin_OrWithoutAMatch_FallsBackToTheFirstPage()
    {
        var targets = new List<CdpTarget> { Page("a", "https://example.invalid/"), Page("b", "https://other.invalid/") };
        Assert.Equal("a", CdpClient.SelectPage(targets, null)!.Id);
        Assert.Equal("a", CdpClient.SelectPage(targets, "http://localhost:3000")!.Id);
        Assert.Null(CdpClient.SelectPage(new List<CdpTarget>(), "http://localhost:3000"));
    }

    [Theory]
    [InlineData("http://localhost:3000/terminal/machine/X?token=secret", "http://localhost:3000")]
    [InlineData("https://Heimdall.Plant.Local/terminal/machine/X", "https://heimdall.plant.local")]
    [InlineData("about:blank", null)]
    public void OriginOf_KeepsOnlySchemeHostAndPort(string url, string? expected) =>
        Assert.Equal(expected, CdpClient.OriginOf(url));

    [Fact]
    public void OriginComparison_IsByOrigin_NotByPrefix()
    {
        // A look-alike host must not count as the kiosk site.
        var targets = new List<CdpTarget> { Page("evil", "http://localhost:30000/x"), Page("blank", "about:blank") };
        Assert.Equal("blank", CdpClient.SelectPage(targets, "http://localhost:3000")!.Id);
    }
}
