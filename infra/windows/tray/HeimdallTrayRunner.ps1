# ==============================================================================
# Heimdall Industrial Edge Agent Taskbar System Tray Runner
# Runs as an interactive taskbar notification tray icon in Windows environments.
# Provides quick access to Web Dashboard, instant telemetry triggers, ADS status, and restart controls.
# Keep this file ASCII: Windows PowerShell 5.1 reads a script without BOM in the ANSI code page (cp1252),
# where the UTF-8 bytes of emoji include 0x93/0x94 (curly quotes) that end PowerShell strings early.
# ==============================================================================

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

# 127.0.0.1, not localhost: Windows resolves localhost to ::1 first, the agent listens on IPv4 (127.0.0.1 by default),
# and the 2 s timeouts below expire before PowerShell 5.1 falls back to IPv4 (seen on the Windows test VM, 2026-11-14:
# every launch-spec request timed out, so the tray never opened the terminal window).
$agentUrl = "http://127.0.0.1:5998"

# Key for the agent's state-changing routes (trigger report, ADS toggle): HEIMDALL_LOCAL_API_KEY, else
# the key file the agent generates in its state directory (readable by elevated administrators only).
function Get-LocalApiHeaders {
    $key = $env:HEIMDALL_LOCAL_API_KEY
    if (-not $key) {
        $stateDir = if ($env:HEIMDALL_STATE_DIR) { $env:HEIMDALL_STATE_DIR } else { Join-Path $env:ProgramData "Heimdall\state" }
        try { $key = (Get-Content -LiteralPath (Join-Path $stateDir "local-api.key") -Raw -ErrorAction Stop).Trim() } catch { $key = $null }
    }
    if ($key) { return @{ "X-Heimdall-Local-Key" = $key } }
    return @{}
}

# 1. Create Notification Tray Icon
$notifyIcon = New-Object System.Windows.Forms.NotifyIcon
$notifyIcon.Text = "Heimdall Industrial Edge Agent`nADS: 48898 RUN | OPC: Connected"
$notifyIcon.Visible = $true

# Generate a clean Shield icon using System.Drawing
$bitmap = New-Object System.Drawing.Bitmap 32, 32
$graphics = [System.Drawing.Graphics]::FromImage($bitmap)
$graphics.SmoothingMode = [System.Drawing.Drawing2D.SmoothingMode]::AntiAlias
$brush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::FromArgb(99, 102, 241)) # Indigo
$graphics.FillEllipse($brush, 2, 2, 28, 28)
$textBrush = New-Object System.Drawing.SolidBrush ([System.Drawing.Color]::White)
$font = New-Object System.Drawing.Font ("Arial", 14, [System.Drawing.FontStyle]::Bold)
$graphics.DrawString("H", $font, $textBrush, 7, 4)
$notifyIcon.Icon = [System.Drawing.Icon]::FromHandle($bitmap.GetHicon())

# 2. Context Menu
$contextMenu = New-Object System.Windows.Forms.ContextMenuStrip

# Item: Open Dashboard
$itemOpen = $contextMenu.Items.Add("Open Agent Web Dashboard (Port 5998)")
$itemOpen.Font = New-Object System.Drawing.Font($contextMenu.Font, [System.Drawing.FontStyle]::Bold)
$itemOpen.add_Click({
    Start-Process "$agentUrl/"
})

$contextMenu.Items.Add("-") | Out-Null

# Item: Trigger Telemetry
$itemTrigger = $contextMenu.Items.Add("Trigger Immediate Telemetry Report")
$itemTrigger.add_Click({
    try {
        $res = Invoke-RestMethod -Uri "$agentUrl/api/trigger-report" -Method Post -Headers (Get-LocalApiHeaders) -TimeoutSec 3
        $notifyIcon.ShowBalloonTip(3000, "Heimdall Telemetry", "Immediate report requested; the agent sends it to the backend over MQTT.", [System.Windows.Forms.ToolTipIcon]::Info)
    } catch {
        $notifyIcon.ShowBalloonTip(3000, "Heimdall Telemetry", "Notice: Backend unreachable or agent offline: $_", [System.Windows.Forms.ToolTipIcon]::Warning)
    }
})

