namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Nodes;
using Heimdall.Contracts.Plugins;
using Microsoft.Extensions.Logging;

/// <summary>
/// Built-in service plugin <c>heimdall.kiosk-browser</c>: opens the station terminal page
/// (<c>/terminal/machine/&lt;station&gt;</c>) in a Chromium-family browser that the agent launches,
/// controls over the DevTools protocol (loopback port) and supervises (restart with back-off on crash or
/// hang, clean stop on agent shutdown). Modes: <see cref="KioskMode.Headless"/> (default, no window),
/// <see cref="KioskMode.Kiosk"/> (full screen) and <see cref="KioskMode.App"/> (overlay window). A Windows
/// service cannot show windows on the user's desktop, so visible modes are then opened by the tray runner
/// from <see cref="BuildLaunchSpec"/>. Disabled until <c>Plugins.heimdall.kiosk-browser.Enabled</c> is true.
/// </summary>
public sealed class KioskBrowserPlugin : IBuiltInPlugin
{
    public const string PluginId = "heimdall.kiosk-browser";
    public const string TokenSecretName = "terminal-token";

    private readonly IBrowserLocator _locator;
    private readonly IInteractiveSessionProbe _session;
    private readonly Func<ICdpClient> _cdpFactory;
    private readonly Func<string, string?> _getEnvironmentVariable;
    private readonly IDevToolsListenerProbe _listenerProbe;

    public KioskBrowserPlugin(IBrowserLocator locator, IInteractiveSessionProbe session)
        : this(locator, session, () => new CdpClient(), Environment.GetEnvironmentVariable)
    {
    }

    public KioskBrowserPlugin(IBrowserLocator locator, IInteractiveSessionProbe session, Func<ICdpClient> cdpFactory, Func<string, string?> getEnvironmentVariable,
        IDevToolsListenerProbe? listenerProbe = null)
    {
        _locator = locator;
        _session = session;
        _cdpFactory = cdpFactory;
        _getEnvironmentVariable = getEnvironmentVariable;
        _listenerProbe = listenerProbe ?? new DevToolsListenerProbe();
    }

    public PluginManifest Manifest { get; } = CreateManifest();

    public bool EnabledByDefault => false;

    public IPluginRuntime CreateRuntime(PluginContext context)
    {
        var problems = new List<string>();
        var options = KioskBrowserOptions.Parse(context.Configuration, _getEnvironmentVariable, problems);
        if (problems.Count > 0) throw new InvalidOperationException("Kiosk browser configuration: " + string.Join(" ", problems));
        string? token = options.Token ?? context.GetSecret(TokenSecretName);
        bool delegated = ShouldDelegate(options);
        if (!delegated && options.Mode != KioskMode.Headless) context.Require(PluginCapabilityNames.Display);
        return new KioskBrowserRuntime(options, token, delegated, context, _locator, _session, _cdpFactory(), _listenerProbe);
    }

    /// <summary>
    /// What the plugin would refuse at its start, checked when its configuration is changed (PLUGIN_CONTROL configure,
    /// the local API), so such a configuration is rejected before it is saved: every problem of
    /// <see cref="KioskBrowserOptions.Parse"/> (an http(s) <c>baseUrl</c> and a station, as here or from
    /// <c>HEIMDALL_WEB_URL</c> / <c>HEIMDALL_STATION_ID</c>; the modes; the <c>extraArguments</c> allow-list; the DevTools
    /// port; the dock) and a <c>browserPath</c> outside the standard Edge, Chrome and Chromium locations (review sweep-09).
    /// Not refused here: a browser that is not installed (yet) at a standard location, and <c>userDataDir</c>, which is
    /// checked at the start against the plugin's data directory.
    /// </summary>
    public IReadOnlyList<string> ValidateConfiguration(JsonObject configuration)
    {
        var problems = new List<string>();
        var options = KioskBrowserOptions.Parse(configuration, _getEnvironmentVariable, problems);
        if (options.BrowserPath != null && !_locator.IsKnownLocation(options.BrowserPath)) problems.Add(MissingBrowserMessage(_locator, options));
        return problems;
    }

    /// <summary>Visible modes go to the tray runner when configured so, or (Auto) when the agent cannot show windows.</summary>
    public bool ShouldDelegate(KioskBrowserOptions options) =>
        options.Mode != KioskMode.Headless &&
        (options.VisibleLaunch == KioskVisibleLaunch.Tray || (options.VisibleLaunch == KioskVisibleLaunch.Auto && !_session.CanShowWindows));

