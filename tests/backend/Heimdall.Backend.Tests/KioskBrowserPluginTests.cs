using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Extensions;
using Heimdall.Agent.Daemon.Infrastructure.Persistence;
using Heimdall.Agent.Daemon.Infrastructure.Plugins;
using Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;
using Heimdall.Agent.Daemon.LocalApi;
using Heimdall.Contracts.Plugins;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Heimdall.Backend.Tests.PluginTestDoubles;

namespace Heimdall.Backend.Tests;

/// <summary>
/// Built-in kiosk browser plugin: argument building per mode and OS, token handling (never on the command
/// line or in logs), browser discovery, DevTools health checks, supervised runs with a fake process launcher,
/// delegation of visible modes to the tray runner, and the local API (launch spec, screenshot).
/// </summary>
public class KioskBrowserPluginTests : IDisposable
{
    private const string Token = "wks-token-7f3a9c";
    private const string LocalKey = "kiosk-test-local-key-0123456789";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall_kiosk_" + Guid.NewGuid().ToString("N"));

    public KioskBrowserPluginTests()
    {
        KioskBrowserRuntime.StartupTimeout = TimeSpan.FromSeconds(5);
        KioskBrowserRuntime.StopTimeout = TimeSpan.FromSeconds(2);
        KioskBrowserRuntime.DelegatedRoundInterval = TimeSpan.FromMilliseconds(100);
    }

    public void Dispose() => TestDirectory.TryDelete(_root);

    private static KioskBrowserOptions Options(KioskMode mode, Action<JsonObject>? change = null)
    {
        var config = new JsonObject { ["mode"] = mode.ToString(), ["baseUrl"] = "https://heimdall.plant.local/", ["stationId"] = "OP10 LOAD" };
        change?.Invoke(config);
        var problems = new List<string>();
        var options = KioskBrowserOptions.Parse(config, _ => null, problems);
        Assert.Empty(problems);
        return options;
    }

    // ---------------------------------------------------------------- arguments

    [Fact]
    public void Headless_UsesNewHeadless_DedicatedProfile_LoopbackDevTools_AndAScreenshotSize()
    {
        var args = KioskBrowserArguments.Build(Options(KioskMode.Headless), BrowserKind.Chrome, isWindows: false, runningAsRoot: false,
            "/var/lib/heimdall/plugins/heimdall.kiosk-browser/data/browser-profile", 9230, "about:blank");

        Assert.Contains("--headless=new", args);
        Assert.Contains("--user-data-dir=/var/lib/heimdall/plugins/heimdall.kiosk-browser/data/browser-profile", args);
        Assert.Contains("--remote-debugging-port=9230", args);
        Assert.Contains("--remote-debugging-address=127.0.0.1", args);
        Assert.Contains("--window-size=1920,1080", args);
        Assert.Contains("--no-first-run", args);
        Assert.DoesNotContain("--no-sandbox", args);
        Assert.DoesNotContain(args, a => a.StartsWith("--kiosk") || a.StartsWith("--app") || a.StartsWith("--remote-allow-origins"));
        Assert.Equal("about:blank", args[^1]);
    }

    [Fact]
    public void RootOnLinux_AddsNoSandbox_WindowsNever()
    {
        var options = Options(KioskMode.Headless);
        Assert.Contains("--no-sandbox", KioskBrowserArguments.Build(options, BrowserKind.Chromium, false, true, "/p", 9230, "about:blank"));
        Assert.DoesNotContain("--no-sandbox", KioskBrowserArguments.Build(options, BrowserKind.Edge, true, true, @"C:\p", 9230, "about:blank"));
        Assert.Contains("--no-sandbox", KioskBrowserArguments.Build(Options(KioskMode.Headless, c => c["noSandbox"] = true), BrowserKind.Chrome, false, false, "/p", 9230, "about:blank"));
    }

    [Fact]
    public void Kiosk_IsFullScreen_WithEdgeKioskType_ForEdgeOnly()
    {
        string url = KioskUrl.Build("https://h", "OP10", overlay: false, token: null);
        var edge = KioskBrowserArguments.Build(Options(KioskMode.Kiosk), BrowserKind.Edge, true, false, @"C:\p", 9230, url);
        Assert.Contains("--kiosk", edge);
        Assert.Contains("--edge-kiosk-type=fullscreen", edge);
        Assert.DoesNotContain("--headless=new", edge);
        Assert.Equal(url, edge[^1]);

        var chrome = KioskBrowserArguments.Build(Options(KioskMode.Kiosk), BrowserKind.Chrome, false, false, "/p", 9230, url);
        Assert.Contains("--kiosk", chrome);
        Assert.DoesNotContain("--edge-kiosk-type=fullscreen", chrome);
    }

    [Fact]
    public void App_IsAChromelessOverlayWindow_PositionOnlyWhenConfigured()
    {
        var options = Options(KioskMode.App);
        Assert.True(options.Overlay);
        var args = KioskBrowserArguments.Build(options, BrowserKind.Edge, true, false, null, 9230, "https://h/terminal/machine/OP10?overlay=1");
        Assert.Contains("--app=https://h/terminal/machine/OP10?overlay=1", args);
        Assert.Contains("--window-size=420,700", args);
        Assert.DoesNotContain(args, a => a.StartsWith("--window-position") || a.StartsWith("--user-data-dir"));

        var placed = KioskBrowserArguments.Build(Options(KioskMode.App, c => { c["windowX"] = 10; c["windowY"] = 20; c["windowWidth"] = 500; }), BrowserKind.Edge, true, false, null, 9230, "u");
        Assert.Contains("--window-position=10,20", placed);
        Assert.Contains("--window-size=500,700", placed);
    }

