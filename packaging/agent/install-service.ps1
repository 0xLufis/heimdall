<#
.SYNOPSIS
    Installs the Heimdall Industrial Edge Agent as a native Windows Service.
.DESCRIPTION
    Registers HeimdallAgent.exe with the Windows Service Control Manager,
    configures automatic recovery actions, and starts the service.
    Installs default-config.json as %ProgramData%\Heimdall\agent.json (the file the agent reads)
    unless a configuration exists there already.
.PARAMETER BinaryPath
    The agent executable to install. Default: HeimdallAgent.exe next to this script.
#>
[CmdletBinding()]
param (
    # Defaults that use the script's directory are set below: Windows PowerShell 5.1 leaves the script root
    # empty while it evaluates param() defaults ("Binary not found at '\HeimdallAgent.exe'").
    [string]$BinaryPath,
    [string]$InstallDir = "C:\Program Files\Heimdall\Agent",
    [string]$ServiceName = "HeimdallAgent",
    [string]$DisplayName = "Heimdall Industrial Edge Telemetry Agent"
)

$ErrorActionPreference = "Stop"

$ScriptDir = if ($PSScriptRoot) { $PSScriptRoot } else { Split-Path -Parent $MyInvocation.MyCommand.Path }
if (-not $BinaryPath) {
    $BinaryPath = Join-Path $ScriptDir "HeimdallAgent.exe"
}
# Where the agent reads agent.json (AgentPaths: %ProgramData%\Heimdall), not the install directory.
$ConfigDir = Join-Path $env:ProgramData "Heimdall"

# Verify administrator rights
$currentPrincipal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "This script must be executed in an elevated PowerShell session (Run as Administrator)."
    exit 1
}

Write-Host "=== Installing Heimdall Industrial Edge Agent (Windows Service) ===" -ForegroundColor Cyan

if (-not (Test-Path $BinaryPath)) {
    Write-Error "Binary not found at '$BinaryPath'."
    exit 1
}

# An existing service is stopped first: its running binary cannot be replaced (upgrade / reinstall).
$existingService = Get-Service -Name $ServiceName -ErrorAction SilentlyContinue
if ($existingService) {
    # The service reports STOPPED before its process has exited: wait for the process too.
    $existingPid = (Get-CimInstance Win32_Service -Filter "Name='$ServiceName'").ProcessId
    Write-Host "Stopping existing service '$ServiceName'..."
    Stop-Service -Name $ServiceName -Force -ErrorAction SilentlyContinue
    if ($existingPid) {
        Wait-Process -Id $existingPid -Timeout 30 -ErrorAction SilentlyContinue
    }
    Write-Host "Removing existing service registration..."
    sc.exe delete $ServiceName | Out-Null
    Start-Sleep -Seconds 2
}

# Create installation directory
if (-not (Test-Path $InstallDir)) {
    Write-Host "Creating installation directory at $InstallDir..."
    New-Item -ItemType Directory -Force -Path $InstallDir | Out-Null
}

# Copy binary and configuration
$TargetExe = Join-Path $InstallDir "HeimdallAgent.exe"
Write-Host "Copying binary to $TargetExe..."
Copy-Item -Path $BinaryPath -Destination $TargetExe -Force

# The configuration directory holds credentials (agent.json: PLC and broker passwords, the extension API
# key, plugin secrets) and, below it, the state (local API key, spool key): only SYSTEM (the service) and
# Administrators may read it. Without this it inherits %ProgramData%'s "Users: read". Inherited entries of
# files inside follow (no /T: the explicit LocalService grant on the kiosk browser profile stays).
if (-not (Test-Path $ConfigDir)) {
    New-Item -ItemType Directory -Force -Path $ConfigDir | Out-Null
}
Write-Host "Restricting $ConfigDir to SYSTEM and Administrators..."
& icacls.exe $ConfigDir /inheritance:r /grant:r "*S-1-5-18:(OI)(CI)F" "*S-1-5-32-544:(OI)(CI)F" /C /Q | Out-Null
if ($LASTEXITCODE -ne 0) {
    Write-Warning "Could not restrict $ConfigDir (icacls exit code $LASTEXITCODE); agent.json may be readable by every local user."
}

$DefaultConfig = Join-Path $ScriptDir "default-config.json"
if (Test-Path $DefaultConfig) {
    $TargetConfig = Join-Path $ConfigDir "agent.json"
    if (Test-Path $TargetConfig) {
        Write-Host "Keeping the existing configuration $TargetConfig."
    } else {
        if (-not (Test-Path $ConfigDir)) {
            New-Item -ItemType Directory -Force -Path $ConfigDir | Out-Null
        }
        Write-Host "Copying default configuration to $TargetConfig..."
        Copy-Item -Path $DefaultConfig -Destination $TargetConfig
    }
}

# Event Log source of the agent's log (Warning and above, Application log): registered here because the service
# account may not create one. Re-running the script keeps an existing registration.
$EventLogSource = "Heimdall Agent"
if (-not [System.Diagnostics.EventLog]::SourceExists($EventLogSource)) {
    Write-Host "Registering Event Log source '$EventLogSource' in the Application log..."
    [System.Diagnostics.EventLog]::CreateEventSource($EventLogSource, "Application")
}

# Create Windows Service
Write-Host "Creating Windows Service '$ServiceName'..."
New-Service -Name $ServiceName `
            -BinaryPathName "`"$TargetExe`"" `
            -DisplayName $DisplayName `
            -Description "Monitors industrial automation hardware, SCADA files, OPC UA, and Beckhoff ADS telemetry." `
            -StartupType Automatic

# Configure recovery actions (restart on failure after 5s, 10s, 60s)
Write-Host "Configuring automatic service recovery policy..."
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/10000/restart/60000 | Out-Null
# Also apply them when the service stops itself with a non-zero exit code (supervised restart, exit code 75).
& sc.exe failureflag $ServiceName 1 | Out-Null

# Write-filtered devices (UWF): exclude the agent's configuration, state and spool so they survive restarts.
# The script does nothing when UWF is not present.
$UwfScript = Join-Path $ScriptDir "Set-HeimdallUwfExclusions.ps1"
if (Test-Path $UwfScript) {
    try {
        & $UwfScript -SpoolDir (Join-Path $InstallDir "telemetry_spool")
    } catch {
        Write-Warning "UWF exclusions could not be added ($_). Add them before relying on this device: see docs/DEPLOYMENT_HA.md section 4."
    }
}

# Start service
Write-Host "Starting service '$ServiceName'..."
Start-Service -Name $ServiceName

Write-Host "=== Heimdall Agent Service Installed and Running Successfully ===" -ForegroundColor Green
Get-Service -Name $ServiceName