    /// <summary>
    /// The launch description for the tray runner. It never carries the token (configured value or
    /// <c>HEIMDALL_TERMINAL_TOKEN</c>): when the agent holds one, it navigates the tray's window to it over DevTools.
    /// </summary>
    public KioskLaunchSpec BuildLaunchSpec(JsonObject configuration, bool enabled, string? environmentToken)
    {
        var problems = new List<string>();
        var options = KioskBrowserOptions.Parse(configuration, _getEnvironmentVariable, problems);
        string? token = options.Token ?? environmentToken;
        var browser = _locator.Locate(options.BrowserPath, options.Browser);
        if (browser == null && options.BrowserPath != null) problems.Add(MissingBrowserMessage(_locator, options));

        // A token the agent holds never goes into the tray's browser command line (any local process can read
        // command lines): the tray opens the terminal URL without it and the agent navigates that window to the
        // token-bearing URL over DevTools (KioskBrowserRuntime, delegated mode). Found on the Windows test VM
        // (2026-11-14): the Kiosk-mode window carried ?token= on its command line. Not about:blank: Edge opens
        // --app=about:blank as an ordinary tabbed window (wider than the overlay, partly off-screen).
        bool agentNavigates = !string.IsNullOrWhiteSpace(token);
        string fullUrl = KioskUrl.Build(options.BaseUrl, options.StationId, options.Overlay, null);
        int port = options.DevToolsPort == 0 ? KioskBrowserOptions.DefaultDevToolsPort : options.DevToolsPort;
        var args = KioskBrowserArguments.Build(options, browser?.Kind ?? BrowserKind.Edge, OperatingSystem.IsWindows(), runningAsRoot: false,
            userDataDir: null, port, fullUrl);
        var (width, height) = options.EffectiveWindowSize;
        return new KioskLaunchSpec
        {
            Enabled = enabled,
            Mode = options.Mode.ToString(),
            LaunchByTray = enabled && ShouldDelegate(options),
            AutoLaunch = options.TrayAutoLaunch,
            BrowserPath = browser?.Path,
            BrowserKind = browser?.Kind.ToString(),
            Arguments = args,
            UrlRedacted = KioskUrl.Redact(KioskUrl.Build(options.BaseUrl, options.StationId, options.Overlay, token), token),
            // Kept for older tray scripts: the spec never carries the token; true tells them not to add their own.
            TokenIncluded = agentNavigates,
            TokenWithheld = false,
            AgentNavigates = agentNavigates,
            DevToolsPort = port,
            WindowWidth = width,
            WindowHeight = height,
            WindowX = options.WindowX,
            WindowY = options.WindowY,
            Dock = options.Dock,
            Topmost = options.Mode == KioskMode.App && options.Overlay && options.Topmost,
            Problems = problems
        };
    }

    /// <summary>Why <see cref="IBrowserLocator.Locate"/> found no browser for these options.</summary>
    internal static string MissingBrowserMessage(IBrowserLocator locator, KioskBrowserOptions options)
    {
        string candidates = string.Join(", ", locator.Candidates(options.Browser));
        if (options.BrowserPath == null)
            return $"No Chromium-family browser found (Edge, Chrome, Chromium; looked at {candidates}). Install one or set browserPath.";
        return locator.IsKnownLocation(options.BrowserPath)
            ? $"Browser '{options.BrowserPath}' (browserPath) is not installed."
            : $"browserPath '{options.BrowserPath}' is not a standard Edge, Chrome or Chromium location ({candidates}); the agent starts no other program.";
    }