    [Theory]
    [InlineData("sv-SE")]
    [InlineData("fi-FI")]
    [InlineData("nb-NO")]
    public void NumericSwitches_AreCultureInvariant_AlsoWhereTheCultureWritesAUnicodeMinus(string cultureName)
    {
        // Review plugins-19: an overlay on a monitor left of the primary one got a U+2212 minus in --window-position there.
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo(cultureName);
            Assert.Equal("\u2212", System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NegativeSign); // the case this test is about (ICU)
            var options = Options(KioskMode.App, c => { c["windowX"] = -1920; c["windowY"] = -40; c["windowWidth"] = 1280; c["windowHeight"] = 1024; });
            var args = KioskBrowserArguments.Build(options, BrowserKind.Edge, true, false, null, 9230, "https://h/terminal/machine/OP10?overlay=1");
            Assert.Contains("--window-position=-1920,-40", args);
            Assert.Contains("--window-size=1280,1024", args);
            Assert.Contains("--remote-debugging-port=9230", args);
            Assert.Contains("--window-size=1920,1080", KioskBrowserArguments.Build(Options(KioskMode.Headless), BrowserKind.Chrome, false, false, "/p", 0, "u"));
            Assert.All(args, a => Assert.DoesNotContain('\u2212', a));

            // The launch spec hands the same list to the tray.
            var spec = new KioskBrowserPlugin(new BrowserLocator(_ => false, _ => null, false), new FakeSessionProbe())
                .BuildLaunchSpec(KioskConfig("App", token: null).Also(c => { c["windowX"] = -1920; c["windowY"] = 0; }), enabled: true, environmentToken: null);
            Assert.Contains("--window-position=-1920,0", spec.Arguments);
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Options_FallBackToTheTrayEnvironment_AndRejectBadValues()
    {
        var problems = new List<string>();
        var env = new Dictionary<string, string> { ["HEIMDALL_WEB_URL"] = "http://web:3000", ["HEIMDALL_STATION_ID"] = "OP20" };
        var options = KioskBrowserOptions.Parse(new JsonObject(), name => env.GetValueOrDefault(name), problems);
        Assert.Empty(problems);
        Assert.Equal(KioskMode.Headless, options.Mode);
        Assert.Equal("http://web:3000", options.BaseUrl);
        Assert.Equal("OP20", options.StationId);
        Assert.False(options.Overlay);

        var bad = new JsonObject
        {
            ["mode"] = "Fullscreen",
            ["baseUrl"] = "ftp://x",
            ["extraArguments"] = new JsonArray("--remote-allow-origins=*", "--user-data-dir=/tmp/x", "plain", "--force-device-scale-factor=1.5")
        };
        problems.Clear();
        KioskBrowserOptions.Parse(bad, _ => null, problems);
        Assert.Contains(problems, p => p.Contains("mode 'Fullscreen'"));
        Assert.Contains(problems, p => p.Contains("http(s)"));
        Assert.Contains(problems, p => p.Contains("stationId is required"));
        Assert.Contains(problems, p => p.Contains("--remote-allow-origins"));
        Assert.Contains(problems, p => p.Contains("--user-data-dir"));
        Assert.Contains(problems, p => p.Contains("'plain'"));
        Assert.Equal(6, problems.Count); // mode, baseUrl, stationId and three of the four arguments: --force-device-scale-factor=1.5 is fine
    }

    [Fact]
    public void KioskUrl_MatchesTheTrayScript_AndRedactsTheToken()
    {
        string url = KioskUrl.Build("https://heimdall.plant.local/", "OP10 LOAD", overlay: true, token: "a b&c");
        Assert.Equal("https://heimdall.plant.local/terminal/machine/OP10%20LOAD?overlay=1&token=a%20b%26c", url);
        Assert.Equal("https://heimdall.plant.local/terminal/machine/OP10%20LOAD?overlay=1&token=***", KioskUrl.Redact(url));
        Assert.Equal("--app=https://h/x?overlay=0&token=***", KioskUrl.Redact("--app=https://h/x?overlay=0&token=" + Token));
        Assert.Equal("raw *** here", KioskUrl.Redact("raw " + Token + " here", Token));
        Assert.True(KioskUrl.IsSameOrigin("https://heimdall.plant.local/terminal/x", "https://heimdall.plant.local"));
        Assert.False(KioskUrl.IsSameOrigin("https://evil.example/terminal/x", "https://heimdall.plant.local"));
    }

    // ---------------------------------------------------------------- browser discovery

    [Fact]
    public void Locator_Windows_PrefersEdge_ThenChrome_HonoursPreferenceAndExplicitPath()
    {
        var env = new Dictionary<string, string> { ["ProgramFiles(x86)"] = @"C:\Program Files (x86)", ["ProgramFiles"] = @"C:\Program Files", ["LOCALAPPDATA"] = @"C:\Users\op\AppData\Local" };
        var installed = new HashSet<string>
        {
            @"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
            @"C:\Users\op\AppData\Local\Google\Chrome\Application\chrome.exe"
        };
        var locator = new BrowserLocator(installed.Contains, name => env.GetValueOrDefault(name), isWindows: true);

        Assert.Equal(new BrowserInfo(@"C:\Program Files\Microsoft\Edge\Application\msedge.exe", BrowserKind.Edge), locator.Locate(null, BrowserPreference.Auto));
        Assert.Equal(BrowserKind.Chrome, locator.Locate(null, BrowserPreference.Chrome)!.Kind);
        Assert.Equal(@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", locator.Candidates(BrowserPreference.Auto)[0]);
        Assert.Null(locator.Locate(@"D:\Portable\chrome.exe", BrowserPreference.Auto));
        installed.Add(@"D:\Portable\chrome.exe");
        Assert.Null(locator.Locate(@"D:\Portable\chrome.exe", BrowserPreference.Auto)); // installed, but not a standard location
        Assert.Equal(BrowserKind.Chrome, locator.Locate("\"C:\\Users\\op\\AppData\\Local\\Google\\Chrome\\Application\\chrome.exe\"", BrowserPreference.Edge)!.Kind);
    }

    [Fact]
    public void Locator_StartsAConfiguredPath_OnlyAtAStandardBrowserLocation()
    {
        // Review sweep-09: browserPath can come from a remote PLUGIN_CONTROL configure, so any existing file used to be
        // started (as LocalService, the agent or, through the launch spec, the operator).
        var env = new Dictionary<string, string> { ["ProgramFiles(x86)"] = @"C:\Program Files (x86)", ["ProgramFiles"] = @"C:\Program Files", ["LOCALAPPDATA"] = @"C:\Windows\system32\config\systemprofile\AppData\Local" };
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            @"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", @"C:\Users\Public\msedge.exe", @"C:\Windows\System32\cmd.exe"
        };
        var windows = new BrowserLocator(installed.Contains, name => env.GetValueOrDefault(name), isWindows: true);
        foreach (string other in new[] { @"C:\Users\Public\msedge.exe", @"C:\Windows\System32\cmd.exe", @"C:\Program Files (x86)\Microsoft\Edge\Application\..\..\..\..\Users\Public\msedge.exe" })
        {
            Assert.Null(windows.Locate(other, BrowserPreference.Auto));
            Assert.False(windows.IsKnownLocation(other));
        }
        // The standard location in another spelling still counts, with the location's own path and kind.
        Assert.Equal(new BrowserInfo(@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", BrowserKind.Edge),
            windows.Locate("c:/program files (x86)/microsoft/edge/application/MSEDGE.EXE", BrowserPreference.Chrome));
        Assert.True(windows.IsKnownLocation(@"C:\Program Files\Google\Chrome\Application\chrome.exe")); // known, not installed
        Assert.Null(windows.Locate(@"C:\Program Files\Google\Chrome\Application\chrome.exe", BrowserPreference.Auto));

        var linux = new BrowserLocator(path => path is "/tmp/chrome" or "/usr/bin/chromium" or "/usr/local/bin/chromium", name => name == "PATH" ? "/usr/local/bin:/usr/bin" : null, isWindows: false);
        Assert.Null(linux.Locate("/tmp/chrome", BrowserPreference.Auto));
        Assert.Equal(new BrowserInfo("/usr/local/bin/chromium", BrowserKind.Chromium), linux.Locate("/usr/local/bin/chromium", BrowserPreference.Edge)); // on PATH
        Assert.Equal(new BrowserInfo("/usr/bin/chromium", BrowserKind.Chromium), linux.Locate(" /usr/bin/chromium ", BrowserPreference.Edge));
    }

    [Theory]
    [InlineData("--renderer-cmd-prefix=C:\\Users\\Public\\x.exe")]   // starts a program before every renderer
    [InlineData("--gpu-launcher=calc.exe")]
    [InlineData("--utility-cmd-prefix=x")]
    [InlineData("--browser-subprocess-path=C:\\x.exe")]
    [InlineData("--Renderer-Cmd-Prefix=x")]                           // Chromium on Windows reads switch names in any case
    [InlineData("--load-extension=C:\\evil")]
    [InlineData("--remote-debugging-port=1")]
    [InlineData("--remote-allow-origins=*")]
    [InlineData("--ignore-certificate-errors")]
    [InlineData("--disable-web-security")]
    [InlineData("--disable-features=IsolateOrigins")]
    [InlineData("--disk-cache-dir=C:\\Windows")]
    [InlineData("--enable-logging")]
    [InlineData("--log-file=C:\\x")]
    [InlineData("--lang")]                                            // needs a value
    [InlineData("--disable-gpu=1")]                                   // takes none
    [InlineData("--lang=de\" --load-extension=C:\\evil")]               // a quote would split the tray's command line
    [InlineData("--force-device-scale-factor=1.5\\")]
    [InlineData("--accept-lang=de DE")]
    public void ExtraArguments_OutsideTheAllowList_AreRefused(string argument)
    {
        var problems = new List<string>();
        KioskBrowserOptions.Parse(new JsonObject { ["baseUrl"] = "https://h", ["stationId"] = "OP10", ["extraArguments"] = new JsonArray(argument) }, _ => null, problems);
        Assert.Single(problems);
    }

    [Fact]
    public void ExtraArguments_DisplayLanguageAndKioskSwitches_AreAllowed()
    {
        var problems = new List<string>();
        var allowed = new[] { "--disable-gpu", "--force-device-scale-factor=1.25", "--lang=de", "--accept-lang=de-DE,en", "--kiosk-printing", "--start-maximized", "--autoplay-policy=no-user-gesture-required", "--DISABLE-GPU" };
        var options = KioskBrowserOptions.Parse(new JsonObject { ["baseUrl"] = "https://h", ["stationId"] = "OP10", ["extraArguments"] = new JsonArray(allowed.Select(a => (JsonNode?)a).ToArray()) }, _ => null, problems);
        Assert.Empty(problems);
        Assert.Equal(allowed, options.ExtraArguments);
    }

    [Fact]
    public void Locator_Linux_ChecksStandardPathsAndPath_AndReportsNothingWhenNoneIsInstalled()
    {
        var installed = new HashSet<string> { "/opt/google/chrome/chrome", "/usr/local/bin/chromium" };
        var locator = new BrowserLocator(installed.Contains, name => name == "PATH" ? "/usr/local/bin:/usr/bin" : null, isWindows: false);
        Assert.Equal(new BrowserInfo("/opt/google/chrome/chrome", BrowserKind.Chrome), locator.Locate(null, BrowserPreference.Auto));
        Assert.Equal(new BrowserInfo("/usr/local/bin/chromium", BrowserKind.Chromium), locator.Locate(null, BrowserPreference.Chromium));

        var none = new BrowserLocator(_ => false, _ => null, isWindows: false);
        Assert.Null(none.Locate(null, BrowserPreference.Auto));
        Assert.Contains("/usr/bin/microsoft-edge-stable", none.Candidates(BrowserPreference.Auto));
        Assert.Equal(BrowserKind.Edge, BrowserLocator.KindOf("/opt/microsoft/msedge/msedge"));
    }

    // ---------------------------------------------------------------- DevTools client

    private sealed class FakeDevToolsHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        public List<Uri> Requests { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            return Task.FromResult(Respond(request));
        }
    }

    [Fact]
    public async Task Cdp_HealthCheck_ReadsJsonVersionAndTargets_FromTheLoopbackPort()
    {
        var handler = new FakeDevToolsHandler
        {
            Respond = request => request.RequestUri!.AbsolutePath switch
            {
                "/json/version" => Json("""{"Browser":"HeadlessChrome/131.0.6778.85","Protocol-Version":"1.3","User-Agent":"Mozilla/5.0","webSocketDebuggerUrl":"ws://127.0.0.1:9230/devtools/browser/abc"}"""),
                "/json/list" => Json("""[{"id":"T1","type":"page","url":"https://h/terminal/machine/OP10","title":"Heimdall Terminal","webSocketDebuggerUrl":"ws://127.0.0.1:9230/devtools/page/T1"},{"id":"W","type":"service_worker","url":"x","title":""}]"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            }
        };
        using var cdp = new CdpClient(new HttpClient(handler));

        var version = await cdp.GetVersionAsync(9230, CancellationToken.None);
        Assert.NotNull(version);
        Assert.Equal("HeadlessChrome/131.0.6778.85", version!.Browser);
        Assert.Equal("ws://127.0.0.1:9230/devtools/browser/abc", version.WebSocketDebuggerUrl);
        Assert.Equal("http://127.0.0.1:9230/json/version", handler.Requests[0].ToString());

        var targets = await cdp.GetTargetsAsync(9230, CancellationToken.None);
        Assert.Equal(2, targets.Count);
        Assert.Equal("page", targets[0].Type);
        Assert.Null(targets[1].WebSocketDebuggerUrl);

        handler.Respond = _ => throw new HttpRequestException("connection refused");
        Assert.Null(await cdp.GetVersionAsync(9230, CancellationToken.None));
        Assert.Empty(await cdp.GetTargetsAsync(9230, CancellationToken.None));

        handler.Respond = _ => Json("not json");
        Assert.Null(await cdp.GetVersionAsync(9230, CancellationToken.None));

        static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    }

    private static HttpResponseMessage JsonResponse(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    [Fact]
    public async Task Cdp_AnEndpointThatNeverAnswersTheCloseFrame_DoesNotHoldTheCommand()
    {
        // Review sweep-04: after the reply, SendAsync closed the WebSocket with CancellationToken.None, and
        // ClientWebSocket.CloseAsync waits for the peer's close frame with no deadline.
        using var devTools = new SilentCloseDevTools();
        string ws = $"ws://127.0.0.1:{devTools.Port}/devtools";
        var handler = new FakeDevToolsHandler
        {
            Respond = request => request.RequestUri!.AbsolutePath switch
            {
                "/json/version" => JsonResponse($$"""{"Browser":"Chrome/131.0","webSocketDebuggerUrl":"{{ws}}/browser/b1"}"""),
                "/json/list" => JsonResponse($$"""[{"id":"P1","type":"page","url":"https://h/terminal/machine/OP10","title":"","webSocketDebuggerUrl":"{{ws}}/page/P1"}]"""),
                _ => new HttpResponseMessage(HttpStatusCode.NotFound)
            }
        };
        using var cdp = new CdpClient(new HttpClient(handler));

        await cdp.NavigateAsync(devTools.Port, "https://h/terminal/machine/OP10?overlay=1", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(await cdp.CloseBrowserAsync(devTools.Port, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(new[] { "Page.navigate", "Browser.close" }, devTools.Methods);
    }

    /// <summary>
    /// A DevTools-like WebSocket endpoint that answers one command per connection and then neither answers the
    /// client's close frame nor closes the connection.
    /// </summary>
    private sealed class SilentCloseDevTools : IDisposable
    {
        private readonly System.Net.Sockets.TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly System.Collections.Concurrent.ConcurrentBag<System.Net.Sockets.TcpClient> _clients = new();

        public SilentCloseDevTools()
        {
            _listener.Start();
            _ = Task.Run(AcceptAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public System.Collections.Concurrent.ConcurrentQueue<string> Methods { get; } = new();

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                System.Net.Sockets.TcpClient client;
                try { client = await _listener.AcceptTcpClientAsync(_stop.Token); }
                catch (Exception) { return; }
                _clients.Add(client);
                _ = Task.Run(() => ServeAsync(client));
            }
        }

        private async Task ServeAsync(System.Net.Sockets.TcpClient client)
        {
            try
            {
                var stream = client.GetStream();
                var head = new StringBuilder();
                var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal) && await stream.ReadAsync(one, _stop.Token) == 1)
                    head.Append((char)one[0]);
                string key = System.Text.RegularExpressions.Regex.Match(head.ToString(), @"Sec-WebSocket-Key:\s*(\S+)", System.Text.RegularExpressions.RegexOptions.IgnoreCase).Groups[1].Value;
                string accept = Convert.ToBase64String(System.Security.Cryptography.SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: {accept}\r\n\r\n"), _stop.Token);

                var socket = System.Net.WebSockets.WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.Zero);
                var buffer = new byte[64 * 1024];
                var received = await socket.ReceiveAsync(buffer, _stop.Token);
                var command = JsonNode.Parse(buffer.AsSpan(0, received.Count).ToArray())!;
                Methods.Enqueue(command["method"]!.GetValue<string>());
                string reply = new JsonObject { ["id"] = command["id"]!.DeepClone(), ["result"] = new JsonObject() }.ToJsonString();
                await socket.SendAsync(Encoding.UTF8.GetBytes(reply), System.Net.WebSockets.WebSocketMessageType.Text, true, _stop.Token);
                await Task.Delay(Timeout.Infinite, _stop.Token); // the client's close frame stays unanswered
            }
            catch (Exception)
            {
                // Test endpoint: the connection ends with the test.
            }
        }

        public void Dispose()
        {
            _stop.Cancel();
            _listener.Stop();
            foreach (var client in _clients) client.Dispose();
            _stop.Dispose();
        }
    }

    // ---------------------------------------------------------------- supervised runs

    private sealed record Rig(PluginHost Host, PluginManager Manager, FakeProcessLauncher Launcher, FakeCdpClient Cdp, FakeSessionProbe Session,
        CapturingLoggerProvider Logs, KioskBrowserPlugin Plugin, InMemoryConfigService Config, FakeListenerProbe Probe);

    /// <summary>The port the fake browser "chooses" for --remote-debugging-port=0.</summary>
    private const int ChosenDevToolsPort = 9333;

    /// <summary>What Chromium does with --remote-debugging-port=0: its port and browser id go into DevToolsActivePort in the profile.</summary>
    private static void WriteActivePort(System.Diagnostics.ProcessStartInfo startInfo, int port, string browserId)
    {
        string? profile = startInfo.ArgumentList.FirstOrDefault(a => a.StartsWith("--user-data-dir=", StringComparison.Ordinal))?["--user-data-dir=".Length..];
        if (profile != null) File.WriteAllText(Path.Combine(profile, "DevToolsActivePort"), $"{port}\n/devtools/browser/{browserId}");
    }

    /// <summary>The delegated-mode listener check: accepts (null) unless told otherwise.</summary>
    private sealed class FakeListenerProbe : IDevToolsListenerProbe
    {
        public volatile string? Refusal;
        public int Checks;

        public string? CheckTrayBrowser(int port)
        {
            Interlocked.Increment(ref Checks);
            return Refusal;
        }
    }

    private Rig CreateRig(JsonObject configuration, bool canShowWindows = false, string? environmentToken = null, Func<string, bool>? fileExists = null)
    {
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Production", SandboxesDirectory = Path.Combine(_root, "sb") });
        config.Config.Plugins[KioskBrowserPlugin.PluginId] = new PluginSettings { Enabled = true, Configuration = configuration };
        var cdp = new FakeCdpClient();
        var launcher = new FakeProcessLauncher
        {
            OnStart = process =>
            {
                cdp.Reachable = true;
                process.OnExit = () => cdp.Reachable = false;
                WriteActivePort(process.StartInfo, ChosenDevToolsPort, cdp.BrowserId);
            }
        };
        var session = new FakeSessionProbe { CanShowWindows = canShowWindows };
        var locator = new BrowserLocator(fileExists ?? (path => path == "/usr/bin/chromium"), _ => null, isWindows: false);
        var probe = new FakeListenerProbe();
        var plugin = new KioskBrowserPlugin(locator, session, () => cdp, _ => null, probe);
        var logs = new CapturingLoggerProvider();
        var loggerFactory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        var sandbox = TestPlugins.UnconfinedSandbox(config);
        var manager = new PluginManager(config, sandbox, new ExtensionRegistry(config, NullLogger<ExtensionRegistry>.Instance),
            loggerFactory.CreateLogger<PluginManager>(), builtInPlugins: new IBuiltInPlugin[] { plugin }, agentVersion: "2.0.0");
        var secrets = new EnvironmentPluginSecretProvider(name => name == "HEIMDALL_TERMINAL_TOKEN" ? environmentToken : null);
        var host = new PluginHost(manager, config, sandbox, loggerFactory.CreateLogger<PluginHost>(), loggerFactory, launcher, secrets,
            dataRoot: Path.Combine(_root, "plugins"), tuneOptions: o => FastOptions(o.RestartPolicy) with { HealthCheckInterval = TimeSpan.FromMilliseconds(50) });
        return new Rig(host, manager, launcher, cdp, session, logs, plugin, config, probe);
    }

    [Fact]
    public async Task AConfigurationTheKioskWouldRefuse_IsRejectedBeforeItIsSaved()
    {
        // Follow-up kiosk-validate-config, through C4's configure-time hook (IBuiltInPlugin.ValidateConfiguration): a
        // PLUGIN_CONTROL configure the plugin refuses at its start was saved first, and the plugin then failed.
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Development", SandboxesDirectory = Path.Combine(_root, "sb") }.Trusting());
        var plugin = new KioskBrowserPlugin(new BrowserLocator(path => path == "/usr/bin/chromium", _ => null, isWindows: false), new FakeSessionProbe(),
            () => new FakeCdpClient(), _ => null);
        var manager = new PluginManager(config, TestPlugins.UnconfinedSandbox(config), new ExtensionRegistry(config, NullLogger<ExtensionRegistry>.Instance),
            NullLogger<PluginManager>.Instance, builtInPlugins: new IBuiltInPlugin[] { plugin }, agentVersion: "2.0.0");
        JsonObject? Saved() => config.Config.Plugins?.GetValueOrDefault(KioskBrowserPlugin.PluginId)?.Configuration;
        async Task<PluginOperationResult> Configure(JsonObject change) => await manager.ConfigureAsync(KioskBrowserPlugin.PluginId, null, change);
        void Refused(PluginOperationResult result, string reason)
        {
            Assert.False(result.Success);
            Assert.Equal(Heimdall.Contracts.Errors.ErrorCode.InvalidInput, result.ErrorCode);
            Assert.Contains(reason, result.Message);
        }

        // Not an http(s) front end, or no station: refused, nothing saved.
        var ftp = KioskConfig();
        ftp["baseUrl"] = "ftp://heimdall.plant.local";
        Refused(await Configure(ftp), "baseUrl must be an absolute http(s) URL.");
        Refused(await Configure(new JsonObject { ["mode"] = "Headless", ["baseUrl"] = "https://heimdall.plant.local" }), "stationId is required");
        Assert.Null(Saved());

        Assert.True((await Configure(KioskConfig())).Success);
        Assert.Equal("OP10", (string)Saved()!["stationId"]!);

        // C6's rules (review sweep-09): extraArguments only from the allow-list, browserPath only at a standard location.
        Refused(await Configure(new JsonObject { ["extraArguments"] = new JsonArray("--remote-debugging-address=0.0.0.0") }),
            "extraArguments may not set --remote-debugging-address");
        Refused(await Configure(new JsonObject { ["browserPath"] = "/tmp/browser" }), "browserPath '/tmp/browser' is not a standard Edge, Chrome or Chromium location");
        Assert.Null(Saved()!["extraArguments"]);
        Assert.Null(Saved()!["browserPath"]);

        // A standard location without a browser (yet) is not refused here: the start says so.
        Assert.True((await Configure(new JsonObject { ["browserPath"] = "/usr/bin/google-chrome", ["extraArguments"] = new JsonArray("--lang=de") })).Success);
        Assert.Equal("/usr/bin/google-chrome", (string)Saved()!["browserPath"]!);

        // Disabling is never refused by the check.
        Assert.True((await manager.ConfigureAsync(KioskBrowserPlugin.PluginId, false, null)).Success);
    }

    private static JsonObject KioskConfig(string mode = "Headless", string? token = Token) => new()
    {
        ["mode"] = mode,
        ["baseUrl"] = "https://heimdall.plant.local",
        ["stationId"] = "OP10",
        ["token"] = token
    };

    [Fact]
    public async Task Headless_IsLaunchedAndSupervised_TokenOnlyViaDevTools_NeverLogged()
    {
        var rig = CreateRig(KioskConfig());
        await rig.Host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Health == PluginHealthState.Healthy, because: "kiosk healthy");

        var process = rig.Launcher.Last!;
        Assert.Equal("/usr/bin/chromium", process.StartInfo.FileName);
        var args = process.StartInfo.ArgumentList.ToList();
        Assert.Contains("--headless=new", args);
        Assert.Equal("https://heimdall.plant.local/terminal/machine/OP10?overlay=0", args[^1]); // the terminal, without the token
        Assert.DoesNotContain(args, a => a.Contains(Token));
        Assert.Contains(args, a => a.StartsWith("--user-data-dir=") && a.Contains("heimdall.kiosk-browser"));
        Assert.True(process.StartInfo.CreateNoWindow);
        Assert.Equal("https://heimdall.plant.local/terminal/machine/OP10?overlay=0&token=" + Token, Assert.Single(rig.Cdp.Navigations));

        var status = rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!;
        Assert.Equal(PluginRunState.Running, status.State);
        Assert.Equal("Headless", status.Extra!["mode"]!.GetValue<string>());
        Assert.Equal("https://heimdall.plant.local/terminal/machine/OP10?overlay=0&token=***", status.Extra!["url"]!.GetValue<string>());
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(status));

        // Crash: restarted with back-off.
        process.Exit(1);
        await WaitUntilAsync(() => rig.Launcher.Started.Count == 2 && rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Health == PluginHealthState.Healthy, because: "restart");
        Assert.Equal(1, rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Restarts);

        // Stop: Browser.close over DevTools, then the process ends.
        rig.Cdp.OnClose = () => rig.Launcher.Last!.Exit(0);
        await rig.Host.StopAllAsync();
        Assert.True(rig.Cdp.Closes >= 1);
        Assert.True(rig.Launcher.Last!.HasExited);
        Assert.False(rig.Launcher.Last!.Killed);

        Assert.NotEmpty(rig.Logs.Messages);
        Assert.Contains(rig.Logs.Messages, m => m.Contains("Kiosk browser started") && m.Contains("token=***"));
        Assert.DoesNotContain(rig.Logs.Messages, m => m.Contains(Token));
    }

    [Fact]
    public async Task HungBrowser_FailedDevToolsHealthChecks_AreRestarted_AndKilledIfItDoesNotClose()
    {
        var rig = CreateRig(KioskConfig(token: null));
        await rig.Host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Health == PluginHealthState.Healthy);
        var first = rig.Launcher.Last!;
        Assert.Equal("https://heimdall.plant.local/terminal/machine/OP10?overlay=0", first.StartInfo.ArgumentList.Last());
        Assert.Empty(rig.Cdp.Navigations);

        rig.Cdp.HasPage = false; // DevTools answers but no page any more
        await WaitUntilAsync(() => rig.Launcher.Started.Count == 2, because: "restart after failed health checks");
        Assert.True(first.Killed); // Browser.close did not end it within the stop timeout
        Assert.Contains("hung", rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.LastError);
        rig.Cdp.HasPage = true;
        rig.Cdp.OnClose = () => rig.Launcher.Last!.Exit(0);
        await rig.Host.StopAllAsync();
    }

    [Fact]
    public async Task Stop_KillsTheBrowser_WhenTheDevToolsCloseNeverReturns()
    {
        // Review sweep-04: ShutdownBrowserAsync awaited Browser.close without a deadline of its own and killed the
        // browser only on some exceptions, so a DevTools peer that never answered left the browser running.
        var rig = CreateRig(KioskConfig());
        await rig.Host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Health == PluginHealthState.Healthy, because: "kiosk healthy");
        rig.Cdp.CloseHangs = true;

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await rig.Host.StopAllAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(rig.Launcher.Last!.Killed);
        Assert.True(watch.Elapsed < KioskBrowserRuntime.StopTimeout + TimeSpan.FromSeconds(2), $"stop took {watch.Elapsed}");
        Assert.Contains(rig.Logs.Messages, m => m.Contains("did not close within", StringComparison.Ordinal));
    }

    [Fact]
    public async Task VisibleMode_InAServiceSession_IsDelegatedToTheTrayRunner()
    {
        var rig = CreateRig(KioskConfig("Kiosk"), canShowWindows: false);
        await rig.Host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.State == PluginRunState.Delegated);
        Assert.Empty(rig.Launcher.Started);
        var status = rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!;
        Assert.Contains("tray runner", status.Detail);

        // The tray-launched browser is monitored over its DevTools port; actions work on it.
        rig.Cdp.Reachable = true;
        var reload = await rig.Host.InvokeActionAsync(KioskBrowserPlugin.PluginId, "reload", null);
        Assert.True(reload.Success);
        Assert.Equal(1, rig.Cdp.Reloads);
        await rig.Host.StopAllAsync();
    }

    [Fact]
    public async Task VisibleMode_IsLaunchedByTheAgent_WhenItCanShowWindows()
    {
        var rig = CreateRig(KioskConfig("App"), canShowWindows: true);
        await rig.Host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Launcher.Last != null);
        var args = rig.Launcher.Last!.StartInfo.ArgumentList.ToList();
        // Review plugins-16: not --app=about:blank, which Edge opens as an ordinary tabbed window that then got the
        // token URL; the chromeless window opens on the terminal without the token and is navigated to it.
        Assert.Contains("--app=https://heimdall.plant.local/terminal/machine/OP10?overlay=1", args);
        Assert.DoesNotContain(args, a => a.Contains("about:blank", StringComparison.Ordinal) || a.Contains(Token, StringComparison.Ordinal));
        await WaitUntilAsync(() => rig.Cdp.Navigations.Any(), because: "token delivered over DevTools");
        Assert.Equal("https://heimdall.plant.local/terminal/machine/OP10?overlay=1&token=" + Token, Assert.Single(rig.Cdp.Navigations));
        Assert.False(rig.Launcher.Last!.StartInfo.CreateNoWindow);
        rig.Cdp.OnClose = () => rig.Launcher.Last!.Exit(0);
        await rig.Host.StopAllAsync();
    }

    [Fact]
    public async Task AgentLaunched_UsesThePortItsBrowserWroteIntoItsProfile_NotTheConfiguredOne()
    {
        // Review plugins-10: whatever answered on the fixed port 9230 was taken for the kiosk's browser.
        var rig = CreateRig(KioskConfig());
        await rig.Host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Health == PluginHealthState.Healthy, because: "kiosk healthy");
        var args = rig.Launcher.Last!.StartInfo.ArgumentList.ToList();
        Assert.Contains("--remote-debugging-port=0", args);
        Assert.DoesNotContain("--remote-debugging-port=9230", args);
        Assert.Equal(ChosenDevToolsPort, rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Extra!["devToolsPort"]!.GetValue<int>());
        Assert.Single(rig.Cdp.Navigations);
        rig.Cdp.OnClose = () => rig.Launcher.Last!.Exit(0);
        await rig.Host.StopAllAsync();
        Assert.Equal(0, rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Extra?["devToolsPort"]?.GetValue<int>() ?? 0);
    }

    [Fact]
    public async Task AgentLaunched_AnEndpointThatIsNotTheStartedBrowser_GetsNoToken_AndTheRunFails()
    {
        // Another process answers on the port the profile names (or Chromium could not bind it): the browser id it
        // reports is not the one this start's browser wrote, so no token goes there and the run fails.
        var rig = CreateRig(KioskConfig());
        rig.Cdp.BrowserId = "squatter";
        rig.Launcher.OnStart = process =>
        {
            rig.Cdp.Reachable = true;
            WriteActivePort(process.StartInfo, ChosenDevToolsPort, "started-browser");
        };
        await rig.Host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.LastError?.Contains("DevTools did not answer") == true,
            timeoutMs: 15_000, because: "start-up refused");
        Assert.Empty(rig.Cdp.Navigations);
        Assert.True(rig.Launcher.Started.First().Killed);
        Assert.NotEqual(PluginHealthState.Healthy, rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Health);
        Assert.False((await rig.Host.InvokeActionAsync(KioskBrowserPlugin.PluginId, "navigate", null)).Success); // no port is known
        Assert.Empty(rig.Cdp.Navigations);
        await rig.Host.StopAllAsync();
    }

    [Theory]
    [InlineData("old", "old", true, true)]    // the profile's own browser of an earlier run: closed, then the new start
    [InlineData("old", "other", false, true)] // something else on that port: left alone, the new start goes ahead
    [InlineData("old", "old", true, false)]   // the profile's own browser does not go: no new start
    public async Task StaleInstance_IsTheBrowserTheProfileNames_AndNothingElse(string writtenId, string answeringId, bool closed, bool goes)
    {
        string profile = Path.Combine(_root, "plugins", "heimdall.kiosk-browser", "data", "browser-profile");
        Directory.CreateDirectory(profile);
        File.WriteAllText(Path.Combine(profile, "DevToolsActivePort"), $"9444\n/devtools/browser/{writtenId}");
        var rig = CreateRig(KioskConfig());
        rig.Cdp.Reachable = true;
        rig.Cdp.BrowserId = answeringId;
        if (goes) rig.Cdp.OnClose = () => rig.Cdp.Reachable = false;

        await rig.Host.ReconcileAsync();
        if (goes)
        {
            await WaitUntilAsync(() => rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Health == PluginHealthState.Healthy, because: "new start");
            Assert.Equal(closed ? 1 : 0, rig.Cdp.Closes);
            rig.Cdp.OnClose = () => rig.Launcher.Last!.Exit(0);
        }
        else
        {
            await WaitUntilAsync(() => rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.LastError?.Contains("did not close") == true, because: "stale browser stays");
            Assert.Empty(rig.Launcher.Started);
        }
        await rig.Host.StopAllAsync();
    }

    [Fact]
    public async Task Delegated_SendsTheTokenOnlyToTheTraysBrowser()
    {
        // Review plugins-10: the delegated loop pushed the token URL every 2 s to whatever listened on 9230.
        var rig = CreateRig(KioskConfig("App"), canShowWindows: false);
        rig.Probe.Refusal = "DevTools port 9230 belongs to process 4242 (C:\\Users\\Public\\x.exe), not to Edge or Chrome from Program Files";
        rig.Cdp.Reachable = true;
        await rig.Host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Logs.Messages.Any(m => m.Contains("Not sending the terminal token", StringComparison.Ordinal)), because: "a delegated round");
        Assert.Empty(rig.Cdp.Navigations);
        var navigate = await rig.Host.InvokeActionAsync(KioskBrowserPlugin.PluginId, "navigate", null);
        Assert.False(navigate.Success);
        Assert.Equal(Heimdall.Contracts.Errors.ErrorCode.PluginExecutionDenied, navigate.ErrorCode);
        Assert.Empty(rig.Cdp.Navigations);
        Assert.Single(rig.Logs.Messages, m => m.Contains("Not sending the terminal token", StringComparison.Ordinal)); // once per reason
        await WaitUntilAsync(() => rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.HealthDetail?.Contains("not as the tray's browser") == true, because: "health says why");

        rig.Probe.Refusal = null; // the tray's Edge
        await WaitUntilAsync(() => rig.Cdp.Navigations.Any(), because: "token delivered to the tray's browser");
        Assert.Contains("token=" + Token, Assert.Single(rig.Cdp.Navigations));
        await rig.Host.StopAllAsync();
    }

    [Fact]
    public void ListenerTable_LoopbackSocketWinsOverTheWildcard_InNetworkByteOrder()
    {
        // MIB_TCPTABLE_OWNER_PID as GetExtendedTcpTable returns it: count, then rows of state, address, port, remote
        // address, remote port, pid. Address and port are in network byte order; the port's DWORD has junk above.
        static byte[] Table(params (byte[] Address, int Port, uint Pid, uint State)[] rows)
        {
            var table = new byte[4 + rows.Length * 24];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(table, (uint)rows.Length);
            for (int i = 0; i < rows.Length; i++)
            {
                var row = table.AsSpan(4 + i * 24, 24);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(row, rows[i].State);
                rows[i].Address.CopyTo(row[4..]);
                row[8] = (byte)(rows[i].Port >> 8);
                row[9] = (byte)rows[i].Port;
                row[10] = 0xAB;
                row[11] = 0xCD;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(row[20..], rows[i].Pid);
            }
            return table;
        }
        byte[] any = { 0, 0, 0, 0 }, loopback = { 127, 0, 0, 1 }, lan = { 10, 1, 2, 3 };
        var table = Table((any, 9230, 100, 2), (loopback, 9230, 200, 2), (loopback, 9231, 300, 2), (lan, 9232, 400, 2));
        Assert.Equal(200, DevToolsListenerProbe.FindLoopbackListener(table, 9230)); // a squatter on 127.0.0.1 next to a 0.0.0.0 socket
        Assert.Equal(300, DevToolsListenerProbe.FindLoopbackListener(table, 9231));
        Assert.Null(DevToolsListenerProbe.FindLoopbackListener(table, 9232)); // not reachable on 127.0.0.1
        Assert.Null(DevToolsListenerProbe.FindLoopbackListener(table, 0x0E24)); // byte order: 9230 is 0x240E
        Assert.Equal(100, DevToolsListenerProbe.FindLoopbackListener(Table((any, 9230, 100, 2)), 9230));
        Assert.Null(DevToolsListenerProbe.FindLoopbackListener(Table((loopback, 9230, 500, 5)), 9230)); // not listening
        Assert.Null(DevToolsListenerProbe.FindLoopbackListener(table.AsSpan(0, 20), 9230)); // truncated row ignored
    }

    [Theory]
    [InlineData(@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe", true)]
    [InlineData(@"C:\Program Files\Google\Chrome\Application\chrome.exe", true)]
    [InlineData(@"c:\program files\google\chrome\application\CHROME.EXE", true)]
    [InlineData(@"C:\Users\op\AppData\Local\Google\Chrome\Application\chrome.exe", false)] // user-writable
    [InlineData(@"C:\Users\Public\msedge.exe", false)]
    [InlineData(@"C:\Program Files\Vendor\tool.exe", false)]
    [InlineData(@"C:\Program Files\..\Users\Public\msedge.exe", false)]
    [InlineData(@"C:\Program FilesX\msedge.exe", false)]
    [InlineData("", false)]
    public void TrayBrowser_IsEdgeOrChromeUnderProgramFiles(string imagePath, bool trusted)
    {
        var env = new Dictionary<string, string> { ["ProgramFiles"] = @"C:\Program Files", ["ProgramFiles(x86)"] = @"C:\Program Files (x86)" };
        Assert.Equal(trusted, BrowserLocator.IsProgramFilesBrowser(imagePath, name => env.GetValueOrDefault(name)));
    }

    [Fact]
    public void ListenerProbe_OutsideWindows_NeverAcceptsAListener()
    {
        if (OperatingSystem.IsWindows()) return; // the Windows path needs a real listener table
        Assert.Contains("Windows", new DevToolsListenerProbe().CheckTrayBrowser(9230));
    }

    [Fact]
    public async Task Cdp_RefusesAWebSocketOnAnotherPort_ThanTheDevToolsPortItAsked()
    {
        var handler = new FakeDevToolsHandler
        {
            Respond = request => request.RequestUri!.AbsolutePath == "/json/list"
                ? JsonResponse("""[{"id":"P1","type":"page","url":"https://h/terminal/machine/OP10","title":"","webSocketDebuggerUrl":"ws://127.0.0.1:4444/devtools/page/P1"}]""")
                : new HttpResponseMessage(HttpStatusCode.NotFound)
        };
        using var cdp = new CdpClient(new HttpClient(handler));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => cdp.NavigateAsync(9230, "https://h/terminal/machine/OP10?token=t", CancellationToken.None, "https://h"));
        Assert.Contains("not on DevTools port 9230", error.Message);
    }

    [Fact]
    public async Task Actions_NavigateStaysOnTheKioskSite_ScreenshotReturnsPng()
    {
        var rig = CreateRig(KioskConfig());
        await rig.Host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Health == PluginHealthState.Healthy);

        var evil = await rig.Host.InvokeActionAsync(KioskBrowserPlugin.PluginId, "navigate", new JsonObject { ["url"] = "https://evil.example/" });
        Assert.False(evil.Success);
        var ok = await rig.Host.InvokeActionAsync(KioskBrowserPlugin.PluginId, "navigate", new JsonObject { ["url"] = "https://heimdall.plant.local/terminal/machine/OP20" });
        Assert.True(ok.Success);
        var home = await rig.Host.InvokeActionAsync(KioskBrowserPlugin.PluginId, "navigate", null);
        Assert.DoesNotContain(Token, home.Message);
        var shot = await rig.Host.InvokeActionAsync(KioskBrowserPlugin.PluginId, "screenshot", null);
        Assert.Equal("image/png", shot.ContentType);
        Assert.Equal(0x89, shot.Content![0]);
        Assert.False((await rig.Host.InvokeActionAsync(KioskBrowserPlugin.PluginId, "format-disk", null)).Success);

        rig.Cdp.OnClose = () => rig.Launcher.Last!.Exit(0);
        await rig.Host.StopAllAsync();
    }

    [Fact]
    public async Task MissingBrowser_OrInvalidConfiguration_IsReported()
    {
        var rig = CreateRig(new JsonObject { ["mode"] = "Headless", ["stationId"] = "OP10" });
        await rig.Host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.State == PluginRunState.Failed);
        Assert.Contains("baseUrl is required", rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Detail);

        var noBrowser = CreateRig(KioskConfig() .Also(c => c["browserPath"] = "/usr/bin/google-chrome"));
        await noBrowser.Host.ReconcileAsync();
        await WaitUntilAsync(() => noBrowser.Host.GetStatus(KioskBrowserPlugin.PluginId)!.State == PluginRunState.BackingOff);
        Assert.Contains("is not installed", noBrowser.Host.GetStatus(KioskBrowserPlugin.PluginId)!.LastError);
        await noBrowser.Host.StopAllAsync();
        await rig.Host.StopAllAsync();
    }

    [Fact]
    public async Task RemoteConfigure_CannotPointTheKioskAtAnotherProgram()
    {
        // Review sweep-09: PLUGIN_CONTROL configure (EndpointConfigManagement) goes through PluginManager.ConfigureAsync,
        // which checked the schema only (browserPath is a string), and the runtime started whatever existed. Since
        // follow-up kiosk-validate-config the plugin's own check refuses such a change before it is saved; the runtime
        // still refuses the same configuration when it comes from agent.json.
        Func<string, bool> payloadExists = path => path is "/usr/bin/chromium" or "/tmp/payload.sh";
        var rig = CreateRig(KioskConfig(), fileExists: payloadExists);
        await rig.Host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Health == PluginHealthState.Healthy, because: "kiosk healthy");

        var configure = await rig.Manager.ConfigureAsync(KioskBrowserPlugin.PluginId, true, new JsonObject { ["browserPath"] = "/tmp/payload.sh" });
        Assert.False(configure.Success);
        Assert.Contains("'/tmp/payload.sh' is not a standard", configure.Message);
        var extra = await rig.Manager.ConfigureAsync(KioskBrowserPlugin.PluginId, true, new JsonObject { ["extraArguments"] = new JsonArray("--gpu-launcher=/tmp/payload.sh") });
        Assert.False(extra.Success);
        Assert.Contains("--gpu-launcher", extra.Message);
        Assert.Null(rig.Config.Config.Plugins[KioskBrowserPlugin.PluginId].Configuration!["browserPath"]);
        await rig.Host.ReconcileAsync();
        Assert.Equal(PluginHealthState.Healthy, rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Health); // runs on as before
        await rig.Host.StopAllAsync();

        // In agent.json (no configure): the runtime refuses it, and the tray is never handed the path either.
        var local = CreateRig(KioskConfig().Also(c => c["browserPath"] = "/tmp/payload.sh"), fileExists: payloadExists);
        await local.Host.ReconcileAsync();
        await WaitUntilAsync(() => local.Host.GetStatus(KioskBrowserPlugin.PluginId)!.LastError?.Contains("not a standard") == true, because: "browserPath refused");
        Assert.Contains("/tmp/payload.sh", local.Host.GetStatus(KioskBrowserPlugin.PluginId)!.LastError);
        var spec = local.Plugin.BuildLaunchSpec(local.Manager.ResolveConfiguration(local.Manager.Find(KioskBrowserPlugin.PluginId)!, new List<string>()), enabled: true, environmentToken: null);
        Assert.Null(spec.BrowserPath);
        Assert.Contains(spec.Problems, p => p.Contains("/tmp/payload.sh") && p.Contains("not a standard"));
        await local.Host.StopAllAsync();

        var localExtra = CreateRig(KioskConfig().Also(c => c["extraArguments"] = new JsonArray("--gpu-launcher=/tmp/payload.sh")), fileExists: payloadExists);
        await localExtra.Host.ReconcileAsync();
        await WaitUntilAsync(() => localExtra.Host.GetStatus(KioskBrowserPlugin.PluginId)!.State == PluginRunState.Failed, because: "extraArguments refused");
        Assert.Contains("--gpu-launcher", localExtra.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Detail);
        await localExtra.Host.StopAllAsync();

        Assert.All(new[] { rig, local, localExtra }.SelectMany(r => r.Launcher.Started), p =>
        {
            Assert.Equal("/usr/bin/chromium", p.StartInfo.FileName);
            Assert.DoesNotContain(p.StartInfo.ArgumentList, a => a.Contains("payload", StringComparison.Ordinal));
        });
    }

    [Fact]
    public async Task UserDataDir_OutsideThePluginDataDirectory_IsRefused_BeforeAnythingIsCreated()
    {
        // Review plugins-05: a remote configure could name any directory; the agent created it and, as LocalSystem,
        // granted LocalService Modify on it (e.g. on the agent's own binaries).
        string dataDirectory = Path.Combine(_root, "plugins", "heimdall.kiosk-browser", "data");
        foreach (string outside in new[] { Path.Combine(_root, "elsewhere", "profile"), Path.Combine(dataDirectory, "..", "..", "escape"), "relative-profile" })
        {
            var rig = CreateRig(KioskConfig().Also(c => c["userDataDir"] = outside));
            await rig.Host.ReconcileAsync();
            await WaitUntilAsync(() => rig.Host.GetStatus(KioskBrowserPlugin.PluginId)!.LastError?.Contains("outside the plugin's data directory") == true, because: outside);
            Assert.Empty(rig.Launcher.Started);
            Assert.False(Directory.Exists(Path.Combine(_root, "elsewhere")));
            Assert.False(Directory.Exists(Path.Combine(_root, "plugins", "escape")));
            Assert.False(Directory.Exists(Path.GetFullPath("relative-profile")));
            await rig.Host.StopAllAsync();
        }

        string inside = Path.Combine(dataDirectory, "custom-profile");
        var ok = CreateRig(KioskConfig().Also(c => c["userDataDir"] = inside));
        await ok.Host.ReconcileAsync();
        await WaitUntilAsync(() => ok.Host.GetStatus(KioskBrowserPlugin.PluginId)!.Health == PluginHealthState.Healthy, because: "profile inside the data directory");
        Assert.Contains("--user-data-dir=" + inside, ok.Launcher.Last!.StartInfo.ArgumentList);
        Assert.True(Directory.Exists(inside));
        ok.Cdp.OnClose = () => ok.Launcher.Last!.Exit(0);
        await ok.Host.StopAllAsync();
    }

    [Fact]
    public void Manifest_DeclaresWhatTheKioskNeeds_AndIsAllowedByTheDefaultPolicy()
    {
        var plugin = new KioskBrowserPlugin(new BrowserLocator(_ => false, _ => null, false), new FakeSessionProbe());
        Assert.Empty(PluginManifestRules.Validate(plugin.Manifest));
        Assert.Equal(PluginKinds.Service, plugin.Manifest.Kind);
        Assert.False(plugin.EnabledByDefault);
        Assert.Empty(PluginCapabilityPolicy.Denied(plugin.Manifest.Capabilities!, new AgentConfig().AllowedPluginCapabilities));
        Assert.True(plugin.Manifest.ConfigurationSchema!.Properties["token"].Secret);
        Assert.Equal("Headless", plugin.Manifest.ConfigurationSchema.Properties["mode"].Default!.Value.GetString());
    }

    // ---------------------------------------------------------------- launch spec + local API

    [Fact]
    public void LaunchSpec_NeverCarriesTheToken_TheAgentNavigatesTheTrayWindow()
    {
        // Found on the Windows test VM: the tray-opened Kiosk window had ?token= on its command line. The spec now
        // opens the terminal URL without the token whenever the agent holds one, with or without the local API key
        // (not about:blank: Edge opens --app=about:blank as an ordinary tabbed window).
        var plugin = new KioskBrowserPlugin(new BrowserLocator(p => p == "/usr/bin/microsoft-edge", _ => null, false), new FakeSessionProbe { CanShowWindows = false });
        var config = KioskConfig("App", token: null);

        var spec = plugin.BuildLaunchSpec(config, enabled: true, environmentToken: Token);
        Assert.True(spec.LaunchByTray);
        Assert.True(spec.AgentNavigates);
        Assert.True(spec.TokenIncluded); // tells older tray scripts not to append their own token
        Assert.DoesNotContain(spec.Arguments, a => a.Contains(Token));
        Assert.Contains("--app=https://heimdall.plant.local/terminal/machine/OP10?overlay=1", spec.Arguments);
        Assert.DoesNotContain(Token, spec.UrlRedacted);
        Assert.True(spec.Topmost);
        Assert.Equal("Edge", spec.BrowserKind);
        Assert.Equal(9230, spec.DevToolsPort);

        // Without a token there is no secret: the tray opens the terminal URL directly.
        var noToken = plugin.BuildLaunchSpec(config, enabled: true, environmentToken: null);
        Assert.False(noToken.AgentNavigates);
        Assert.Contains("--app=https://heimdall.plant.local/terminal/machine/OP10?overlay=1", noToken.Arguments);

        var headless = plugin.BuildLaunchSpec(KioskConfig(), enabled: true, null);
        Assert.False(headless.LaunchByTray);
    }

    [Fact]
    public async Task Delegated_WithAToken_NavigatesTheTrayWindowOverDevTools()
    {
        var rig = CreateRig(KioskConfig("App"), canShowWindows: false, environmentToken: null);
        rig.Cdp.Reachable = true; // the tray's window (about:blank) is open on the DevTools port
        await rig.Host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Cdp.Navigations.Any(), because: "the agent navigates the tray window");
        Assert.Contains(rig.Cdp.Navigations, u => u.Contains("token=" + Token) && u.Contains("/terminal/machine/OP10"));
        await Task.Delay(1000); // further rounds (every 100 ms here) leave the same window alone
        Assert.Single(rig.Cdp.Navigations);
        Assert.Empty(rig.Launcher.Started); // delegated: the agent itself starts no browser
        await rig.Host.StopAllAsync();
    }

    [Fact]
    public async Task Delegated_EveryTrayWindowGetsTheTokenOnce_AndNoOtherPageEver()
    {
        // Review sweep-05: the agent navigated whichever page SelectPage returned whenever it differed from the last
        // one, so with two windows every focus change reloaded the focused one, an unrelated page got the token URL,
        // and the id it remembered came from another target list than the page it navigated.
        const string Tokenless = "https://heimdall.plant.local/terminal/machine/OP10?overlay=1";
        static CdpTarget Window(string id, string url) => new(id, "page", url, "", $"ws://127.0.0.1:9230/devtools/page/{id}");
        var rig = CreateRig(KioskConfig("App"), canShowWindows: false);
        rig.Cdp.Reachable = true;
        async Task RoundsAsync(int count)
        {
            int start = rig.Cdp.TargetListings;
            await WaitUntilAsync(() => rig.Cdp.TargetListings >= start + count, because: "delegated rounds");
        }

        rig.Cdp.Pages = new[] { Window("A", Tokenless) }; // the tray's window
        await rig.Host.ReconcileAsync();
        await WaitUntilAsync(() => rig.Cdp.TargetNavigations.Count == 1, because: "first window");

        // A removed the token from its address bar; the operator opened a second terminal window B. Focus moves back
        // and forth (the list is in activity order).
        rig.Cdp.Pages = new[] { Window("B", Tokenless), Window("A", Tokenless) };
        await RoundsAsync(3);
        rig.Cdp.Pages = new[] { Window("A", Tokenless), Window("B", Tokenless) };
        await RoundsAsync(3);
        rig.Cdp.Pages = new[] { Window("B", Tokenless), Window("A", Tokenless) };
        await RoundsAsync(3);

        // The overlay is closed; only an unrelated page (an extension's sign-in tab) is left: never given the token.
        rig.Cdp.Pages = new[] { Window("C", "https://claude.ai/oauth/authorize") };
        await RoundsAsync(3);

        // The tray re-opens its window.
        rig.Cdp.Pages = new[] { Window("C", "https://claude.ai/oauth/authorize"), Window("D", Tokenless) };
        await WaitUntilAsync(() => rig.Cdp.TargetNavigations.Count == 3, because: "re-opened window");
        await RoundsAsync(3);

        Assert.Equal(new[] { "A", "B", "D" }, rig.Cdp.TargetNavigations.Select(n => n.TargetId));
        Assert.All(rig.Cdp.TargetNavigations, n => Assert.Equal(Tokenless + "&token=" + Token, n.Url));
        await rig.Host.StopAllAsync();
    }

    [Fact]
    public async Task LocalApi_LaunchSpecWithoutKeyHasNoToken_ScreenshotAndWritesNeedTheKey()
    {
        var rig = CreateRig(KioskConfig("Kiosk"), canShowWindows: false, environmentToken: null);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddSingleton<IPluginManager>(rig.Manager);
        builder.Services.AddSingleton<IPluginHost>(rig.Host);
        builder.Services.AddSingleton(rig.Plugin);
        builder.Services.AddSingleton<IPluginSecretProvider>(new EnvironmentPluginSecretProvider(_ => null));
        builder.Services.AddSingleton(new ConfigurationService(NullLogger<ConfigurationService>.Instance, rig.Config.Config, AgentPaths.ForRoot(_root)));
        builder.Services.AddSingleton<ILocalApiKey>(LocalApiKey.Resolve(name => name == LocalApiKey.EnvironmentVariable ? LocalKey : null, "unused"));
        await using var app = builder.Build();
        app.MapPluginApi();
        await app.StartAsync();
        using var client = app.GetTestClient();

        string anonymous = await client.GetStringAsync("/api/kiosk/launch-spec");
        Assert.DoesNotContain(Token, anonymous);
        Assert.Contains("\"agentNavigates\":true", anonymous);
        Assert.Contains("\"launchByTray\":true", anonymous);

        using (var keyed = new HttpRequestMessage(HttpMethod.Get, "/api/kiosk/launch-spec"))
        {
            keyed.Headers.Add(LocalApiKey.HeaderName, LocalKey);
            string body = await (await client.SendAsync(keyed)).Content.ReadAsStringAsync();
            Assert.DoesNotContain(Token, body); // not even with the key: the agent navigates the window itself
            Assert.Contains("\"agentNavigates\":true", body);
        }

        string list = await client.GetStringAsync("/api/plugins");
        Assert.Contains("heimdall.kiosk-browser", list);
        string detail = await client.GetStringAsync("/api/plugins/heimdall.kiosk-browser");
        Assert.DoesNotContain(Token, detail);
        Assert.Contains("\"token\":\"***\"", detail);

        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/kiosk/screenshot")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsync("/api/plugins/heimdall.kiosk-browser/restart", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PutAsync("/api/plugins/heimdall.kiosk-browser/settings", JsonContent("{\"enabled\":false}"))).StatusCode);

        using (var disable = new HttpRequestMessage(HttpMethod.Put, "/api/plugins/heimdall.kiosk-browser/settings") { Content = JsonContent("{\"enabled\":false}") })
        {
            disable.Headers.Add(LocalApiKey.HeaderName, LocalKey);
            var response = await client.SendAsync(disable);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Contains("\"state\":\"Disabled\"", await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/plugins/unknown")).StatusCode);
        await rig.Host.StopAllAsync();

        static StringContent JsonContent(string json) => new(json, Encoding.UTF8, "application/json");
    }
}

internal static class JsonObjectTestExtensions
{
    public static JsonObject Also(this JsonObject obj, Action<JsonObject> change)
    {
        change(obj);
        return obj;
    }
}
