using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Heimdall.Agent.Daemon;
using Heimdall.Agent.Daemon.Extensions;
using Heimdall.Agent.Daemon.Infrastructure.Plugins;
using Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;
using Heimdall.Contracts.Plugins;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;
using static Heimdall.Backend.Tests.PluginTestDoubles;

namespace Heimdall.Backend.Tests;

/// <summary>Runs only with <c>HEIMDALL_TEST_CHROME</c> set to a Chromium-family executable.</summary>
internal sealed class ChromeFactAttribute : FactAttribute
{
    public const string EnvironmentVariable = "HEIMDALL_TEST_CHROME";

    public ChromeFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvironmentVariable)))
            Skip = $"Set {EnvironmentVariable} to a Chrome / Edge / Chromium executable to run the kiosk browser against a real browser.";
    }
}

/// <summary>
/// The kiosk browser plugin against a real headless browser: launch through the plugin host, DevTools health,
/// navigation with the token over DevTools, screenshot, crash restart and clean stop.
/// </summary>
public class KioskBrowserRealChromeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "heimdall_kiosk_real_" + Guid.NewGuid().ToString("N"));

    public void Dispose() => TestDirectory.TryDelete(_root);

    [ChromeFact]
    public async Task HeadlessBrowser_RunsUnderTheHost_WithDevToolsControl()
    {
        using var site = new TinySite();
        var config = new InMemoryConfigService(new AgentConfig { Environment = "Production", SandboxesDirectory = Path.Combine(_root, "sb") });
        config.Config.Plugins[KioskBrowserPlugin.PluginId] = new PluginSettings
        {
            Enabled = true,
            Configuration = new JsonObject
            {
                ["mode"] = "Headless",
                ["baseUrl"] = site.BaseUrl,
                ["stationId"] = "OP10",
                ["token"] = "real-token-42",
                ["noSandbox"] = true
            }
        };
        var session = new FakeSessionProbe();
        // The executable under test, wherever it is (browserPath only selects standard locations).
        var plugin = new KioskBrowserPlugin(new FixedBrowserLocator(Environment.GetEnvironmentVariable(ChromeFactAttribute.EnvironmentVariable)!), session);
        var sandbox = TestPlugins.UnconfinedSandbox(config);
        var manager = new PluginManager(config, sandbox, new ExtensionRegistry(config, NullLogger<ExtensionRegistry>.Instance),
            NullLogger<PluginManager>.Instance, builtInPlugins: new IBuiltInPlugin[] { plugin }, agentVersion: "2.0.0");
        var host = new PluginHost(manager, config, sandbox, NullLogger<PluginHost>.Instance, NullLoggerFactory.Instance,
            dataRoot: Path.Combine(_root, "plugins"),
            tuneOptions: o => o with { BackoffBase = TimeSpan.FromMilliseconds(200), HealthCheckInterval = TimeSpan.FromMilliseconds(500) });
        using var cdp = new CdpClient();

        try
        {
            await host.ReconcileAsync();
            await WaitUntilAsync(() => host.GetStatus(KioskBrowserPlugin.PluginId)!.Health == PluginHealthState.Healthy, 30_000, "browser healthy");
            await WaitUntilAsync(() => site.Requests.Any(r => r.Contains("token=real-token-42")), 15_000, "page requested with the token");

            // The browser chose its DevTools port (and wrote it with its id into the profile).
            int devToolsPort = host.GetStatus(KioskBrowserPlugin.PluginId)!.Extra!["devToolsPort"]!.GetValue<int>();
            Assert.NotEqual(KioskBrowserOptions.DefaultDevToolsPort, devToolsPort);
            var targets = await cdp.GetTargetsAsync(devToolsPort, CancellationToken.None);
            Assert.Contains(targets, t => t.Type == "page" && t.Url.Contains("/terminal/machine/OP10"));

            var shot = await host.InvokeActionAsync(KioskBrowserPlugin.PluginId, "screenshot", null);
            Assert.True(shot.Success, shot.Message);
            Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, shot.Content!.Take(4).ToArray());
            Assert.True((await host.InvokeActionAsync(KioskBrowserPlugin.PluginId, "reload", null)).Success);

            // The token never appears on the browser's command line.
            int pid = host.GetStatus(KioskBrowserPlugin.PluginId)!.Extra!["processId"]!.GetValue<int>();
            if (OperatingSystem.IsLinux())
                Assert.DoesNotContain("real-token-42", File.ReadAllText($"/proc/{pid}/cmdline"));

            // Crash: killed from outside, restarted by the supervisor.
            System.Diagnostics.Process.GetProcessById(pid).Kill(entireProcessTree: true);
            await WaitUntilAsync(() => host.GetStatus(KioskBrowserPlugin.PluginId)!.Restarts >= 1
                                       && host.GetStatus(KioskBrowserPlugin.PluginId)!.Health == PluginHealthState.Healthy, 30_000, "restart after crash");
            int newPid = host.GetStatus(KioskBrowserPlugin.PluginId)!.Extra!["processId"]!.GetValue<int>();
            Assert.NotEqual(pid, newPid);
            int newPort = host.GetStatus(KioskBrowserPlugin.PluginId)!.Extra!["devToolsPort"]!.GetValue<int>();

            await host.StopAllAsync();
            await WaitUntilAsync(() => !IsAlive(newPid), 10_000, "browser closed");
            Assert.Null(await cdp.GetVersionAsync(newPort, CancellationToken.None));
        }
        finally
        {
            await host.StopAllAsync();
        }
    }

    private sealed class FixedBrowserLocator(string path) : IBrowserLocator
    {
        public BrowserInfo? Locate(string? explicitPath, BrowserPreference preference) => new(path, BrowserLocator.KindOf(path));
        public IReadOnlyList<string> Candidates(BrowserPreference preference) => new[] { path };
        public bool IsKnownLocation(string candidate) => candidate == path;
    }

    private static bool IsAlive(int pid)
    {
        try { return !System.Diagnostics.Process.GetProcessById(pid).HasExited; }
        catch (ArgumentException) { return false; }
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    /// <summary>Serves a terminal-like page on loopback and records the requested URLs.</summary>
    private sealed class TinySite : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();

        public TinySite()
        {
            int port = FreePort();
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _ = Task.Run(LoopAsync);
        }

        public string BaseUrl { get; }
        public System.Collections.Concurrent.ConcurrentQueue<string> Requests { get; } = new();

        private async Task LoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception) { return; }
                Requests.Enqueue(context.Request.RawUrl ?? string.Empty);
                byte[] body = Encoding.UTF8.GetBytes("<!doctype html><title>Heimdall Terminal - OP10</title><body style='background:#123'>terminal</body>");
                context.Response.ContentType = "text/html";
                context.Response.ContentLength64 = body.Length;
                await context.Response.OutputStream.WriteAsync(body);
                context.Response.Close();
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Close();
        }
    }
}
