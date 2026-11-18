namespace App.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;

using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using App.Contracts.Errors;
using App.Contracts.Plugins;
using Microsoft.Extensions.Logging;

/// <summary>
/// One run of the kiosk browser. Agent-launched: closes a stale instance on the DevTools port, starts the
/// browser on the terminal URL without the token, with a dedicated profile and the loopback DevTools port, waits
/// until DevTools answers, navigates to the terminal URL with the token (so the token is never on the command
/// line), then waits for the browser; any exit is a failure the supervisor restarts with back-off. Stopping closes
/// the browser via DevTools (Browser.close) and kills it if it does not exit. Delegated (visible mode, agent cannot
/// show windows): nothing is launched; health and actions use the tray-launched browser's DevTools port.
/// </summary>
public sealed class KioskBrowserRuntime : IPluginRuntime, IPluginActionHandler, IAsyncDisposable
{
    public static TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(30);
    public static TimeSpan StopTimeout { get; set; } = TimeSpan.FromSeconds(5);

    private readonly KioskBrowserOptions _options;
    private readonly string? _token;
    private readonly bool _delegated;
    private readonly PluginContext _context;
    private readonly IBrowserLocator _locator;
    private readonly IInteractiveSessionProbe _session;
    private readonly ICdpClient _cdp;
    private readonly ILogger _logger;
    private readonly string _kioskUrl;
    /// <summary>The terminal URL without the token: the first page in every mode, and what the tray opens.</summary>
    private readonly string _tokenlessUrl;
    private readonly string? _kioskOrigin;
    private string? _navigatedTargetId; // delegated mode: the tray window last given the token URL // scheme + host + port only (no token): selects the kiosk tab

    private IPluginProcess? _process;
    private BrowserInfo? _browser;
    private volatile bool _ready;
    private int _port;

    public KioskBrowserRuntime(KioskBrowserOptions options, string? token, bool delegated, PluginContext context,
        IBrowserLocator locator, IInteractiveSessionProbe session, ICdpClient cdp)
    {
        _options = options;
        _token = token;
        _delegated = delegated;
        _context = context;
        _locator = locator;
        _session = session;
        _cdp = cdp;
        _logger = context.Logger;
        _kioskUrl = KioskUrl.Build(options.BaseUrl, options.StationId, options.Overlay, token);
        _tokenlessUrl = KioskUrl.Build(options.BaseUrl, options.StationId, options.Overlay, token: null);
        _kioskOrigin = CdpClient.OriginOf(_kioskUrl);
        _port = options.DevToolsPort == 0 && delegated ? KioskBrowserOptions.DefaultDevToolsPort : options.DevToolsPort;
    }

    public string? DelegatedTo => _delegated
        ? $"{_options.Mode} window is opened by the tray runner in the interactive session (GET /api/kiosk/launch-spec); the agent monitors it on DevTools port {_port}."
        : null;

    public string UserDataDir => _options.UserDataDir ?? KioskUrl.DefaultUserDataDir(_context.DataDirectory);

    public async Task RunAsync(CancellationToken stoppingToken)
    {
        if (_delegated)
        {
            _logger.LogInformation("Kiosk browser ({Mode}) is delegated to the tray runner: a Windows service / headless session cannot show windows. URL {Url}.",
                _options.Mode, KioskUrl.Redact(_kioskUrl, _token));
            if (string.IsNullOrWhiteSpace(_token))
            {
                await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
                return;
            }
            // The tray opened the terminal URL without the token (the launch spec never carries it): bring every new
            // tray window to the terminal URL with the token over DevTools, also after the tray re-opens it.
            while (!stoppingToken.IsCancellationRequested)
            {
                await NavigateDelegatedWindowAsync(stoppingToken).ConfigureAwait(false);
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken).ConfigureAwait(false);
            }
            return;
        }

        var browser = _locator.Locate(_options.BrowserPath, _options.Browser)
                      ?? throw new InvalidOperationException(KioskBrowserPlugin.MissingBrowserMessage(_locator, _options));
        _browser = browser;

        // The agent creates the profile directory and, for a LocalService browser, opens it up to LocalService; the
        // setting can come from a remote PLUGIN_CONTROL configure. So only inside the plugin's data directory
        // (review plugins-05), checked before anything is created or changed.
        string userDataDir = UserDataDir;
        if (!_context.MayWrite(userDataDir))
            throw new InvalidOperationException($"userDataDir '{userDataDir}' is outside the plugin's data directory ({_context.DataDirectory}); the agent creates a browser profile only inside it.");

