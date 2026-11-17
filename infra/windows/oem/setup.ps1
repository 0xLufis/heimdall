# ==============================================================================
# Heimdall Windows 10 LTSC Test Node Provisioning Script
# Industrial OT Environment: Beckhoff TwinCAT ADS Runtime, OPC UA, & Heimdall Agent
# ==============================================================================

$ErrorActionPreference = "Continue"

Write-Output "[Heimdall] Starting Windows 10 LTSC Industrial Provisioning..."

# 1. Configure WinRM (Windows Remote Management) & Industrial OT Firewall Rules
try {
    Write-Output "[Heimdall] Configuring WinRM and Industrial OT Firewall..."
    Set-Service WinRM -StartupType Automatic
    Start-Service WinRM
    Enable-PSRemoting -Force -SkipNetworkProfileCheck

    winrm set winrm/config/service/auth '@{Basic="true"}'
    winrm set winrm/config/service '@{AllowUnencrypted="true"}'
    winrm set winrm/config/winrs '@{MaxMemoryPerShellMB="1024"}'
    
    # Configure Windows Firewall
    New-NetFirewallRule -Name "Heimdall_WinRM" -DisplayName "Heimdall WinRM HTTP" -Protocol TCP -LocalPort 5985 -Action Allow -Profile Any -ErrorAction SilentlyContinue
    New-NetFirewallRule -Name "Heimdall_Agent_Config" -DisplayName "Heimdall Agent Configurator" -Protocol TCP -LocalPort 5998 -Action Allow -Profile Any -ErrorAction SilentlyContinue
    New-NetFirewallRule -Name "Heimdall_SSH" -DisplayName "Heimdall OpenSSH" -Protocol TCP -LocalPort 22 -Action Allow -Profile Any -ErrorAction SilentlyContinue
    New-NetFirewallRule -Name "Heimdall_TwinCAT_ADS" -DisplayName "Beckhoff TwinCAT ADS Protocol" -Protocol TCP -LocalPort 48898 -Action Allow -Profile Any -ErrorAction SilentlyContinue
    New-NetFirewallRule -Name "Heimdall_OPC_UA" -DisplayName "OPC Unified Architecture (OPC UA)" -Protocol TCP -LocalPort 4840 -Action Allow -Profile Any -ErrorAction SilentlyContinue
    Write-Output "[Heimdall] WinRM and Firewall rules configured (5985, 5998, 22, 48898, 4840)."

    # Configure hosts entry for host backend connectivity
    $hostsPath = 'C:\Windows\System32\drivers\etc\hosts'
    if (-not (Select-String -Path $hostsPath -Pattern 'backend' -SimpleMatch -ErrorAction SilentlyContinue)) {
        Add-Content -Path $hostsPath -Value "`r`n172.18.0.1 backend" -Force
    }
} catch {
    Write-Warning "[Heimdall] WinRM / Firewall configuration notice: $_"
}

# 2. Setup Heimdall Data Directories
Write-Output "[Heimdall] Initializing Heimdall directories..."
$DataDir = "C:\ProgramData\Heimdall"
$AppDir = "C:\Heimdall\Agent"
$TrayDir = "C:\Heimdall"
New-Item -ItemType Directory -Force -Path $DataDir | Out-Null
New-Item -ItemType Directory -Force -Path $AppDir | Out-Null
New-Item -ItemType Directory -Force -Path $TrayDir | Out-Null

# Local API key of this dev VM's agent (state-changing routes on :5998 require it). A machine-wide
# variable so the agent (SYSTEM) and the tray icon (interactive user) both see it; host tooling uses
# the same default. Dev VM only: a real installation lets the agent generate local-api.key.
$LocalApiKey = if ($env:HEIMDALL_LOCAL_API_KEY) { $env:HEIMDALL_LOCAL_API_KEY } else { "heimdall-dev-local-api-key" }
[Environment]::SetEnvironmentVariable("HEIMDALL_LOCAL_API_KEY", $LocalApiKey, "Machine")
$env:HEIMDALL_LOCAL_API_KEY = $LocalApiKey

