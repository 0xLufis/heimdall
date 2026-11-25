using System.Collections.Generic;
using Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;
using Xunit;

namespace Heimdall.Backend.Tests;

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

    // ---------------------------------------------------------------- tray hand-off (review sweep-05)

    private const string Tokenless = "https://heimdall.plant.local/terminal/machine/OP10?overlay=1";

    [Fact]
    public void TrayWindow_IsANewPageOnTheTokenlessTerminalUrl_OrBlank_NeverAnyOtherPage()
    {
        var handled = new HashSet<string> { "done" };
        CdpTarget? Pick(params CdpTarget[] targets) => KioskBrowserRuntime.SelectNewTrayWindow(targets, Tokenless, 9230, handled);

        // Listed in activity order: the window already given the token (it removed it from its address bar) comes first.
        Assert.Equal("new", Pick(Page("done", Tokenless), Page("new", Tokenless))!.Id);
        Assert.Equal("blank", Pick(Page("done", Tokenless), Page("blank", "about:blank"))!.Id);
        Assert.Equal("pending", Pick(Page("pending", ""))!.Id);
        Assert.Null(Pick(Page("done", Tokenless)));                                             // never twice
        Assert.Null(Pick(Page("other", "https://claude.ai/oauth/authorize")));                // no fallback to some page
        Assert.Null(Pick(Page("other", "https://heimdall.plant.local/dashboard")));           // the site, not the terminal
        Assert.Null(Pick(Page("other", "https://heimdall.plant.local/terminal/machine/OP20?overlay=1"))); // another station
        Assert.Null(Pick(Page("other", Tokenless + "&token=someone-elses")));                 // already carries a token
        Assert.Null(Pick(Page("other", "http://heimdall.plant.local/terminal/machine/OP10?overlay=1"))); // another origin
        Assert.Null(Pick(new CdpTarget("sw", "service_worker", Tokenless, "", "ws://127.0.0.1:9230/devtools/page/sw")));
        Assert.Null(Pick(new CdpTarget("elsewhere", "page", Tokenless, "", "ws://127.0.0.1:4444/devtools/page/elsewhere"))); // WebSocket on another port
        Assert.Equal("query", Pick(Page("query", "https://heimdall.plant.local/terminal/machine/OP10?overlay=0"))!.Id); // the page may change its layout parameter
    }

    [Fact]
    public void OriginComparison_IsByOrigin_NotByPrefix()
    {
        // A look-alike host must not count as the kiosk site.
        var targets = new List<CdpTarget> { Page("evil", "http://localhost:30000/x"), Page("blank", "about:blank") };
        Assert.Equal("blank", CdpClient.SelectPage(targets, "http://localhost:3000")!.Id);
    }
}
