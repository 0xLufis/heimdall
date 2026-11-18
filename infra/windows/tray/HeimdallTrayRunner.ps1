# ==============================================================================
# Heimdall Industrial Edge Agent Taskbar System Tray Runner
# Runs as an interactive taskbar notification tray icon in Windows environments.
# Shows what the agent reports about itself (GET /api/status, refreshed every 15 s) and gives quick access to the
# agent's web dashboard, an immediate telemetry report, the station terminal and, on dev builds that run the ADS
# simulation, its RUN / STOP toggle.
# Keep this file ASCII: Windows PowerShell 5.1 reads a script without BOM in the ANSI code page (cp1252),
# where the UTF-8 bytes of emoji include 0x93/0x94 (curly quotes) that end PowerShell strings early.
# ==============================================================================

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

# 127.0.0.1, not localhost: Windows resolves localhost to ::1 first, the agent listens on IPv4 (127.0.0.1 by default),
# and the 2 s timeouts below expire before PowerShell 5.1 falls back to IPv4 (seen on the Windows test VM, 2026-11-14:
# every launch-spec request timed out, so the tray never opened the terminal window).
$agentUrl = "http://127.0.0.1:5998"

# Key for the agent's state-changing routes (trigger report, ADS toggle, terminal reload): HEIMDALL_LOCAL_API_KEY,
# else the key file the agent generates in its state directory (readable by elevated administrators only).
function Get-LocalApiHeaders {
    $key = $env:HEIMDALL_LOCAL_API_KEY
    if (-not $key) {
        $stateDir = if ($env:HEIMDALL_STATE_DIR) { $env:HEIMDALL_STATE_DIR } else { Join-Path $env:ProgramData "Heimdall\state" }
        try { $key = (Get-Content -LiteralPath (Join-Path $stateDir "local-api.key") -Raw -ErrorAction Stop).Trim() } catch { $key = $null }
    }
    if ($key) { return @{ "X-Heimdall-Local-Key" = $key } }
    return @{}
}

# Nothing authenticates the agent to the tray: while the agent is stopped any local user could listen on its port.
# The launch spec (it decides which browser this tray starts as the operator) is used, and the local API key is
# sent, only when every listener on that port is the HeimdallAgent service (same check in Start-HeimdallTerminal.ps1).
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

# Calls one of the agent's state-changing routes with the local API key. The key goes only to the HeimdallAgent
# service: whoever listens on the agent's port while it is stopped would otherwise collect it.
function Invoke-AgentAction([string]$Path, [int]$TimeoutSec) {
    if (-not (Test-AgentListener $agentUrl "HeimdallAgent")) {
        throw "the agent's port is not held by the HeimdallAgent service, so the local API key was not sent"
    }
    return Invoke-RestMethod -Uri "$agentUrl$Path" -Method Post -Headers (Get-LocalApiHeaders) -TimeoutSec $TimeoutSec
}

# What the agent reports about itself (GET /api/status needs no key); $null when it does not answer.
function Get-AgentStatus {
    try { return Invoke-RestMethod -Uri "$agentUrl/api/status" -TimeoutSec 2 } catch { return $null }
}

# The status as lines of text, taken only from what the agent reported: short lines for the tooltip, long ones for
# the balloon and the summary. The ADS line appears only while the agent runs the dev build's ADS simulation.
function Get-AgentStatusLines($Status, [switch]$Long) {
    if (-not $Status) { return @("Agent not reachable") }
    $lines = @()
    $mqttUp = [bool]($Status.mqtt -and $Status.mqtt.isConnected)
    if ($Long) {
        $mqttState = "not connected"
        if ($mqttUp) { $mqttState = "connected" }
        $lines += "MQTT broker $($Status.mqtt.brokerHost):$($Status.mqtt.brokerPort): $mqttState"
    } elseif ($mqttUp) {
        $lines += "MQTT connected"
    } else {
        $lines += "MQTT offline"
    }
    $drivers = @($Status.plcDrivers | Where-Object { $_ })
    if ($drivers.Count -gt 0) {
        $connected = @($drivers | Where-Object { $_.connected }).Count
        if ($Long) { $lines += "PLC drivers connected: $connected of $($drivers.Count)" } else { $lines += "PLC $connected/$($drivers.Count) connected" }
    }
    if ($Status.ads) {
        if ($Long) { $lines += "ADS simulation (dev build): $($Status.ads.state)" } else { $lines += "ADS sim $($Status.ads.state)" }
    }
    return $lines
}

# NotifyIcon.Text takes at most 63 characters on .NET Framework (Windows PowerShell 5.1); longer text throws.
function Set-TrayText([string]$Text) {
    if ($Text.Length -gt 63) { $Text = $Text.Substring(0, 60) + "..." }
    $notifyIcon.Text = $Text
}

# Refreshes the tooltip and the menu from the agent's status; returns the status ($null: not reachable).
function Update-AgentStatus {
    $status = Get-AgentStatus
    Set-TrayText ("Heimdall Agent`n" + ((Get-AgentStatusLines $status) -join "`n"))
    # POST /api/ads/toggle exists only in dev builds running the ADS simulation (404 / 403 otherwise).
    $itemAds.Visible = [bool]($status -and $status.ads)
    return $status
}