# 3. Seed Realistic Industrial OT Metadata (Beckhoff TwinCAT 3 & EtherCAT)
Write-Output "[Heimdall] Seeding industrial OT registry hierarchy..."
try {
    # Beckhoff Real-Time Driver Service
    $TcKey = "HKLM:\SYSTEM\CurrentControlSet\Services\TcRTime"
    if (-not (Test-Path $TcKey)) { New-Item -Path $TcKey -Force | Out-Null }
    Set-ItemProperty -Path $TcKey -Name "DisplayName" -Value "TwinCAT Real-Time Driver" -Force
    Set-ItemProperty -Path $TcKey -Name "Description" -Value "Beckhoff TwinCAT 3 Real-Time Kernel Module (Ring-0 Scheduler)" -Force
    Set-ItemProperty -Path $TcKey -Name "Start" -Value 2 -Force
    Set-ItemProperty -Path $TcKey -Name "LatencyLimitUs" -Value 15 -Force
    Set-ItemProperty -Path $TcKey -Name "DedicatedCores" -Value 1 -Force

    # Beckhoff TwinCAT Version & Router Configuration
    $TcVersionKey = "HKLM:\SOFTWARE\Beckhoff\TwinCAT3"
    if (-not (Test-Path $TcVersionKey)) { New-Item -Path $TcVersionKey -Force | Out-Null }
    Set-ItemProperty -Path $TcVersionKey -Name "CurrentVersion" -Value "3.1.4026.11" -Force
    Set-ItemProperty -Path $TcVersionKey -Name "AmsNetId" -Value "5.80.201.44.1.1" -Force
    Set-ItemProperty -Path $TcVersionKey -Name "TargetRuntime" -Value "TwinCAT PLC (Port 851)" -Force

    # Beckhoff EtherCAT Master & I/O Coupler Devices
    $TcIoKey = "HKLM:\SOFTWARE\Beckhoff\TwinCAT3\System\IoDevices"
    if (-not (Test-Path $TcIoKey)) { New-Item -Path $TcIoKey -Force | Out-Null }
    Set-ItemProperty -Path $TcIoKey -Name "Master1_Type" -Value "EtherCAT Master (Device 1)" -Force
    Set-ItemProperty -Path $TcIoKey -Name "Master1_BusCoupler" -Value "EK1100 EtherCAT Coupler" -Force
    Set-ItemProperty -Path $TcIoKey -Name "Master1_Terminals" -Value "EL1008 (DI 8ch), EL2008 (DO 8ch), EL3104 (AI 4ch +-10V)" -Force
    Set-ItemProperty -Path $TcIoKey -Name "Master1_CycleTimeUs" -Value 1000 -Force

    # OPC UA Server Mock Configuration
    $OpcKey = "HKLM:\SOFTWARE\OPC\UnifiedArchitecture"
    if (-not (Test-Path $OpcKey)) { New-Item -Path $OpcKey -Force | Out-Null }
    Set-ItemProperty -Path $OpcKey -Name "DefaultEndpoint" -Value "opc.tcp://127.0.0.1:4840" -Force
    Set-ItemProperty -Path $OpcKey -Name "SecurityPolicies" -Value "None,Basic256Sha256" -Force

    # Ensure MachineGuid exists in Cryptography
    $CryptoKey = "HKLM:\SOFTWARE\Microsoft\Cryptography"
    if (Test-Path $CryptoKey) {
        $guid = (Get-ItemProperty -Path $CryptoKey -Name "MachineGuid" -ErrorAction SilentlyContinue).MachineGuid
        if (-not $guid) {
            Set-ItemProperty -Path $CryptoKey -Name "MachineGuid" -Value ([guid]::NewGuid().ToString()) -Force
        }
    }

    # Seed realistic installed industrial OT software in Windows Uninstall registry
    $UninstallBase = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall"
    $packages = @(
        @{ Key = "Beckhoff_TwinCAT_3"; DisplayName = "Beckhoff TwinCAT 3.1"; DisplayVersion = "3.1.4026.11"; Publisher = "Beckhoff Automation GmbH & Co. KG" },
        @{ Key = "TwinCAT_ADS_Router"; DisplayName = "TwinCAT ADS Communication Router"; DisplayVersion = "3.1.4026.11"; Publisher = "Beckhoff Automation GmbH & Co. KG" },
        @{ Key = "OPC_UA_Server_Runtime"; DisplayName = "OPC UA Server & Gateway Runtime"; DisplayVersion = "1.05.02"; Publisher = "OPC Foundation" },
        @{ Key = "DotNet_Runtime_10"; DisplayName = "Microsoft .NET Runtime - 10.0.0 (x64)"; DisplayVersion = "10.0.0"; Publisher = "Microsoft Corporation" },
        @{ Key = "VCRedist_2015_2022_x64"; DisplayName = "Microsoft Visual C++ 2015-2022 Redistributable (x64)"; DisplayVersion = "14.40.33810"; Publisher = "Microsoft Corporation" },
        @{ Key = "Heimdall_Industrial_Agent"; DisplayName = "Heimdall Industrial Edge Agent Daemon"; DisplayVersion = "1.1.0"; Publisher = "Heimdall Solutions" }
    )
    foreach ($pkg in $packages) {
        $pKey = "$UninstallBase\$($pkg.Key)"
        if (-not (Test-Path $pKey)) { New-Item -Path $pKey -Force | Out-Null }
        Set-ItemProperty -Path $pKey -Name "DisplayName" -Value $pkg.DisplayName -Force
        Set-ItemProperty -Path $pKey -Name "DisplayVersion" -Value $pkg.DisplayVersion -Force
        Set-ItemProperty -Path $pKey -Name "Publisher" -Value $pkg.Publisher -Force
    }

    Write-Output "[Heimdall] Industrial OT registry seeded (TwinCAT 3.1.4026.11, EtherCAT EK1100, OPC UA 4840, Installed Packages)."
} catch {
    Write-Warning "[Heimdall] Notice while seeding registry keys: $_"
}