        await CloseStaleInstanceAsync(stoppingToken).ConfigureAwait(false);

        Directory.CreateDirectory(userDataDir);
        string activePortFile = Path.Combine(userDataDir, "DevToolsActivePort");
        if (_options.DevToolsPort == 0) TryDelete(activePortFile);

        // The first page is the terminal URL without the token, in every mode (review plugins-16): Edge opens
        // --app=about:blank as an ordinary tabbed window, so the token URL navigated into it later landed in a
        // normal window with the token in its address bar. The launch spec has the tray start the same way.
        bool navigateAfterStart = !string.IsNullOrWhiteSpace(_token);
        var arguments = KioskBrowserArguments.Build(_options, browser.Kind, OperatingSystem.IsWindows(), _session.RunningAsRoot, userDataDir, _options.DevToolsPort, _tokenlessUrl);
        if (!OperatingSystem.IsWindows() && _session.RunningAsRoot && !_options.NoSandbox)
            _logger.LogWarning("The agent runs as root, so the kiosk browser is started with --no-sandbox. Run the agent (or the browser) as an unprivileged user to keep the browser sandbox.");

        var startInfo = new ProcessStartInfo(browser.Path)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = _options.Mode == KioskMode.Headless,
            WorkingDirectory = _context.DataDirectory
        };
        foreach (var argument in arguments) startInfo.ArgumentList.Add(argument);
        foreach (var variable in PluginSandboxService.ScrubbedEnvironmentVariables) startInfo.Environment.Remove(variable);

        // A Windows service (LocalSystem) cannot run the browser itself: Edge / Chrome exit with code 1002 when
        // started as LocalSystem. Headless mode then starts it as LocalService, which may write the profile.
        bool asLocalService = OperatingSystem.IsWindows() && _options.Mode == KioskMode.Headless
                              && _session.RunningAsLocalSystem && _options.RunAsLocalService;
        IPluginProcess process;
        if (asLocalService)
        {
            if (OperatingSystem.IsWindows()) WindowsServiceAccountProcess.GrantLocalServiceModify(userDataDir, _context.DataDirectory);
            startInfo.RedirectStandardOutput = false;
            startInfo.RedirectStandardError = false;
            startInfo.WorkingDirectory = userDataDir; // the plugin data directory may not be readable by LocalService
            process = _context.Processes.StartAsLocalService(startInfo);
        }
        else
        {
            process = _context.Processes.Start(startInfo, _logger);
        }
        _process = process;
        _logger.LogInformation("Kiosk browser started: {Browser} ({Kind}, pid {Pid}{Account}), mode {Mode}, URL {Url}, arguments {Arguments}.",
            browser.Path, browser.Kind, SafeId(process), asLocalService ? ", as LocalService" : string.Empty, _options.Mode, KioskUrl.Redact(_kioskUrl, _token), KioskBrowserArguments.ForLog(arguments, _token));

        try
        {
            _port = await WaitForDevToolsAsync(process, activePortFile, stoppingToken).ConfigureAwait(false);
            if (navigateAfterStart) await _cdp.NavigateAsync(_port, _kioskUrl, stoppingToken, _kioskOrigin).ConfigureAwait(false);
            _ready = true;
            _logger.LogInformation("Kiosk browser ready on DevTools port {Port}.", _port);

            await process.WaitForExitAsync(stoppingToken).ConfigureAwait(false);
            int code = process.ExitCode ?? -1;
            throw new PluginExitedException(code, $"The browser exited (code {code}).");
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            await ShutdownBrowserAsync(process).ConfigureAwait(false);
            throw;
        }
        catch (PluginExitedException)
        {
            throw;
        }
        catch (Exception)
        {
            process.Kill();
            throw;
        }
        finally
        {
            _ready = false;
        }
    }

    /// <summary>A browser left over on the DevTools port (agent crash, orphan) would swallow the new start: close it first.</summary>
    private async Task CloseStaleInstanceAsync(CancellationToken cancellationToken)
    {
        if (_options.DevToolsPort == 0) return;
        if (await _cdp.GetVersionAsync(_options.DevToolsPort, cancellationToken).ConfigureAwait(false) == null) return;
        _logger.LogWarning("A browser is already listening on DevTools port {Port}; closing it before starting the kiosk browser.", _options.DevToolsPort);
        await _cdp.CloseBrowserAsync(_options.DevToolsPort, cancellationToken).ConfigureAwait(false);
        var deadline = DateTime.UtcNow + StopTimeout;
        while (DateTime.UtcNow < deadline && await _cdp.GetVersionAsync(_options.DevToolsPort, cancellationToken).ConfigureAwait(false) != null)
            await Task.Delay(200, cancellationToken).ConfigureAwait(false);
    }

    private async Task<int> WaitForDevToolsAsync(IPluginProcess process, string activePortFile, CancellationToken cancellationToken)
    {
        var deadline = DateTime.UtcNow + StartupTimeout;
        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                int code = process.ExitCode ?? -1;
                throw new PluginExitedException(code, $"The browser exited during start-up (code {code}); another instance with the same profile, or a missing display?");
            }

            int port = _options.DevToolsPort;
            if (port == 0) port = ReadActivePort(activePortFile);
            if (port > 0 && await _cdp.GetVersionAsync(port, cancellationToken).ConfigureAwait(false) != null) return port;
            await Task.Delay(250, cancellationToken).ConfigureAwait(false);
        }
        process.Kill();
        throw new TimeoutException($"DevTools did not answer within {StartupTimeout.TotalSeconds:0} s.");
    }

    private static int ReadActivePort(string file)
    {
        try
        {
            string? first = File.Exists(file) ? File.ReadLines(file).FirstOrDefault() : null;
            return int.TryParse(first, out int port) ? port : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    /// <summary>
    /// Closes the browser over DevTools (Browser.close) and waits for it to exit, <see cref="StopTimeout"/> in all; a
    /// browser still running then is killed however the DevTools call ended (review sweep-04: a call that never
    /// returned held the stop forever, and only some exceptions led to the kill).
    /// </summary>
    private async Task ShutdownBrowserAsync(IPluginProcess process)
    {
        if (process.HasExited) return;
        using var timeout = new CancellationTokenSource(StopTimeout);
        try
        {
            // WaitAsync: the deadline holds even when a DevTools call does not observe its token.
            if (_port > 0) await _cdp.CloseBrowserAsync(_port, timeout.Token).WaitAsync(timeout.Token).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            _logger.LogDebug(ex, "Closing the kiosk browser over DevTools did not finish.");
        }

        if (process.HasExited)
        {
            _logger.LogInformation("Kiosk browser closed.");
            return;
        }
        _logger.LogInformation("Kiosk browser did not close within {Timeout}s; killing it.", StopTimeout.TotalSeconds);
        process.Kill();
    }

    /// <summary>Delegated mode with a token: navigates the tray's blank window to the terminal URL.</summary>
    internal async Task NavigateDelegatedWindowAsync(CancellationToken cancellationToken)
    {
        try
        {
            var targets = await _cdp.GetTargetsAsync(_port, cancellationToken).ConfigureAwait(false);
            // The tray opened the terminal URL without the token. Navigate each new window (new DevTools target) once;
            // later navigations inside the same window are the page's own.
            var page = CdpClient.SelectPage(targets, _kioskOrigin);
            if (page == null || page.Id == _navigatedTargetId) return;
            await _cdp.NavigateAsync(_port, _kioskUrl, cancellationToken, _kioskOrigin).ConfigureAwait(false);
            _navigatedTargetId = page.Id;
            _logger.LogInformation("Navigated the tray's kiosk window to {Url} over DevTools.", KioskUrl.Redact(_kioskUrl, _token));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or System.Net.WebSockets.WebSocketException or IOException or TaskCanceledException)
        {
            // Not reachable right now (window closing / opening); the next round retries.
        }
    }

    public async Task<PluginHealth> CheckHealthAsync(CancellationToken cancellationToken)
    {
        if (_delegated)
        {
            if (_port <= 0) return new PluginHealth(PluginHealthState.Unknown, "DevTools port unknown.");
            var delegatedVersion = await _cdp.GetVersionAsync(_port, cancellationToken).ConfigureAwait(false);
            // A missing tray browser is not a reason to restart this (empty) instance.
            return delegatedVersion != null
                ? new PluginHealth(PluginHealthState.Healthy, $"Tray browser reachable ({delegatedVersion.Browser}).")
                : new PluginHealth(PluginHealthState.Unknown, "Tray browser not reachable (tray runner not started, or the window was closed).");
        }

        var process = _process;
        if (process == null || !_ready) return new PluginHealth(PluginHealthState.Unknown, "Starting.");
        if (process.HasExited) return PluginHealth.Unhealthy("The browser process has exited.");
        var version = await _cdp.GetVersionAsync(_port, cancellationToken).ConfigureAwait(false);
        if (version == null) return PluginHealth.Unhealthy($"DevTools on port {_port} does not answer (browser hung?).");
        var targets = await _cdp.GetTargetsAsync(_port, cancellationToken).ConfigureAwait(false);
        if (!targets.Any(t => t.Type == "page")) return PluginHealth.Unhealthy("The browser has no open page.");
        return new PluginHealth(PluginHealthState.Healthy, version.Browser);
    }

    public JsonObject DescribeStatus()
    {
        var status = new JsonObject
        {
            ["mode"] = _options.Mode.ToString(),
            ["delegated"] = _delegated,
            ["ready"] = _ready,
            ["url"] = KioskUrl.Redact(_kioskUrl, _token),
            ["devToolsPort"] = _port,
            ["tokenConfigured"] = !string.IsNullOrWhiteSpace(_token)
        };
        if (_browser != null)
        {
            status["browser"] = _browser.Path;
            status["browserKind"] = _browser.Kind.ToString();
        }
        if (_process is { } process) status["processId"] = SafeId(process);
        return status;
    }

    public async Task<PluginOperationResult> InvokeAsync(string action, JsonObject? arguments, CancellationToken cancellationToken)
    {
        if (_port <= 0) return new PluginOperationResult(false, "The kiosk browser's DevTools port is not known yet.", ErrorCode: ErrorCode.InvalidInput);
        switch (action.Trim().ToLowerInvariant())
        {
            case "reload":
                bool ignoreCache = arguments?["ignoreCache"] is JsonValue v && v.TryGetValue<bool>(out var b) && b;
                await _cdp.ReloadAsync(_port, ignoreCache, cancellationToken, _kioskOrigin).ConfigureAwait(false);
                _logger.LogInformation("Kiosk browser reloaded on request.");
                return new PluginOperationResult(true, "Reloaded.");

            case "navigate":
                string target = _kioskUrl;
                if (arguments?["url"] is JsonValue u && u.TryGetValue<string>(out var url) && !string.IsNullOrWhiteSpace(url))
                {
                    if (!KioskUrl.IsSameOrigin(url, _options.BaseUrl))
                        return new PluginOperationResult(false, "Navigation is limited to the configured Heimdall site (baseUrl).", ErrorCode: ErrorCode.PluginExecutionDenied);
                    target = url;
                }
                await _cdp.NavigateAsync(_port, target, cancellationToken, _kioskOrigin).ConfigureAwait(false);
                _logger.LogInformation("Kiosk browser navigated to {Url} on request.", KioskUrl.Redact(target, _token));
                return new PluginOperationResult(true, $"Navigated to {KioskUrl.Redact(target, _token)}.");

            case "screenshot":
                var png = await _cdp.CaptureScreenshotAsync(_port, cancellationToken, _kioskOrigin).ConfigureAwait(false);
                return new PluginOperationResult(true, $"Screenshot captured ({png.Length} bytes).") { Content = png, ContentType = "image/png" };

            case "status":
                var version = await _cdp.GetVersionAsync(_port, cancellationToken).ConfigureAwait(false);
                var data = DescribeStatus();
                data["browserVersion"] = version?.Browser;
                return new PluginOperationResult(version != null, version != null ? "DevTools reachable." : "DevTools not reachable.") { Data = data };

            default:
                return new PluginOperationResult(false, $"Unknown action '{action}' (reload, navigate, screenshot, status).", ErrorCode: ErrorCode.InvalidInput);
        }
    }

    private static int? SafeId(IPluginProcess process)
    {
        try { return process.Id; }
        catch (InvalidOperationException) { return null; }
    }

    private static void TryDelete(string file)
    {
        try { File.Delete(file); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    public ValueTask DisposeAsync()
    {
        if (_process is { HasExited: false } process) process.Kill();
        _process?.Dispose();
        (_cdp as IDisposable)?.Dispose();
        return ValueTask.CompletedTask;
    }
}