# 1. Create Notification Tray Icon
$notifyIcon = New-Object System.Windows.Forms.NotifyIcon
Set-TrayText "Heimdall Agent"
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
        Invoke-AgentAction "/api/trigger-report" 3 | Out-Null
        $notifyIcon.ShowBalloonTip(3000, "Heimdall Telemetry", "Immediate report requested; the agent sends it to the backend over MQTT.", [System.Windows.Forms.ToolTipIcon]::Info)
    } catch {
        $notifyIcon.ShowBalloonTip(3000, "Heimdall Telemetry", "The report could not be requested: $_", [System.Windows.Forms.ToolTipIcon]::Warning)
    }
})

# Item: Toggle the simulated ADS state. Dev builds with the ADS simulation only: hidden until /api/status reports it.
$itemAds = $contextMenu.Items.Add("Toggle TwinCAT ADS State (RUN / STOP)")
$itemAds.Visible = $false
$itemAds.add_Click({
    try {
        $res = Invoke-AgentAction "/api/ads/toggle" 3
        $stateName = if ($res.state -eq 5) { "RUN" } else { "STOP" }
        $notifyIcon.ShowBalloonTip(3000, "TwinCAT ADS Simulation", "Simulated ADS state changed to $stateName", [System.Windows.Forms.ToolTipIcon]::Info)
    } catch {
        $notifyIcon.ShowBalloonTip(3000, "TwinCAT ADS Simulation", "The simulated ADS state could not be changed: $_", [System.Windows.Forms.ToolTipIcon]::Warning)
    }
    Update-AgentStatus | Out-Null
})

# Item: Show Status
$itemStatus = $contextMenu.Items.Add("View Agent Status Summary")
$itemStatus.add_Click({
    $status = Update-AgentStatus
    if (-not $status) {
        [System.Windows.Forms.MessageBox]::Show("Agent not reachable on $agentUrl.", "Heimdall Agent Status", [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Error) | Out-Null
        return
    }
    $lines = @("Host: $($status.hostname)", "Build: $($status.buildFlavor)") + @(Get-AgentStatusLines $status -Long) + @("Reports triggered since start: $($status.triggers.totalReports)")
    [System.Windows.Forms.MessageBox]::Show(($lines -join "`n"), "Heimdall Agent Status", [System.Windows.Forms.MessageBoxButtons]::OK, [System.Windows.Forms.MessageBoxIcon]::Information) | Out-Null
})

$contextMenu.Items.Add("-") | Out-Null

# Item: Station terminal (Edge/Chrome window). When the agent's kiosk browser plugin
# (heimdall.kiosk-browser) is enabled in Kiosk or App mode, Start-HeimdallTerminal.ps1 opens the window
# the agent describes (GET /api/kiosk/launch-spec): the agent runs as a Windows service in session 0 and
# cannot show windows on this desktop, so the visible window is opened here and the agent monitors and
# controls it over the loopback DevTools port. Otherwise the script's own parameters apply:
# HEIMDALL_STATION_ID (machine id) and, where used, HEIMDALL_TERMINAL_TOKEN / HEIMDALL_WEB_URL.
$terminalLauncher = Join-Path $PSScriptRoot "Start-HeimdallTerminal.ps1"

# The launch spec request carries no local API key: the launch spec needs none.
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
        Invoke-AgentAction "/api/plugins/heimdall.kiosk-browser/actions/reload" 5 | Out-Null
        $notifyIcon.ShowBalloonTip(2000, "Heimdall Terminal", "Terminal reloaded.", [System.Windows.Forms.ToolTipIcon]::Info)
    } catch {
        $notifyIcon.ShowBalloonTip(3000, "Heimdall Terminal", "Reload failed (kiosk browser not running, no local API key, or the port not held by the agent service): $_", [System.Windows.Forms.ToolTipIcon]::Warning)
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

# Keeps the tooltip and the ADS toggle in step with the agent's status.
$statusTimer = New-Object System.Windows.Forms.Timer
$statusTimer.Interval = 15000
$statusTimer.add_Tick({ Update-AgentStatus | Out-Null })
$statusTimer.Start()

$contextMenu.Items.Add("-") | Out-Null

# Item: Exit Tray Icon
$itemExit = $contextMenu.Items.Add("Exit Tray Icon")
$itemExit.add_Click({
    $kioskTimer.Stop()
    $statusTimer.Stop()
    $notifyIcon.Visible = $false
    $notifyIcon.Dispose()
    [System.Windows.Forms.Application]::Exit()
})

$notifyIcon.ContextMenuStrip = $contextMenu

# Double click launches dashboard
$notifyIcon.add_DoubleClick({
    Start-Process "$agentUrl/"
})

# Initial balloon: what the agent reports now, or that it does not answer.
$startStatus = Update-AgentStatus
if ($startStatus) {
    $notifyIcon.ShowBalloonTip(4000, "Heimdall Industrial Edge Agent", ("Agent running. " + ((Get-AgentStatusLines $startStatus -Long) -join "; ") + "."), [System.Windows.Forms.ToolTipIcon]::Info)
} else {
    $notifyIcon.ShowBalloonTip(4000, "Heimdall Industrial Edge Agent", "The agent does not answer on $agentUrl (stopped, or still starting).", [System.Windows.Forms.ToolTipIcon]::Warning)
}

# Run application message loop
[System.Windows.Forms.Application]::Run()