# 4. Generate Default Agent Configuration in C:\ProgramData\Heimdall\agent.json
$DefaultConfig = @{
    ConfigSchemaVersion = "1.1.0"
    BackendUrl = "http://backend:5001"
    AuthType = "NoAuth"
    AllowRemoteExecution = $true
    # Dev-feature build only, and not in the Production environment (the default).
    AllowUnsignedCommands = $true
    Environment = "Development"
    EnforceHardwareBinding = $false
    SpoolEncryptionMode = "Plaintext"
    HeartbeatIntervalSeconds = 5
    HardwarePollIntervalSeconds = 30
    AdsAmsNetId = "5.80.201.44.1.1"
    AdsPort = 48898
    OpcUaEndpoint = "opc.tcp://127.0.0.1:4840"
} | ConvertTo-Json -Depth 5

Set-Content -Path "$DataDir\agent.json" -Value $DefaultConfig -Force
Write-Output "[Heimdall] Default agent.json written to $DataDir\agent.json"

# 4b. Keep the agent's configuration, state and spool across restarts on write-filtered images (UWF).
# No-op without UWF (the stock dev VM); see docs/DEPLOYMENT_HA.md section 4.
if (Test-Path "C:\OEM\Set-HeimdallUwfExclusions.ps1") {
    try {
        & "C:\OEM\Set-HeimdallUwfExclusions.ps1" -ConfigDir $DataDir -StateDir "$DataDir\state" -SpoolDir "$AppDir\telemetry_spool"
    } catch {
        Write-Warning "[Heimdall] UWF exclusions could not be added: $_"
    }
}

# 5. Copy Tray Icon Runner (+ the station terminal launcher it opens) and Register for Interactive Login
if (Test-Path "C:\OEM\HeimdallTrayRunner.ps1") {
    Copy-Item -Path "C:\OEM\HeimdallTrayRunner.ps1" -Destination "C:\Heimdall\HeimdallTrayRunner.ps1" -Force
    if (Test-Path "C:\OEM\Start-HeimdallTerminal.ps1") {
        Copy-Item -Path "C:\OEM\Start-HeimdallTerminal.ps1" -Destination "C:\Heimdall\Start-HeimdallTerminal.ps1" -Force
    }
    # Register in Run registry key so the tray icon appears when interactive desktop session starts
    $RunKey = "HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Run"
    Set-ItemProperty -Path $RunKey -Name "HeimdallTrayIcon" -Value "powershell.exe -WindowStyle Hidden -NoProfile -ExecutionPolicy Bypass -File C:\Heimdall\HeimdallTrayRunner.ps1" -Force
    Write-Output "[Heimdall] Taskbar tray runner registered for interactive desktop sessions."
}

# 6. Create Background Daemon Auto-Start Watcher
$LauncherScript = @"
`$ErrorActionPreference = 'Continue'
`$SourcePath = 'C:\Users\Docker\Desktop\Shared\agent'
`$TargetPath = 'C:\Heimdall\Agent'

Write-Host '[Watcher] Waiting for agent binary in ' + `$SourcePath
while (`$true) {
    if (Test-Path "`$SourcePath\heimdall-agent.exe") {
        Write-Host '[Watcher] Binary detected. Syncing and launching...'
        Copy-Item -Path "`$SourcePath\*" -Destination `$TargetPath -Recurse -Force -ErrorAction SilentlyContinue
        
        # Published to the Docker host (loopback-only there), so bind all interfaces explicitly.
        `$env:AGENT_URLS = 'http://0.0.0.0:5998'
        `$env:Backend__Url = 'http://backend:5001'
        `$env:MQTT_BROKER_HOST = 'backend'
        `$env:MQTT_BROKER_PORT = '1883'
        `$env:DOTNET_ENVIRONMENT = 'Development'
        
        Set-Location `$TargetPath
        Start-Process -FilePath "`$TargetPath\heimdall-agent.exe" -ArgumentList '--urls http://0.0.0.0:5998' -Wait
    }
    Start-Sleep -Seconds 3
}
"@

Set-Content -Path "C:\Heimdall\watcher.ps1" -Value $LauncherScript -Force

# Create Scheduled Task to run daemon watcher at startup with highest privileges
try {
    $Action = New-ScheduledTaskAction -Execute "powershell.exe" -Argument "-NoProfile -ExecutionPolicy Bypass -File C:\Heimdall\watcher.ps1"
    $Trigger = New-ScheduledTaskTrigger -AtStartup
    $Principal = New-ScheduledTaskPrincipal -UserId "SYSTEM" -LogonType ServiceAccount -RunLevel Highest
    Register-ScheduledTask -TaskName "HeimdallAgentWatcher" -Action $Action -Trigger $Trigger -Principal $Principal -Force
    Start-ScheduledTask -TaskName "HeimdallAgentWatcher" -ErrorAction SilentlyContinue
    Write-Output "[Heimdall] Agent launcher scheduled task registered."
} catch {
    Write-Warning "[Heimdall] Scheduled task registration notice: $_"
}

# 7. Write Ready Sentinel File
Set-Content -Path "C:\heimdall_ready.txt" -Value "READY - $(Get-Date -Format 'o') - ADS:48898 OPC:4840" -Force
Write-Output "[Heimdall] Industrial provisioning complete. Ready sentinel written to C:\heimdall_ready.txt"