# Item: Toggle ADS State
$itemAds = $contextMenu.Items.Add("Toggle TwinCAT ADS State (RUN / STOP)")
$itemAds.add_Click({
    try {
        $res = Invoke-RestMethod -Uri "$agentUrl/api/ads/toggle" -Method Post -Headers (Get-LocalApiHeaders) -TimeoutSec 3
        $stateName = if ($res.state -eq 5) { "RUN" } else { "STOP" }
        $notifyIcon.ShowBalloonTip(3000, "TwinCAT ADS Runtime", "Simulated ADS state changed to $stateName", [System.Windows.Forms.ToolTipIcon]::Info)
    } catch {
        $notifyIcon.ShowBalloonTip(3000, "TwinCAT ADS Runtime", "Failed to communicate with agent ADS server: $_", [System.Windows.Forms.ToolTipIcon]::Warning)
    }
})

# Item: Show Status
$itemStatus = $contextMenu.Items.Add("View Agent Status Summary")
$itemStatus.add_Click({
    try {
        $status = Invoke-RestMethod -Uri "$agentUrl/api/status" -TimeoutSec 3
        $msg = "Host: $($status.hostname)`nADS: $($status.ads.state) ($($status.ads.amsNetId))`nOPC: $($status.opc.endpointUrl)`nTotal Reports: $($status.triggers.totalReports)"
        [System.Windows.Forms.MessageBox]::Show($msg, "Heimdall Agent Status", [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Information)
    } catch {
        [System.Windows.Forms.MessageBox]::Show("Agent daemon not responding on $agentUrl.", "Error", [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Error)
    }
})

$contextMenu.Items.Add("-") | Out-Null

# Item: Station terminal (Edge/Chrome window). When the agent's kiosk browser plugin
# (heimdall.kiosk-browser) is enabled in Kiosk or App mode, Start-HeimdallTerminal.ps1 opens the window
# the agent describes (GET /api/kiosk/launch-spec): the agent runs as a Windows service in session 0 and
# cannot show windows on this desktop, so the visible window is opened here and the agent monitors and
# controls it over the loopback DevTools port. Otherwise the script's own parameters apply:
# HEIMDALL_STATION_ID (machine id) and, where used, HEIMDALL_TERMINAL_TOKEN / HEIMDALL_WEB_URL.
$terminalLauncher = Join-Path $PSScriptRoot "Start-HeimdallTerminal.ps1"

# The launch spec decides which browser this tray starts as the operator, and nothing authenticates the agent to
# the tray: while the agent is stopped any local user could listen on its port. The spec is used only when every
# listener on that port is the HeimdallAgent service (same check in Start-HeimdallTerminal.ps1), and the request
# carries no local API key: the launch spec needs none.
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

function Get-KioskLaunchSpec {
    try { $spec = Invoke-RestMethod -Uri "$agentUrl/api/kiosk/launch-spec" -TimeoutSec 2 } catch { return $null }
    if (-not (Test-AgentListener $agentUrl "HeimdallAgent")) { return $null }
    return $spec
}

function Start-StationTerminal {
    if (-not (Test-Path -LiteralPath $terminalLauncher)) {
        $notifyIcon.ShowBalloonTip(3000, "Heimdall Terminal", "Launcher not found: $terminalLauncher", [System.Windows.Forms.ToolTipIcon]::Warning)
        return
    }
    Start-Process -FilePath "powershell.exe" -WindowStyle Hidden -ArgumentList @("-NoProfile", "-ExecutionPolicy", "Bypass", "-File", "`"$terminalLauncher`"", "-KeepOnTop")
}

$itemTerminal = $contextMenu.Items.Add("Open Station Terminal")
$itemTerminal.add_Click({
    $spec = Get-KioskLaunchSpec
    if ($spec -and $spec.enabled -and $spec.mode -eq "Headless") {
        $notifyIcon.ShowBalloonTip(4000, "Heimdall Terminal", "The agent runs the terminal headless (no window). Set the kiosk browser plugin to Kiosk or App mode to show it here.", [System.Windows.Forms.ToolTipIcon]::Info)
        return
    }
    if (-not ($spec -and $spec.enabled) -and -not $env:HEIMDALL_STATION_ID) {
        $notifyIcon.ShowBalloonTip(3000, "Heimdall Terminal", "Enable the agent's kiosk browser plugin, or set HEIMDALL_STATION_ID to this station's machine id.", [System.Windows.Forms.ToolTipIcon]::Warning)
        return
    }
    Start-StationTerminal
})

# Item: Reload the kiosk browser (agent-managed, headless or windowed) over the agent's DevTools control.
$itemReload = $contextMenu.Items.Add("Reload Station Terminal")
$itemReload.add_Click({
    try {
        Invoke-RestMethod -Uri "$agentUrl/api/plugins/heimdall.kiosk-browser/actions/reload" -Method Post -Headers (Get-LocalApiHeaders) -TimeoutSec 5 | Out-Null
        $notifyIcon.ShowBalloonTip(2000, "Heimdall Terminal", "Terminal reloaded.", [System.Windows.Forms.ToolTipIcon]::Info)
    } catch {
        $notifyIcon.ShowBalloonTip(3000, "Heimdall Terminal", "Reload failed (kiosk browser not running, or no local API key): $_", [System.Windows.Forms.ToolTipIcon]::Warning)
    }
})

# Keeps the agent-managed visible terminal open: at logon and whenever the window is gone (crash, closed),
# re-opened with back-off (15 s doubling to 5 min while the browser does not come up).
$script:kioskLaunchFailures = 0
$script:kioskNextLaunch = [DateTime]::MinValue
$kioskTimer = New-Object System.Windows.Forms.Timer
$kioskTimer.Interval = 15000
$kioskTimer.add_Tick({
    $spec = Get-KioskLaunchSpec
    if (-not ($spec -and $spec.enabled -and $spec.launchByTray -and $spec.autoLaunch)) { return }
    if ($spec.problems -and @($spec.problems).Count -gt 0) { return }
    $alive = $false
    try { $alive = [bool](Invoke-RestMethod -Uri "http://127.0.0.1:$($spec.devToolsPort)/json/version" -TimeoutSec 2) } catch { $alive = $false }
    if ($alive) { $script:kioskLaunchFailures = 0; return }
    if ([DateTime]::UtcNow -lt $script:kioskNextLaunch) { return }
    $delay = [Math]::Min(300, 15 * [Math]::Pow(2, $script:kioskLaunchFailures))
    $script:kioskLaunchFailures++
    $script:kioskNextLaunch = [DateTime]::UtcNow.AddSeconds($delay)
    Start-StationTerminal
})
$kioskTimer.Start()

$contextMenu.Items.Add("-") | Out-Null

# Item: Exit Tray Icon
$itemExit = $contextMenu.Items.Add("Exit Tray Icon")
$itemExit.add_Click({
    $kioskTimer.Stop()
    $notifyIcon.Visible = $false
    $notifyIcon.Dispose()
    [System.Windows.Forms.Application]::Exit()
})

$notifyIcon.ContextMenuStrip = $contextMenu

# Double click launches dashboard
$notifyIcon.add_DoubleClick({
    Start-Process "$agentUrl/"
})

# Display initial balloon
$notifyIcon.ShowBalloonTip(4000, "Heimdall Industrial Edge Agent", "Agent running with Beckhoff TwinCAT ADS simulation & OPC client active.", [System.Windows.Forms.ToolTipIcon]::Info)

# Run application message loop
[System.Windows.Forms.Application]::Run()
