namespace Heimdall.Agent.Daemon.Infrastructure.Plugins.KioskBrowser;

using System;
using System.Collections.Generic;

/// <summary>Whether the agent's process can show windows on the user's desktop.</summary>
public interface IInteractiveSessionProbe
{
    bool CanShowWindows { get; }
    bool RunningAsRoot { get; }
    /// <summary>Windows: the agent runs as LocalSystem (a service). Chromium browsers refuse to start as LocalSystem.</summary>
    bool RunningAsLocalSystem => false;
}

/// <summary>
/// Windows: an interactive process that is not a service (a Windows service runs in session 0, whose windows
/// nobody sees). Linux / other: a display server is reachable (<c>DISPLAY</c> or <c>WAYLAND_DISPLAY</c>).
/// </summary>
public sealed class InteractiveSessionProbe : IInteractiveSessionProbe
{
    public bool CanShowWindows
    {
        get
        {
            if (OperatingSystem.IsWindows())
                return Environment.UserInteractive && !Microsoft.Extensions.Hosting.WindowsServices.WindowsServiceHelpers.IsWindowsService();
            return !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DISPLAY")) ||
                   !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"));
        }
    }

    public bool RunningAsRoot => !OperatingSystem.IsWindows() && Environment.IsPrivilegedProcess;

    public bool RunningAsLocalSystem
    {
        get
        {
            if (!OperatingSystem.IsWindows()) return false;
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            return identity.IsSystem;
        }
    }
}

/// <summary>
/// What the tray runner needs to open the visible kiosk browser in the interactive session
/// (<c>GET /api/kiosk/launch-spec</c>, open). <see cref="Arguments"/> are complete except <c>--user-data-dir</c>
/// (the tray uses a per-user profile) and, for App mode without a configured position, <c>--window-position</c>
/// (the tray computes it from <see cref="Dock"/> and the screen's working area). The URL inside the arguments never
/// carries the workstation token (<see cref="AgentNavigates"/>). The tray starts <see cref="BrowserPath"/> only when
/// it is msedge.exe or chrome.exe under Program Files, and uses the spec only from the agent's service process.
/// </summary>
public sealed record KioskLaunchSpec
{
    public string PluginId { get; init; } = KioskBrowserPlugin.PluginId;
    public bool Enabled { get; init; }
    public string Mode { get; init; } = nameof(KioskMode.Headless);
    /// <summary>True when the tray runner (not the agent) has to open the window.</summary>
    public bool LaunchByTray { get; init; }
    /// <summary>The tray opens the window by itself at logon and re-opens it when it is gone.</summary>
    public bool AutoLaunch { get; init; }
    public string? BrowserPath { get; init; }
    public string? BrowserKind { get; init; }
    public List<string> Arguments { get; init; } = new();
    /// <summary>The terminal URL with the token replaced by <c>***</c>.</summary>
    public string UrlRedacted { get; init; } = string.Empty;
    /// <summary>For older tray scripts: true when the agent holds a token (and navigates the window), so they add none of their own.</summary>
    public bool TokenIncluded { get; init; }
    /// <summary>Always false: kept for older tray scripts (the spec never carries the token).</summary>
    public bool TokenWithheld { get; init; }
    /// <summary>
    /// The agent holds a token: the arguments open the terminal URL without it and the agent navigates the window to
    /// the URL with the token over DevTools, so the token never appears on the browser's command line.
    /// </summary>
    public bool AgentNavigates { get; init; }
    public int DevToolsPort { get; init; }
    public int WindowWidth { get; init; }
    public int WindowHeight { get; init; }
    public int? WindowX { get; init; }
    public int? WindowY { get; init; }
    public string Dock { get; init; } = "Right";
    public bool Topmost { get; init; }
    /// <summary>Configuration problems; the spec is not launchable while there are any.</summary>
    public List<string> Problems { get; init; } = new();
}
