namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;

/// <summary>How the kiosk browser is shown.</summary>
public enum KioskMode
{
    /// <summary>No window at all (<c>--headless=new</c>): keeps the session warm, screenshots / remote view, monitoring. Shows nothing on the screen.</summary>
    Headless,
    /// <summary>Full-screen kiosk window (<c>--kiosk</c>) with the full terminal view.</summary>
    Kiosk,
    /// <summary>Chromeless app window (<c>--app=</c>), by default the compact overlay kept on top of the HMI (like Start-HeimdallTerminal.ps1).</summary>
    App
}

/// <summary>Where a visible (Kiosk / App) browser is started.</summary>
public enum KioskVisibleLaunch
{
    /// <summary>By the agent when it can show windows (interactive session / desktop); otherwise by the tray runner.</summary>
    Auto,
    /// <summary>Always by the agent (e.g. a Linux agent running inside the desktop session).</summary>
    Agent,
    /// <summary>Always by the tray runner in the interactive session (the agent as a Windows service runs in session 0).</summary>
    Tray
}

/// <summary>Browser family preference.</summary>
public enum BrowserPreference
{
    Auto,
    Edge,
    Chrome,
    Chromium
}

/// <summary>Parsed, validated configuration of the kiosk browser plugin (<c>Plugins.heimdall.kiosk-browser.Configuration</c>).</summary>
public sealed record KioskBrowserOptions
{
    public const int DefaultDevToolsPort = 9230;

    public KioskMode Mode { get; init; } = KioskMode.Headless;
    public string BaseUrl { get; init; } = string.Empty;
    public string StationId { get; init; } = string.Empty;
    /// <summary>Compact overlay layout (<c>?overlay=1</c>); default: on for App, off for Kiosk / Headless.</summary>
    public bool Overlay { get; init; }
    public string? Token { get; init; }
    public string? BrowserPath { get; init; }
    public BrowserPreference Browser { get; init; } = BrowserPreference.Auto;
    public string? UserDataDir { get; init; }
    /// <summary>
    /// Loopback DevTools port of the window the tray runner opens (delegated mode; 0 = <see cref="DefaultDevToolsPort"/>).
    /// A browser the agent starts itself always picks its own port (read with its id from <c>DevToolsActivePort</c>).
    /// </summary>
    public int DevToolsPort { get; init; } = DefaultDevToolsPort;
    public int WindowWidth { get; init; }
    public int WindowHeight { get; init; }
    public int? WindowX { get; init; }
    public int? WindowY { get; init; }
    public string Dock { get; init; } = "Right";
    /// <summary>Keep the App overlay always on top (tray runner, Windows).</summary>
    public bool Topmost { get; init; } = true;
    public KioskVisibleLaunch VisibleLaunch { get; init; } = KioskVisibleLaunch.Auto;
    /// <summary>The tray runner opens the browser by itself at logon and re-opens it when it is gone.</summary>
    public bool TrayAutoLaunch { get; init; } = true;
    /// <summary>Adds <c>--no-sandbox</c> (only needed when the browser must run as root on Linux).</summary>
    public bool NoSandbox { get; init; }

    /// <summary>
    /// Windows, agent running as LocalSystem, Headless mode: start the browser as LocalService (default). Chromium
    /// browsers exit (code 1002) when started as LocalSystem; LocalService also keeps the SYSTEM token away from them.
    /// </summary>
    public bool RunAsLocalService { get; init; } = true;
    public IReadOnlyList<string> ExtraArguments { get; init; } = Array.Empty<string>();

    /// <summary>
    /// The only switches <c>extraArguments</c> may add, with whether they take a value (review sweep-09). The
    /// configuration can come from a remote PLUGIN_CONTROL configure, and Chromium has switches that start other
    /// programs (<c>--renderer-cmd-prefix</c>, <c>--gpu-launcher</c>), load code, name files, redirect traffic or
    /// weaken its security, so a deny-list cannot hold: only display, language and kiosk switches are allowed.
    /// </summary>
    private static readonly Dictionary<string, bool> AllowedExtraArguments = new(StringComparer.Ordinal)
    {
        ["--accept-lang"] = true,
        ["--autoplay-policy"] = true,
        ["--disable-gpu"] = false,
        ["--disable-notifications"] = false,
        ["--disable-smooth-scrolling"] = false,
        ["--force-dark-mode"] = false,
        ["--force-device-scale-factor"] = true,
        ["--hide-scrollbars"] = false,
        ["--kiosk-printing"] = false,
        ["--lang"] = true,
        ["--mute-audio"] = false,
        ["--start-fullscreen"] = false,
        ["--start-maximized"] = false
    };

