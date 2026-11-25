namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;

using System.Collections.Generic;
using System.Globalization;
using System.Linq;

/// <summary>Command-line arguments of the kiosk browser per mode and OS.</summary>
public static class KioskBrowserArguments
{
    /// <summary>
    /// Builds the argument list. <paramref name="userDataDir"/> null leaves <c>--user-data-dir</c> out (the tray
    /// runner adds its own per-user profile). <paramref name="url"/> is the page to open first: the terminal URL
    /// without the token (not <c>about:blank</c>, which Edge opens as an ordinary tabbed window in App mode); the
    /// token-bearing URL is navigated to over DevTools, so the token never appears on the command line (visible
    /// to every local user in the process list).
    /// </summary>
    public static List<string> Build(KioskBrowserOptions options, BrowserKind browser, bool isWindows, bool runningAsRoot,
        string? userDataDir, int devToolsPort, string url)
    {
        var args = new List<string>();
        if (!string.IsNullOrEmpty(userDataDir)) args.Add($"--user-data-dir={userDataDir}");
        // Numbers are formatted culture-invariantly (review plugins-19): under sv-SE, fi-FI, nb-NO ... a negative number
        // gets a Unicode minus (U+2212), which the browser does not parse.
        // DevTools on loopback only (the browser's default; the address flag is not honoured outside headless).
        args.Add(string.Create(CultureInfo.InvariantCulture, $"--remote-debugging-port={devToolsPort}"));
        args.Add("--no-first-run");
        args.Add("--no-default-browser-check");
        args.Add("--disable-features=Translate");
        args.Add("--hide-crash-restore-bubble");
        args.Add("--noerrdialogs");
        args.Add("--disable-pinch");
        args.Add("--overscroll-history-navigation=0");
        if (!isWindows && (options.NoSandbox || runningAsRoot)) args.Add("--no-sandbox");

        var (width, height) = options.EffectiveWindowSize;
        switch (options.Mode)
        {
            case KioskMode.Headless:
                args.Add("--headless=new");
                args.Add("--remote-debugging-address=127.0.0.1");
                args.Add(string.Create(CultureInfo.InvariantCulture, $"--window-size={width},{height}"));
                args.Add("--hide-scrollbars");
                args.Add("--mute-audio");
                args.AddRange(options.ExtraArguments);
                args.Add(url);
                break;
            case KioskMode.Kiosk:
                args.Add("--kiosk");
                if (browser == BrowserKind.Edge) args.Add("--edge-kiosk-type=fullscreen");
                args.AddRange(options.ExtraArguments);
                args.Add(url);
                break;
            case KioskMode.App:
                args.Add($"--app={url}");
                args.Add(string.Create(CultureInfo.InvariantCulture, $"--window-size={width},{height}"));
                if (options.WindowX is { } x && options.WindowY is { } y) args.Add(string.Create(CultureInfo.InvariantCulture, $"--window-position={x},{y}"));
                args.AddRange(options.ExtraArguments);
                break;
        }
        return args;
    }

    /// <summary>The argument list as one line for logs, with every token redacted.</summary>
    public static string ForLog(IEnumerable<string> arguments, string? token) =>
        string.Join(" ", arguments.Select(a => KioskUrl.Redact(a, token)));
}
