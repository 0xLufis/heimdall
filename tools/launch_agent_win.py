"""Deploy the agent build in infra/windows/shared/agent to the Windows test VM and (re)start it.

When the VM has the HeimdallAgent Windows service (packaging/agent/install-service.ps1), the service is
stopped, pointed at the fresh build in C:\\Heimdall\\Agent and started again, with the dev VM environment
(AGENT_URLS, DOTNET_ENVIRONMENT=Development, backend host, local API key) in the service's Environment value.
Without the service the agent runs as a console process, as the provisioning watcher task starts it; the
watcher (HeimdallAgentWatcher) is stopped first so it does not start a second agent on port 5998.
See docs/WINDOWS_AGENT_TESTING.md.
"""

import os

import winrm

# Key for the agent's state-changing local API routes (same default as infra/windows/oem/setup.ps1).
LOCAL_API_KEY = os.environ.get("HEIMDALL_LOCAL_API_KEY", "heimdall-dev-local-api-key")

s = winrm.Session("http://127.0.0.1:5985/wsman", auth=("Docker", "Password123!"), transport="ntlm")

ps_script = r"""
$ProgressPreference = 'SilentlyContinue'
$env:HEIMDALL_LOCAL_API_KEY = '__LOCAL_API_KEY__'
$hostsPath = 'C:\Windows\System32\drivers\etc\hosts'
if (-not (Select-String -Path $hostsPath -Pattern 'backend' -SimpleMatch)) {
    Add-Content -Path $hostsPath -Value "`r`n172.18.0.1 backend"
}

$devEnvironment = @(
    'AGENT_URLS=http://0.0.0.0:5998',
    'Backend__Url=http://backend:5001',
    'MQTT_BROKER_HOST=backend',
    'MQTT_BROKER_PORT=1883',
    'DOTNET_ENVIRONMENT=Development',
    "HEIMDALL_LOCAL_API_KEY=$env:HEIMDALL_LOCAL_API_KEY"
)

# The provisioning watcher restarts a console agent whenever it exits; never run it next to another agent.
Stop-ScheduledTask -TaskName 'HeimdallAgentWatcher' -ErrorAction SilentlyContinue
$service = Get-Service -Name 'HeimdallAgent' -ErrorAction SilentlyContinue
if ($service) {
    Disable-ScheduledTask -TaskName 'HeimdallAgentWatcher' -ErrorAction SilentlyContinue | Out-Null
    Stop-Service -Name 'HeimdallAgent' -Force -ErrorAction SilentlyContinue
}
# 'App.Agent.Daemon' is the process name of agents built before the binary was named heimdall-agent.
Stop-Process -Name 'App.Agent.Daemon' -Force -ErrorAction SilentlyContinue
Stop-Process -Name 'heimdall-agent' -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1

Copy-Item -Path 'C:\Users\Docker\Desktop\Shared\agent\*' -Destination 'C:\Heimdall\Agent' -Recurse -Force
# Files of older builds the current one does not load: the App.Agent.Daemon.* binary of before the heimdall-agent
# name, and the App.Contracts / App.Lua.Sandbox assemblies of before the projects were renamed to Heimdall.*.
Remove-Item -Path 'C:\Heimdall\Agent\App.*' -Force -ErrorAction SilentlyContinue

$config = @{
    ConfigSchemaVersion = '1.0.0'
    BackendUrl = 'http://backend:5001'
    AuthType = 'NoAuth'
    AllowRemoteExecution = $true
    # Dev-feature build only, and not in the Production environment (the default).
    AllowUnsignedCommands = $true
    Environment = 'Development'
    EnforceHardwareBinding = $false
    SpoolEncryptionMode = 'Plaintext'
    HeartbeatIntervalSeconds = 5
} | ConvertTo-Json
Set-Content -Path 'C:\ProgramData\Heimdall\agent.json' -Value $config -Force

if ($service) {
    # The service runs the fresh multi-file build (just windows-build) from C:\Heimdall\Agent.
    sc.exe config HeimdallAgent binPath= '"C:\Heimdall\Agent\heimdall-agent.exe"' | Out-Null
    Set-ItemProperty -Path 'HKLM:\SYSTEM\CurrentControlSet\Services\HeimdallAgent' -Name Environment -Type MultiString -Value $devEnvironment
    Start-Service -Name 'HeimdallAgent'
    Start-Sleep -Seconds 3
    sc.exe queryex HeimdallAgent
} else {
    foreach ($entry in $devEnvironment) {
        $name, $value = $entry -split '=', 2
        Set-Item -Path "env:$name" -Value $value
    }
    Start-Process -FilePath 'C:\Heimdall\Agent\heimdall-agent.exe' -ArgumentList '--urls http://0.0.0.0:5998' -WorkingDirectory 'C:\Heimdall\Agent'
    Start-Sleep -Seconds 3
}

Get-Process | Where-Object { $_.ProcessName -in 'heimdall-agent', 'HeimdallAgent' } | Select-Object Id, ProcessName, Path, WorkingSet64
"""

r = s.run_ps(ps_script.replace("__LOCAL_API_KEY__", LOCAL_API_KEY.replace("'", "''")))
print("Exit code:", r.status_code)
print("Stdout:", r.std_out.decode())
if r.std_err:
    print("Stderr:", r.std_err.decode())