    /// <summary>Values of allowed switches: letters, digits and <c>. , _ -</c> (no paths, quotes, spaces or backslashes).</summary>
    private static readonly System.Text.RegularExpressions.Regex ExtraArgumentValue =
        new("^[A-Za-z0-9._,-]{1,64}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>Effective window size for the mode (App overlay 420 x 700, Headless 1920 x 1080, Kiosk: screen).</summary>
    public (int Width, int Height) EffectiveWindowSize => Mode switch
    {
        KioskMode.App => (WindowWidth > 0 ? WindowWidth : 420, WindowHeight > 0 ? WindowHeight : 700),
        KioskMode.Headless => (WindowWidth > 0 ? WindowWidth : 1920, WindowHeight > 0 ? WindowHeight : 1080),
        _ => (WindowWidth, WindowHeight)
    };

    /// <summary>
    /// Reads the plugin configuration. Missing <c>baseUrl</c> / <c>stationId</c> fall back to
    /// <c>HEIMDALL_WEB_URL</c> / <c>HEIMDALL_STATION_ID</c> (as the tray script). The token is not read here.
    /// </summary>
    public static KioskBrowserOptions Parse(JsonObject configuration, Func<string, string?> getEnvironmentVariable, List<string> problems)
    {
        string? Str(string key) => configuration[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s.Trim() : null;
        int? Int(string key) => Heimdall.Contracts.Plugins.PluginManifestRules.TryGetNumber(configuration[key], out double d) ? (int)d : null;
        bool? Bool(string key) => configuration[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;
        TEnum EnumOf<TEnum>(string key, TEnum fallback) where TEnum : struct, Enum
        {
            string? raw = Str(key);
            if (raw == null) return fallback;
            if (Enum.TryParse<TEnum>(raw, ignoreCase: true, out var value) && Enum.IsDefined(value)) return value;
            problems.Add($"{key} '{raw}' is not one of {string.Join(", ", Enum.GetNames<TEnum>())}.");
            return fallback;
        }

        var mode = EnumOf("mode", KioskMode.Headless);
        string baseUrl = Str("baseUrl") ?? getEnvironmentVariable("HEIMDALL_WEB_URL")?.Trim() ?? string.Empty;
        string stationId = Str("stationId") ?? getEnvironmentVariable("HEIMDALL_STATION_ID")?.Trim() ?? string.Empty;

        if (string.IsNullOrEmpty(baseUrl))
            problems.Add("baseUrl is required (the Heimdall web front end, e.g. https://heimdall.plant.local; or HEIMDALL_WEB_URL).");
        else if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
            problems.Add("baseUrl must be an absolute http(s) URL.");
        if (string.IsNullOrEmpty(stationId))
            problems.Add("stationId is required (machine id or custom identifier of the station; or HEIMDALL_STATION_ID).");

        var extra = configuration["extraArguments"] is JsonArray array
            ? array.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s.Trim() : null).OfType<string>().Where(s => s.Length > 0).ToList()
            : new List<string>();
        foreach (var argument in extra)
        {
            if (!argument.StartsWith("--", StringComparison.Ordinal) || argument.Any(char.IsControl))
            {
                problems.Add($"extraArguments entry '{argument}' is not a --flag.");
                continue;
            }
            string[] parts = argument.Split('=', 2);
            // Lower-cased: Chromium on Windows reads switch names in any case.
            string flag = parts[0].ToLowerInvariant();
            if (!AllowedExtraArguments.TryGetValue(flag, out bool takesValue))
                problems.Add($"extraArguments may not set {flag} (allowed: {string.Join(", ", AllowedExtraArguments.Keys)}).");
            else if (takesValue != (parts.Length == 2))
                problems.Add(takesValue ? $"extraArguments entry '{argument}' needs a value ({flag}=...)." : $"extraArguments entry '{argument}' takes no value.");
            else if (takesValue && !ExtraArgumentValue.IsMatch(parts[1]))
                problems.Add($"extraArguments entry '{argument}': the value may hold only letters, digits and . , _ - (at most 64).");
        }

        int port = Int("devToolsPort") ?? DefaultDevToolsPort;
        if (port is < 0 or > 65535) problems.Add("devToolsPort must be 0..65535.");

        string dock = Str("dock") ?? "Right";
        if (!dock.Equals("Right", StringComparison.OrdinalIgnoreCase) && !dock.Equals("Left", StringComparison.OrdinalIgnoreCase))
            problems.Add("dock must be Right or Left.");

        return new KioskBrowserOptions
        {
            Mode = mode,
            BaseUrl = baseUrl,
            StationId = stationId,
            Overlay = Bool("overlay") ?? mode == KioskMode.App,
            Token = Str("token"),
            BrowserPath = Str("browserPath"),
            Browser = EnumOf("browser", BrowserPreference.Auto),
            UserDataDir = Str("userDataDir"),
            DevToolsPort = port,
            WindowWidth = Math.Max(0, Int("windowWidth") ?? 0),
            WindowHeight = Math.Max(0, Int("windowHeight") ?? 0),
            WindowX = Int("windowX"),
            WindowY = Int("windowY"),
            Dock = dock.Equals("Left", StringComparison.OrdinalIgnoreCase) ? "Left" : "Right",
            Topmost = Bool("topmost") ?? true,
            VisibleLaunch = EnumOf("visibleLaunch", KioskVisibleLaunch.Auto),
            TrayAutoLaunch = Bool("trayAutoLaunch") ?? true,
            NoSandbox = Bool("noSandbox") ?? false,
            RunAsLocalService = Bool("runAsLocalService") ?? true,
            ExtraArguments = extra
        };
    }
}

/// <summary>The terminal page URL and its redacted form for logs.</summary>
public static class KioskUrl
{
    public const string RedactedToken = "***";

    /// <summary><c>&lt;base&gt;/terminal/machine/&lt;station&gt;?overlay=0|1[&amp;token=...]</c>, as Start-HeimdallTerminal.ps1 builds it.</summary>
    public static string Build(string baseUrl, string stationId, bool overlay, string? token)
    {
        var builder = new StringBuilder();
        builder.Append(baseUrl.TrimEnd('/'))
            .Append("/terminal/machine/")
            .Append(Uri.EscapeDataString(stationId.Trim()))
            .Append(overlay ? "?overlay=1" : "?overlay=0");
        if (!string.IsNullOrWhiteSpace(token)) builder.Append("&token=").Append(Uri.EscapeDataString(token.Trim()));
        return builder.ToString();
    }

    /// <summary>Replaces the value of every <c>token=</c> query parameter (and the raw token, wherever it appears) with <c>***</c>.</summary>
    public static string Redact(string text, string? token = null)
    {
        if (string.IsNullOrEmpty(text)) return text;
        string result = System.Text.RegularExpressions.Regex.Replace(text, @"([?&]token=)[^&#\s""']*", "$1" + RedactedToken,
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        if (!string.IsNullOrWhiteSpace(token))
        {
            result = result.Replace(token.Trim(), RedactedToken, StringComparison.Ordinal)
                .Replace(Uri.EscapeDataString(token.Trim()), RedactedToken, StringComparison.Ordinal);
        }
        return result;
    }

    /// <summary>Whether <paramref name="url"/> is on the same origin as <paramref name="baseUrl"/> (navigation actions stay on the kiosk site).</summary>
    public static bool IsSameOrigin(string url, string baseUrl) =>
        Uri.TryCreate(url, UriKind.Absolute, out var target) && Uri.TryCreate(baseUrl, UriKind.Absolute, out var root) &&
        string.Equals(target.Scheme, root.Scheme, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(target.Host, root.Host, StringComparison.OrdinalIgnoreCase) && target.Port == root.Port;

    public static string DefaultUserDataDir(string dataDirectory) => Path.Combine(dataDirectory, "browser-profile");
}