    private static PluginManifest CreateManifest()
    {
        static PluginConfigurationProperty Str(string description, string? def = null, IEnumerable<string>? allowed = null, bool secret = false) => new()
        {
            Type = "string",
            Description = description,
            Default = def == null ? null : JsonSerializer.SerializeToElement(def),
            Enum = allowed?.ToList(),
            Secret = secret
        };
        static PluginConfigurationProperty Bool(string description, bool? def = null) => new()
        {
            Type = "boolean",
            Description = description,
            Default = def == null ? null : JsonSerializer.SerializeToElement(def.Value)
        };
        static PluginConfigurationProperty Int(string description, int? def = null, int min = 0, int max = 100_000) => new()
        {
            Type = "integer",
            Description = description,
            Default = def == null ? null : JsonSerializer.SerializeToElement(def.Value),
            Minimum = min,
            Maximum = max
        };

        return new PluginManifest
        {
            PluginId = PluginId,
            Name = "Kiosk browser",
            Version = "1.0.0",
            Description = "Opens the station terminal in a supervised Chromium browser (headless, kiosk or app window) and controls it over DevTools.",
            Entrypoint = "builtin:kiosk-browser",
            RuntimeType = "BuiltIn",
            TargetOs = "Any",
            ManifestSchemaVersion = PluginManifestRules.CurrentSchemaVersion,
            Kind = PluginKinds.Service,
            Capabilities = new List<string>
            {
                PluginCapabilityNames.Process,
                PluginCapabilityNames.Display,
                PluginCapabilityNames.Network,
                PluginCapabilityNames.NetworkLoopback,
                $"{PluginCapabilityNames.Secret}:{TokenSecretName}"
            },
            Service = new PluginServiceOptions
            {
                RestartPolicy = PluginRestartPolicies.Always,
                AutoStart = true,
                HealthCheckIntervalSeconds = 15,
                UnhealthyThreshold = 3
            },
            ConfigurationSchema = new PluginConfigurationSchema
            {
                Properties = new Dictionary<string, PluginConfigurationProperty>(StringComparer.OrdinalIgnoreCase)
                {
                    ["mode"] = Str("Headless (no window: warm session, screenshots, monitoring; shows NOTHING on screen), Kiosk (full screen) or App (overlay window).",
                        nameof(KioskMode.Headless), Enum.GetNames<KioskMode>()),
                    ["baseUrl"] = Str("Heimdall web front end, e.g. https://heimdall.plant.local (default: HEIMDALL_WEB_URL)."),
                    ["stationId"] = Str("Machine id or custom identifier of the station (default: HEIMDALL_STATION_ID)."),
                    ["overlay"] = Bool("Compact overlay layout (?overlay=1); default on in App mode, off otherwise."),
                    ["token"] = Str("Workstation token (?token=); default: HEIMDALL_TERMINAL_TOKEN. Never logged or returned.", secret: true),
                    ["browserPath"] = Str("Browser executable: one of the standard Edge, Chrome or Chromium locations (any other path is refused); default: the first installed of Edge, Chrome, Chromium."),
                    ["browser"] = Str("Preferred browser family when browserPath is not set.", nameof(BrowserPreference.Auto), Enum.GetNames<BrowserPreference>()),
                    ["userDataDir"] = Str("Dedicated browser profile directory inside the plugin's data directory (<state>/plugins/heimdall.kiosk-browser/data; anything else is refused); default: its browser-profile subdirectory."),
                    ["devToolsPort"] = Int("Loopback DevTools port of the window the tray runner opens (0 = 9230). A browser the agent starts itself uses a port of its own choosing.", KioskBrowserOptions.DefaultDevToolsPort, 0, 65535),
                    ["windowWidth"] = Int("Window width (App: 420, Headless: 1920)."),
                    ["windowHeight"] = Int("Window height (App: 700, Headless: 1080)."),
                    ["windowX"] = Int("App window position X (default: docked by the tray runner).", null, -100_000),
                    ["windowY"] = Int("App window position Y.", null, -100_000),
                    ["dock"] = Str("Screen edge for the App overlay.", "Right", new[] { "Right", "Left" }),
                    ["topmost"] = Bool("Keep the App overlay always on top (tray runner, Windows).", true),
                    ["visibleLaunch"] = Str("Who opens Kiosk / App windows: Auto (agent if it can show windows, else tray runner), Agent or Tray.",
                        nameof(KioskVisibleLaunch.Auto), Enum.GetNames<KioskVisibleLaunch>()),
                    ["trayAutoLaunch"] = Bool("The tray runner opens the window at logon and re-opens it when it is gone.", true),
                    ["noSandbox"] = Bool("Pass --no-sandbox (Linux, only when the browser must run as root).", false),
                    ["runAsLocalService"] = Bool("Windows, agent running as LocalSystem, Headless mode: start the browser as LocalService (Chromium browsers do not start as LocalSystem).", true),
                    ["extraArguments"] = new PluginConfigurationProperty { Type = "array", Description = "Additional browser switches from a fixed list (display, language, kiosk printing: --disable-gpu, --force-device-scale-factor=1.25, --lang=de ...); anything else is refused." }
                }
            }
        };
    }
}
