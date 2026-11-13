import os

import winrm

# Key for the agent's state-changing local API routes (same default as infra/windows/oem/setup.ps1).
LOCAL_API_KEY = os.environ.get("HEIMDALL_LOCAL_API_KEY", "heimdall-dev-local-api-key")

s = winrm.Session('http://127.0.0.1:5985/wsman', auth=('Docker', 'Password123!'), transport='ntlm')

ps_script = r"""
$env:HEIMDALL_LOCAL_API_KEY = '__LOCAL_API_KEY__'
$hostsPath = 'C:\Windows\System32\drivers\etc\hosts'
if (-not (Select-String -Path $hostsPath -Pattern 'backend' -SimpleMatch)) {
    Add-Content -Path $hostsPath -Value "`r`n172.18.0.1 backend"
}

Stop-Process -Name 'App.Agent.Daemon' -Force -ErrorAction SilentlyContinue
Stop-Process -Name 'heimdall-agent' -Force -ErrorAction SilentlyContinue
Start-Sleep -Seconds 1

Remove-Item -Path 'C:\Heimdall\Agent\App.Agent.Daemon.*' -Force -ErrorAction SilentlyContinue
Copy-Item -Path 'C:\Users\Docker\Desktop\Shared\agent\*' -Destination 'C:\Heimdall\Agent' -Recurse -Force

$config = @{
    ConfigSchemaVersion = '1.0.0'
    BackendUrl = 'http://backend:5001'
    AuthType = 'NoAuth'
    AllowRemoteExecution = $true
    AllowUnsignedCommands = $true
    EnforceHardwareBinding = $false
    SpoolEncryptionMode = 'Plaintext'
    HeartbeatIntervalSeconds = 5
} | ConvertTo-Json
Set-Content -Path 'C:\ProgramData\Heimdall\agent.json' -Value $config -Force

$env:AGENT_URLS = 'http://0.0.0.0:5998'
$env:Backend__Url = 'http://backend:5001'
$env:MQTT_BROKER_HOST = 'backend'
$env:MQTT_BROKER_PORT = '1883'
$env:DOTNET_ENVIRONMENT = 'Development'

Start-Process -FilePath 'C:\Heimdall\Agent\heimdall-agent.exe' -ArgumentList '--urls http://0.0.0.0:5998' -WorkingDirectory 'C:\Heimdall\Agent'
Start-Sleep -Seconds 3

Get-Process -Name 'heimdall-agent' -ErrorAction SilentlyContinue | Select-Object Id, ProcessName, WorkingSet64
"""

r = s.run_ps(ps_script.replace("__LOCAL_API_KEY__", LOCAL_API_KEY.replace("'", "''")))
print("Exit code:", r.status_code)
print("Stdout:", r.std_out.decode())
if r.std_err:
    print("Stderr:", r.std_err.decode())
