<#
.SYNOPSIS
    Opens the Heimdall station terminal on a machine IPC as a chromeless browser window on top of the HMI.

.DESCRIPTION
    Starts Microsoft Edge (preferred) or Google Chrome in app mode (--app=<url>: no tabs, no address bar,
    no browser menus) with its own browser profile, then makes that window always-on-top with the Win32
    SetWindowPos(HWND_TOPMOST) call. The page opens in its compact overlay layout (?overlay=1); the
    operator expands it to the full terminal view from the page itself.

    -Kiosk opens the full terminal view full-screen instead (--kiosk), e.g. for an IPC without an HMI.

    The workstation token, when the deployment uses one (HEIMDALL_TERMINAL_TOKENS on the server), is
    passed as the ?token= query parameter (with the agent, the agent navigates the window to that URL).
    The terminal page keeps it in the browser's local storage, removes it from the address bar and sends
    it to /api/terminal/* in the X-Terminal-Token header; the API ignores ?token= outside dev mode.
    Anyone who can read this dedicated profile (history, local storage) can read the token, so keep the
    profile directory local to the IPC.

    Note: this is a normal (chromeless) browser window, not a headless browser. A headless browser
    has no window and therefore cannot be shown over the HMI.

    Agent-managed kiosk (preferred): when the Heimdall agent's built-in kiosk browser plugin
    (heimdall.kiosk-browser) is enabled in Kiosk or App mode, this script asks the agent for the launch
    spec (GET http://127.0.0.1:5998/api/kiosk/launch-spec) and starts the browser exactly as the agent
    describes it: station, base URL, mode, window size, browser and the loopback DevTools port the agent
    uses to monitor, reload and screenshot the window. The agent itself runs as a Windows service in
    session 0 and cannot show windows on the operator's desktop, which is why the visible window is
    opened here, in the interactive session. The spec never carries the workstation token, and this script
    adds none to it: when the agent holds a token, it navigates this window to the terminal URL with the
    token over DevTools, so the token is never on the browser's command line. -Token /
    HEIMDALL_TERMINAL_TOKEN apply only without the agent. In Headless mode the agent runs the browser itself
    and this script has nothing to show. Without a reachable agent (or with -NoAgent) the parameters below
    apply as before.

.EXAMPLE
    .\Start-HeimdallTerminal.ps1 -MachineId OP10-LOAD -BaseUrl https://heimdall.plant.local -Token $env:HEIMDALL_TERMINAL_TOKEN

.EXAMPLE
    # Narrow strip on the left edge, kept on top even if the HMI raises itself
    .\Start-HeimdallTerminal.ps1 -MachineId OP10-LOAD -Dock Left -Width 360 -KeepOnTop

.EXAMPLE
    # Full-screen kiosk with the full terminal view
    .\Start-HeimdallTerminal.ps1 -MachineId OP10-LOAD -Kiosk

.EXAMPLE
    # Whatever the agent's kiosk browser plugin is configured for (Kiosk / App); used by the tray runner
    .\Start-HeimdallTerminal.ps1 -KeepOnTop
#>
[CmdletBinding()]
param(
    # Machine id or custom identifier of the station (the page is /terminal/machine/<MachineId>).
    [string]$MachineId = $env:HEIMDALL_STATION_ID,

    # Heimdall web front end, e.g. https://heimdall.plant.local (default: HEIMDALL_WEB_URL or http://localhost:3000).
    [string]$BaseUrl = $(if ($env:HEIMDALL_WEB_URL) { $env:HEIMDALL_WEB_URL } else { 'http://localhost:3000' }),

    # Workstation token (default: HEIMDALL_TERMINAL_TOKEN). Leave empty when the IPC authenticates otherwise.
    # Used only without the agent's launch spec; with it, the agent delivers its own token over DevTools.
    [string]$Token = $env:HEIMDALL_TERMINAL_TOKEN,

    # Overlay window size in screen units (DIPs).
    [int]$Width = 420,
    [int]$Height = 700,

    # Screen edge to place the overlay on when -X/-Y are not given.
    [ValidateSet('Right', 'Left')]
    [string]$Dock = 'Right',

    # Explicit window position (overrides -Dock).
    [int]$X,
    [int]$Y,

    # Full terminal view in full-screen kiosk mode instead of the overlay.
    [switch]$Kiosk,

    # Full terminal view in a normal app window (not on top, not full screen).
    [switch]$Full,

    # Keep re-applying always-on-top every 3 s while the window exists (for HMIs that raise themselves).
    [switch]$KeepOnTop,

    # Browser executable; default: Edge, then Chrome.
    [string]$BrowserPath,

    # Separate browser profile so the terminal never shares cookies, tabs or extensions with a normal browser.
    [string]$UserDataDir = (Join-Path $env:LOCALAPPDATA 'Heimdall\TerminalBrowser'),

    # Loopback DevTools port for the browser (0 = none). Set by the agent's launch spec when it manages the kiosk.
    [int]$DevToolsPort = 0,

    # Ignore the agent's kiosk browser plugin and use only the parameters of this script.
    [switch]$NoAgent,

    # The agent's local API.
    [string]$AgentUrl = 'http://127.0.0.1:5998',

    # The agent's Windows service: its launch spec is used only when this service holds the port of -AgentUrl.
    [string]$AgentServiceName = 'HeimdallAgent'
)

Set-StrictMode -Version 2.0

# The agent's JSON leaves out null fields (e.g. windowX / windowY when no position is configured); under StrictMode
# reading a missing property throws, which stopped the tray hand-off on the Windows test VM (2026-11-14).
function Get-SpecValue($Object, [string]$Name) {
    if ($null -eq $Object) { return $null }
    $property = $Object.PSObject.Properties[$Name]
    if ($property) { return $property.Value }
    return $null
}
$ErrorActionPreference = 'Stop'

# Document title prefix set by the terminal page; used to find the window.
$WindowTitlePrefix = 'Heimdall Terminal'

# --- Agent-managed kiosk (heimdall.kiosk-browser) ---------------------------------------------------
# Nothing authenticates the agent to this script: while the agent is stopped, restarting or not yet up, any local
# user could listen on its port and hand out a launch spec (a browser and its arguments, started here as the
# operator). The spec is used only when every listener on that port is the agent's service process. The request
# carries no local API key: the launch spec needs none. (Same check in HeimdallTrayRunner.ps1.)
function Test-AgentListener([string]$Url, [string]$ServiceName) {
    try {
        $port = ([uri]$Url).Port
        $service = Get-CimInstance -ClassName Win32_Service -Filter "Name='$ServiceName'" -ErrorAction Stop
        if (-not $service -or -not $service.ProcessId) { return $false }
        $owners = @(Get-NetTCPConnection -State Listen -LocalPort $port -ErrorAction Stop | Select-Object -ExpandProperty OwningProcess -Unique)
        return ($owners.Count -gt 0 -and @($owners | Where-Object { $_ -ne $service.ProcessId }).Count -eq 0)
    } catch {
        return $false
    }
}

$spec = $null
if (-not $NoAgent) {
    try {
        $spec = Invoke-RestMethod -Uri ($AgentUrl.TrimEnd('/') + '/api/kiosk/launch-spec') -TimeoutSec 3
    } catch {
        Write-Verbose "Agent launch spec not available ($($_.Exception.Message)); using the script parameters."
        $spec = $null
    }
    if ($spec -and -not (Test-AgentListener $AgentUrl $AgentServiceName)) {
        Write-Warning "Ignoring the launch spec from $($AgentUrl): its port is not held by the $($AgentServiceName) service alone. Using the script parameters."
        $spec = $null
    }
    if ($spec -and -not $spec.enabled) { $spec = $null }
}
if ($spec -and $spec.mode -eq 'Headless') {
    Write-Warning 'The agent runs the station terminal in Headless mode: the browser has no window, so there is nothing to show. Switch Plugins.heimdall.kiosk-browser to Kiosk or App mode, or run this script with -NoAgent.'
    return
}
if ($spec -and (Get-SpecValue $spec 'problems') -and @($spec.problems).Count -gt 0) {
    throw ('The agent''s kiosk browser configuration is incomplete: ' + (@($spec.problems) -join ' '))
}

if (-not $spec -and [string]::IsNullOrWhiteSpace($MachineId)) {
    throw 'No station given. Pass -MachineId <machine id> or set HEIMDALL_STATION_ID (or enable the agent''s kiosk browser plugin).'
}

function Find-Browser {
    $candidates = @(
        (Join-Path ${env:ProgramFiles(x86)} 'Microsoft\Edge\Application\msedge.exe'),
        (Join-Path $env:ProgramFiles 'Microsoft\Edge\Application\msedge.exe'),
        (Join-Path $env:ProgramFiles 'Google\Chrome\Application\chrome.exe'),
        (Join-Path ${env:ProgramFiles(x86)} 'Google\Chrome\Application\chrome.exe'),
        (Join-Path $env:LOCALAPPDATA 'Google\Chrome\Application\chrome.exe')
    )
    foreach ($path in $candidates) {
        if ($path -and (Test-Path -LiteralPath $path)) { return $path }
    }
    throw 'Neither Microsoft Edge nor Google Chrome was found. Pass -BrowserPath <path to msedge.exe or chrome.exe>.'
}

# A browser this script starts for the agent's spec: msedge.exe or chrome.exe under Program Files, which only
# administrators can write (the agent names Edge / Chrome in their standard locations only). Anything else in a
# spec is not started.
function Test-TrustedBrowserPath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path)) { return $false }
    try { $full = [IO.Path]::GetFullPath($Path) } catch { return $false }
    if (@('msedge.exe', 'chrome.exe') -notcontains [IO.Path]::GetFileName($full)) { return $false }
    foreach ($root in @($env:ProgramFiles, ${env:ProgramFiles(x86)})) {
        if ($root -and $full.StartsWith($root.TrimEnd('\') + '\', [StringComparison]::OrdinalIgnoreCase)) {
            return (Test-Path -LiteralPath $full -PathType Leaf)
        }
    }
    return $false
}

if (-not $BrowserPath -and $spec -and (Get-SpecValue $spec 'browserPath')) {
    if (Test-TrustedBrowserPath $spec.browserPath) { $BrowserPath = $spec.browserPath }
    else { Write-Warning "Not starting the spec's browserPath '$($spec.browserPath)' (only msedge.exe or chrome.exe under Program Files); using the first browser found instead." }
}
if (-not $BrowserPath) { $BrowserPath = Find-Browser }
$isEdge = [IO.Path]::GetFileNameWithoutExtension($BrowserPath) -ieq 'msedge'
$processName = [IO.Path]::GetFileNameWithoutExtension($BrowserPath)

# Quotes one argument for Start-Process, which joins the list with spaces, by the CommandLineToArgvW rules (as the
# agent's WindowsServiceAccountProcess.BuildCommandLine does): the backslashes before a quote and at the end are
# doubled, so a value with '"' or a trailing '\' stays one argument and cannot split into further switches.
function ConvertTo-Argument([string]$value) {
    if ($value.Length -gt 0 -and $value -notmatch '[\s"]') { return $value }
    return '"' + (($value -replace '(\\*)"', '$1$1\"') -replace '(\\+)$', '$1$1') + '"'
}

Add-Type -AssemblyName System.Windows.Forms
$area = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea

if ($spec) {
    # --- Launch as described by the agent ----------------------------------------------------------
    $overlay = [bool]$spec.topmost
    $specArgs = @($spec.arguments)
    # No token of this session goes on the command line (every local process can read command lines): the agent
    # navigates the window to the token URL over DevTools when it holds one (agentNavigates).
    if (-not (Get-SpecValue $spec 'agentNavigates') -and -not [string]::IsNullOrWhiteSpace($Token)) {
        Write-Warning 'The agent holds no workstation token, so the terminal opens without one. This session''s token is not put on the browser command line: configure it for the agent (the kiosk plugin''s "token", or HEIMDALL_TERMINAL_TOKEN for the agent service).'
    }
    New-Item -ItemType Directory -Force -Path $UserDataDir | Out-Null
    $browserArgs = @(ConvertTo-Argument "--user-data-dir=$UserDataDir")
    $browserArgs += @($specArgs | ForEach-Object { ConvertTo-Argument $_ })
    if ($spec.mode -eq 'App' -and $null -eq (Get-SpecValue $spec 'windowX')) {
        $w = [Math]::Min([int]$spec.windowWidth, $area.Width)
        $h = [Math]::Min([int]$spec.windowHeight, $area.Height)
        $px = if ($spec.dock -eq 'Left') { $area.Left } else { $area.Right - $w }
        $py = $area.Top + [Math]::Max(0, [int](($area.Height - $h) / 2))
        $browserArgs += "--window-position=$px,$py"
    }
    Write-Verbose "Starting $BrowserPath from the agent's launch spec (mode $($spec.mode), $($spec.urlRedacted))"
    Start-Process -FilePath $BrowserPath -ArgumentList $browserArgs | Out-Null
} else {

# --- Terminal URL --------------------------------------------------------------------------------
$overlay = -not ($Kiosk -or $Full)
$query = @($(if ($overlay) { 'overlay=1' } else { 'overlay=0' }))
if (-not [string]::IsNullOrWhiteSpace($Token)) {
    $query += 'token=' + [uri]::EscapeDataString($Token.Trim())
}
$url = '{0}/terminal/machine/{1}?{2}' -f $BaseUrl.TrimEnd('/'), [uri]::EscapeDataString($MachineId.Trim()), ($query -join '&')

# --- Window geometry -----------------------------------------------------------------------------
$Width = [Math]::Min($Width, $area.Width)
$Height = [Math]::Min($Height, $area.Height)
if (-not $PSBoundParameters.ContainsKey('X')) {
    $X = if ($Dock -eq 'Left') { $area.Left } else { $area.Right - $Width }
}
if (-not $PSBoundParameters.ContainsKey('Y')) {
    $Y = $area.Top + [Math]::Max(0, [int](($area.Height - $Height) / 2))
}

# --- Browser arguments ---------------------------------------------------------------------------
New-Item -ItemType Directory -Force -Path $UserDataDir | Out-Null
$browserArgs = @(
    (ConvertTo-Argument "--user-data-dir=$UserDataDir"),
    '--no-first-run',
    '--no-default-browser-check',
    '--disable-pinch',
    '--overscroll-history-navigation=0',
    '--disable-features=Translate',
    '--hide-crash-restore-bubble'
)
if ($DevToolsPort -gt 0) { $browserArgs += "--remote-debugging-port=$DevToolsPort" }
if ($Kiosk) {
    $browserArgs += '--kiosk'
    if ($isEdge) { $browserArgs += '--edge-kiosk-type=fullscreen' }
    $browserArgs += (ConvertTo-Argument $url)
} else {
    $browserArgs += (ConvertTo-Argument "--app=$url")
    if ($overlay) {
        $browserArgs += "--window-size=$Width,$Height"
        $browserArgs += "--window-position=$X,$Y"
    }
}

Write-Verbose "Starting $BrowserPath $(($browserArgs -join ' ') -replace 'token=[^&"\s]*', 'token=***')"
Start-Process -FilePath $BrowserPath -ArgumentList $browserArgs | Out-Null
}

if (-not $overlay) { return }

# --- Always on top -------------------------------------------------------------------------------
if (-not ('HeimdallTerminal.Win32' -as [type])) {
    Add-Type -Namespace HeimdallTerminal -Name Win32 -MemberDefinition @'
[DllImport("user32.dll", SetLastError = true)]
public static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
[DllImport("user32.dll")]
public static extern bool IsWindow(IntPtr hWnd);
'@
}
$HWND_TOPMOST = [IntPtr]::new(-1)
$SWP_NOSIZE = 0x0001
$SWP_NOMOVE = 0x0002
$SWP_NOACTIVATE = 0x0010
$SWP_SHOWWINDOW = 0x0040

function Find-TerminalWindow {
    # The app window's title is the page title ("Heimdall Terminal - <station>"), set once the page has loaded.
    $proc = Get-Process -Name $processName -ErrorAction SilentlyContinue |
        Where-Object { $_.MainWindowHandle -ne [IntPtr]::Zero -and $_.MainWindowTitle -like "$WindowTitlePrefix*" } |
        Select-Object -First 1
    if ($proc) { return $proc.MainWindowHandle }
    return [IntPtr]::Zero
}

$hwnd = [IntPtr]::Zero
$deadline = (Get-Date).AddSeconds(30)
while ($hwnd -eq [IntPtr]::Zero -and (Get-Date) -lt $deadline) {
    Start-Sleep -Milliseconds 500
    $hwnd = Find-TerminalWindow
}
if ($hwnd -eq [IntPtr]::Zero) {
    $openedUrl = if ($spec) { Get-SpecValue $spec 'urlRedacted' } else { $BaseUrl }
    throw "The terminal window did not appear within 30 s (no '$processName' window titled '$WindowTitlePrefix*'). Is $openedUrl reachable?"
}

# Only the Z-order changes; size and position stay as the browser applied them (no DPI conversion needed).
[void][HeimdallTerminal.Win32]::SetWindowPos($hwnd, $HWND_TOPMOST, 0, 0, 0, 0, $SWP_NOMOVE -bor $SWP_NOSIZE -bor $SWP_SHOWWINDOW)
Write-Verbose "Terminal window $hwnd is now always on top."

if ($KeepOnTop) {
    while ([HeimdallTerminal.Win32]::IsWindow($hwnd)) {
        Start-Sleep -Seconds 3
        [void][HeimdallTerminal.Win32]::SetWindowPos($hwnd, $HWND_TOPMOST, 0, 0, 0, 0, $SWP_NOMOVE -bor $SWP_NOSIZE -bor $SWP_NOACTIVATE)
    }
}
