# Windows Agent Docker Test Environment & Windows Endpoint Testing

This document details the architecture, configuration, and testing procedures for running the Heimdall Edge Agent daemon (`Heimdall.Agent.Daemon`) inside an automated Windows container on Linux.

---

## 1. Architectural Overview

Running Windows in a Linux Docker environment requires hardware-assisted full virtualization (QEMU/KVM) wrapped inside a container. The setup uses `dockurr/windows` as the base engine with customized OEM unattended provisioning.

```text
+----------------------------------------------------------------------------------------------------------------+
| Linux Host (KVM Accelerated)                                                                                   |
|                                                                                                                |
|  +-------------------------------+     dotnet publish      +-----------------------------------------------+   |
|  | src/agent/Heimdall.Agent.Daemon    | ----------------------> | ./infra/windows/shared/agent                  |   |
|  | (.NET 10 Daemon Source)       | win-x64, self-contained | (host mount, heimdall-agent.exe)              |   |
|  +-------------------------------+                         +-----------------------+-----------------------+   |
|                 |                                                                  |                           |
|                 |                                                                  v                           |
|  +-------------------------------+     WinRM (:5985)       +-----------------------------------------------+   |
|  | tools/test_windows_agent.py,  | ----------------------> | heimdall_windows_agent (Docker QEMU container)|   |
|  | tools/launch_agent_win.py     |                         |  - Windows 10 Enterprise LTSC (10l)           |   |
|  +--------------+----------------+     HTTP (:5998)        |  - WinRM Service & OpenSSH                    |   |
|                 |                  ----------------------> |  - Configurator HTTP API (:5998)              |   |
|                 | REST :5099 checks                        |  - Heimdall Agent Daemon Process              |   |
|                 |                                          |  - Tray runner, station terminal overlay      |   |
|                 v                                          |  - WMI, Registry, EventLog, DPAPI Store       |   |
|  +-------------------------------+                         +-----------------------+-----------------------+   |
|  | Heimdall backend              | <===============================================+                           |
|  | (host process or the          |   MQTT 5 telemetry & commands via backend:1883                              |
|  | heimdall_backend container)   |   (the VM resolves "backend" to the Docker host gateway)                    |
|  | REST :5099 / :5001            |                                                                             |
|  | MQTT 5 broker :1883           |                                                                             |
|  +-------------------------------+                                                                             |
+----------------------------------------------------------------------------------------------------------------+
```

### Why Windows 10 LTSC (`10l`)?

- **Low RAM Footprint**: Idle memory is only ~1.2 GB - 1.8 GB (compared to 3.5+ GB on Windows 11).
- **Intact Subsystems**: Unlike stripped third-party ISOs (e.g. Tiny10), Windows 10 LTSC retains 100% of official Microsoft WMI providers (`System.Management`), Windows Event Log channels, WinRM services, and Cryptography / DPAPI providers.
- **Enterprise & EULA Compliance**: Adheres to Heimdall's engineering guidelines (`AGENTS.MD`), complying with Microsoft Evaluation terms, NIS2, and TISAX auditability.

---

## 2. Directory Structure

```text
infra/windows/
├── Dockerfile           # Extends dockurr/windows:latest with Windows 10 LTSC defaults
├── oem/
│   ├── install.bat      # Windows SetupComplete hook executing setup.ps1
│   ├── setup.ps1        # WinRM, Firewall, Beckhoff mock registry, daemon watcher, tray runner registration
│   └── Set-HeimdallUwfExclusions.ps1 # UWF exclusions (no-op without UWF)
├── shared/              # Bi-directional host-guest shared mount (C:\Users\Docker\Desktop\Shared in Windows)
│   └── agent/           # Compiled self-contained win-x64 agent binaries (heimdall-agent.exe)
├── tray/                # Copied into the image's /oem next to setup.ps1, installed to C:\Heimdall (Run key)
│   ├── HeimdallTrayRunner.ps1     # Taskbar tray icon (agent dashboard, triggers, terminal overlay / agent-managed kiosk window)
│   └── Start-HeimdallTerminal.ps1 # Station terminal overlay launcher (see section 7)
└── storage/             # Persistent QEMU virtual disk (ignored by Git)
```

---

## 3. Network Ports & Services

| Port | Service | Description | Credentials |
| ------ | --------- | ------------- | ------------- |
| `8006` | Web VNC Viewer | Interactive browser-based display of the Windows desktop | N/A |
| `3389` | RDP | Windows Remote Desktop Protocol | `Docker` / `Password123!` |
| `5985` | WinRM HTTP | Windows Remote Management for headless CLI automation | `Docker` / `Password123!` |
| `5998` | Agent local API | Heimdall Agent HTTP API (dashboard, `/api/status`, `/api/config`); published on the host's loopback only | Writes: header `X-Heimdall-Local-Key` (see below) |
| `2222` | OpenSSH | In-guest Secure Shell access | `Docker` / `Password123!` |

---

## 4. Quick Start Guide

### Prerequisites

- Linux host with Intel VT-x or AMD-V enabled in BIOS/UEFI.
- `/dev/kvm` accessible to user/docker.
- .NET 10 SDK and Docker Compose.

### Step 1: Check Prerequisites & Compile Agent for Windows

```bash
python3 tools/test_windows_agent.py --check-prereqs
just windows-build
```

This builds a self-contained `win-x64` executable `heimdall-agent.exe` (the project's `AssemblyName`) directly into `infra/windows/shared/agent/`, with the dev features (`-p:HeimdallDevFeatures=true`): the VM runs the agent's ADS / OPC UA simulation servers, which a plain Release build does not contain.

### Step 2: Start the Windows Container

The Windows container is gated under the `windows` profile in `docker-compose.yml`; `just windows-start` builds the agent first when `heimdall-agent.exe` is missing:

```bash
just windows-start
```

*Note: First boot will download the official Windows 10 LTSC image and execute the automated unattended setup. You can observe progress in your web browser at `http://localhost:8006`.*

### Step 3: Check Container Status

```bash
just windows-status      # = python3 tools/test_windows_agent.py --status
```

---

## 5. Running the Tests

### A. Backend Windows Invariant Integration Tests (xUnit)

Validates that the backend MQTT telemetry pipeline accurately ingests and persists Windows-specific WMI UUIDs, `C:\` disk metrics, EventLog items, Beckhoff RT drivers, and command queues:

```bash
dotnet test tests/backend/Heimdall.Backend.Tests/Heimdall.Backend.Tests.csproj --filter "FullyQualifiedName~WindowsEndpointTelemetryTests"
```

### B. Live Windows Endpoint Integration Suite

Validates reachability and hits the agent's HTTP endpoint and backend registration:

```bash
python3 tests/integration/test_windows_endpoint.py
```

### C. Direct Agent HTTP Configurator Query

Once the agent daemon is active in the Windows container, hit its embedded HTTP API:

```bash
curl -s http://localhost:5998/api/config | jq .   # secrets (ExtensionApiKey, ...) come back as "***"
curl -s -X POST http://localhost:5998/api/config \
  -H 'Content-Type: application/json' \
  -H "X-Heimdall-Local-Key: ${HEIMDALL_LOCAL_API_KEY:-heimdall-dev-local-api-key}" \
  -d '{"backendUrl":"http://backend:5001"}'
```

The agent binds `http://127.0.0.1:5998` unless `AGENT_URLS` is set. Inside the VM the watcher
(`setup.ps1`) and `tools/launch_agent_win.py` set `AGENT_URLS=http://0.0.0.0:5998` so the port can be
published, and Compose publishes it on the host's loopback only. State-changing routes
(`POST /api/config`, `POST /api/trigger-report`, `POST /api/ads/toggle`, `GET /api/diagnostics/dump`)
require the local API key in `X-Heimdall-Local-Key`. The VM uses `HEIMDALL_LOCAL_API_KEY`, set
machine-wide by `setup.ps1` (default `heimdall-dev-local-api-key`, or the value of
`HEIMDALL_LOCAL_API_KEY` at setup time); `launch_agent_win.py` and `tests/integration/test_windows_endpoint.py`
read the same variable on the host with the same default. The tray icon sends it too (or, without
the variable, reads `%ProgramData%\Heimdall\state\local-api.key`, which only elevated administrators can read),
but only while every listener on port 5998 is the `HeimdallAgent` service: with the watcher's agent started from the
scheduled task (a console process) its *Trigger*, *Toggle ADS* and *Reload* items refuse to send the key and say so;
the agent installed as the service (`tools/launch_agent_win.py`) gets them.
A real installation leaves the variable unset: the agent then generates `local-api.key` in its state directory.

### D. PLC Drivers on the Windows Agent

The VM has no PLC. The agent's dev features still start the simulated ADS server (port 48898) and the
OPC UA `HEL`/`ACK` listener (port 4840); neither is a driver target. To exercise the real drivers
(`PlcDrivers` in `agent.json`, `docs/architecture/EDGE_AGENT_AND_PROTOCOLS.md` 7.1-7.6):

- **OPC UA**: run the OPC PLC simulation server on the host
  (`docker run -d --rm --name opcplc -p 50000:50000 mcr.microsoft.com/iotedge/opc-plc:2.15.13 --pn=50000 --autoaccept --unsecuretransport`)
  and point a driver at `opc.tcp://<host IP>:50000` with `SecurityPolicy`/`SecurityMode` `None`
  (the VM's `agent.json` says `"Environment": "Development"`, written by `setup.ps1` and `tools/launch_agent_win.py`;
  `DOTNET_ENVIRONMENT` does not count for this, and in `Production` `AllowUnsecured: true` is required) and node ids such as `nsu=http://microsoft.com/Opc/OpcPlc/;s=StepUp`. For
  `Basic256Sha256`, copy the refused server certificate from
  `%ProgramData%\Heimdall\state\opcua\pki\rejected\certs` into `TrustedServerCertificatesPem`.
- **Modbus TCP**: any Modbus TCP simulator reachable from the VM (for example `pymodbus` on the host).
- **ADS**: `RouterMode: "System"` needs TwinCAT XAR or the TwinCAT ADS router on the VM, which the
  image does not install; `Embedded` cannot run there because the dev ADS simulation server holds port
  48898. Real ADS connectivity is untested.

`GET /api/status` lists each driver under `plcDrivers` (state, last read and publish, read / error /
reconnect counts, last error); the dashboard shows them in the *PLC Drivers* card, and the system report
carries them to the backend (`client_pcs.system_metadata.PlcDrivers`), where the web app's Client PCs page
shows them in the selected controller's *PLC Drivers* panel.

---

## 6. Customization

You can override default settings via environment variables in `.env` or CLI:

```bash
# Use Tiny10 instead of Windows 10 LTSC
WIN_VERSION="tiny10" docker compose --profile windows up -d windows-agent

# Use Windows 11 LTSC with 4GB RAM
WIN_VERSION="11l" WIN_RAM="4G" docker compose --profile windows up -d windows-agent
```

---

## 7. Station Terminal Overlay on the IPC

The kiosk terminal page (`/terminal/machine/<machine id>`) can run next to or over the machine HMI
in a small, always-on-top browser window. `infra/windows/tray/Start-HeimdallTerminal.ps1` opens it:

- Microsoft Edge (or Google Chrome) in app mode, `--app=<terminal url>`: no tabs, no address bar.
  This is a normal, chromeless window. A *headless* browser has no window at all, so it cannot be
  an overlay.
- Its own browser profile (`%LOCALAPPDATA%\Heimdall\TerminalBrowser`, `-UserDataDir`), so the
  terminal never shares cookies or tabs with a normal browser.
- Window size and position (`-Width 420 -Height 700`, docked to the right edge, or `-Dock Left`,
  `-X`/`-Y`), then `SetWindowPos(HWND_TOPMOST)` keeps it above the HMI. `-KeepOnTop` re-applies
  that every 3 s for HMIs that raise themselves.
- The page opens in its compact overlay layout (`?overlay=1`: large touch targets, no page chrome).
  The expand button switches to the full view and grows the window to the whole screen; the
  "Overlay" button in the full view shrinks it back. `?overlay=0` forces the full view; without the
  parameter a window narrower than 640 px gets the overlay layout.
- `-Kiosk` opens the full view full screen (`--kiosk`) instead, e.g. on an IPC without an HMI.
- Text inputs are ordinary inputs: use the IPC's hardware keyboard or the Windows touch keyboard.

The workstation token (when the server sets `HEIMDALL_TERMINAL_TOKENS`) goes into the URL as
`?token=`. The terminal page keeps it in the browser's local storage, removes it from the address bar and
sends it to `/api/terminal/*` in the `X-Terminal-Token` header (the API ignores `?token=` outside dev
mode, so the token stays out of proxy access logs). Each server entry binds the token to
the IPC's ClientPc, `<token>@<clientPcId>`; the kiosk can open only the stations bound to that ClientPc
in Heimdall (the older `<token>@<clientPcId>:<stationKey>|<stationKey>` form pins them in the entry). Without a token the page asks for
pairing (or uses an operator's signed-in session). In dev mode (`HEIMDALL_ENABLE_DEV=true`) the demo
token `kiosk-token-op10` is accepted.

```powershell
# Overlay, right screen edge, token from the environment
$env:HEIMDALL_WEB_URL = "http://backend:3000"          # test VM: 'backend' is the Linux host
$env:HEIMDALL_TERMINAL_TOKEN = "kiosk-token-op10"      # dev only; use a registered token in production
powershell -NoProfile -ExecutionPolicy Bypass -File C:\Heimdall\Start-HeimdallTerminal.ps1 -MachineId OP10-LOAD -KeepOnTop

# Narrow strip on the left, full-screen kiosk
.\Start-HeimdallTerminal.ps1 -MachineId OP10-LOAD -Dock Left -Width 360 -Height 1000
.\Start-HeimdallTerminal.ps1 -MachineId OP10-LOAD -Kiosk
```

`http://backend:3000` is the web app on the Linux host. The frontend `just dev` starts listens on every interface,
so the VM reaches it. The all-in-Docker frontend of `docker-compose.yml` publishes port 3000 on the host's loopback
only (it creates an administrator with a published password); for the VM to reach it, start that stack with
`WEB_BIND=0.0.0.0`.

With `HEIMDALL_STATION_ID` (and optionally `HEIMDALL_WEB_URL` / `HEIMDALL_TERMINAL_TOKEN`) set for
the logged-on user, the tray icon (`HeimdallTrayRunner.ps1`) offers **Open Station Terminal**, which
runs the launcher from the same folder. The launcher needs Windows PowerShell 5.1+
and Edge or Chrome (Edge is present on the test VM); it was run on the VM on 2026-11-13, see section 9.

### 7.1 Agent-managed kiosk browser (`heimdall.kiosk-browser`)

The agent can run the terminal itself as a supervised built-in plugin (design:
`docs/architecture/AGENT_PLUGINS.md` §6). Enable it in `C:\ProgramData\Heimdall\agent.json`:

```json
"Plugins": {
  "heimdall.kiosk-browser": {
    "Enabled": true,
    "Configuration": { "mode": "Headless", "baseUrl": "http://backend:3000", "stationId": "OP10-LOAD", "token": "kiosk-token-op10" }
  }
}
```

- **Headless** (default): the agent service starts `msedge.exe --headless=new` itself. **Nothing appears on
  the screen**; check `GET http://127.0.0.1:5998/api/kiosk` (state `Running`, health `Healthy`) and fetch a
  screenshot with the local key:
  `Invoke-WebRequest http://127.0.0.1:5998/api/kiosk/screenshot -Headers @{ 'X-Heimdall-Local-Key' = (Get-Content C:\ProgramData\Heimdall\state\local-api.key) } -OutFile kiosk.png`.
  Kill the `msedge.exe` process: the agent restarts it within seconds (`restarts` in the status).
- **Kiosk / App**: the agent runs as a service in session 0 and cannot show windows, so the status is
  `Delegated`. The tray runner (logged-on user) asks `GET /api/kiosk/launch-spec` and opens the window via
  `Start-HeimdallTerminal.ps1` within 15 s of logon, and again when the window is closed. The tray uses the spec
  only while the `HeimdallAgent` service alone listens on port 5998 (a console-mode agent's spec is ignored), and
  starts only Edge / Chrome from Program Files (or its own list). The agent monitors
  it over DevTools port 9230 (`GET /api/kiosk` health), and **Reload Station Terminal** in the tray menu
  reloads it through the agent. The spec never carries the token and the tray adds none: the agent navigates the
  window to the token URL over DevTools. A `HEIMDALL_TERMINAL_TOKEN` of the operator's session alone is not used
  there (configure the token for the agent).
- `Start-HeimdallTerminal.ps1 -NoAgent` keeps the old behaviour (script parameters only).

- **Headless from the service runs the browser as LocalService.** Edge and Chrome refuse to start as LocalSystem
  (exit code 1002, with or without `--no-sandbox`), so the agent service logs LocalService on and starts the
  browser with that token (`WindowsServiceAccountProcess`) and grants it modify rights on the profile directory.
  `runAsLocalService: false` turns this off (only useful when the agent does not run as LocalSystem).

**Verified on the Windows 10 LTSC VM (2026-11-14)**, Edge 157.0.4341.46, agent from `master` installed as the
`HeimdallAgent` service (LocalSystem), driven over WinRM:

| Scenario | Result |
| --- | --- |
| Headless, agent as LocalSystem, before the fix | `BackingOff`: "The browser exited during start-up (code 1002)". Reproduced by hand: `msedge --headless=new` exits 1002 as SYSTEM, also with `--no-sandbox`; runs as the user, LocalService and NetworkService |
| Headless after the fix | `Running` / `Healthy` (`Edg/157.0.4341.46`); `tasklist /v`: `msedge.exe` as `NT AUTHORITY\LOCAL SERVICE`, session 0; profile ACL `LOCAL SERVICE: Modify`; screenshot over the local API; `Stop-Process` of the browser -> restarted (`restarts 1`, Healthy) |
| App mode, tray hand-off | status `Delegated`; the tray runner in session 1 opens Edge `--app=...` (DevTools 9230, no token on the command line) docked right `860,30-1280,730`, `WS_EX_TOPMOST`; agent health "Tray browser reachable", reload action 200, screenshot 200 (420x700); window killed -> re-opened by the tray within ~10 s |
| Bugs found and fixed there | `Start-HeimdallTerminal.ps1` threw under `Set-StrictMode` on the spec's omitted `windowX` (null fields are left out of the JSON), so the hand-off never opened a window without a configured position; the tray runner used `http://localhost:5998`, which Windows resolves to `::1` first while the agent listens on IPv4, so every 2 s launch-spec request timed out |

Re-run the same evening with the **real terminal page** (workstation token bound to a client PC, simulator data):
the dev frontend was served on port 1883 for the test (the embedded MQTT broker moved to 1884 with
`MQTT_EMBEDDED_PORT`), because the host firewall only opens 1883 / 5001 to the Docker range.

| Mode | Result |
| --- | --- |
| Headless (service, LocalService) | station terminal of L01-OP100 with live PLC values, tickets and fault presets in the agent's screenshot |
| Kiosk (tray) | Edge `--kiosk --edge-kiosk-type=fullscreen` (InPrivate, Edge's kiosk behaviour) full-screen `0,0-1280,799` without caption on the 1280x800 desktop; same page |
| App (tray) | app window `Heimdall Terminal - LINE-01-OP100`, topmost, docked `860,30-1280,730` (420x700), compact overlay with live values |
| Token | never on the tray browser's command line: found there first (the launch spec carried `?token=`), fixed: the spec opens the terminal URL without the token and the agent navigates each new tray window once over DevTools to the URL with it (`agentNavigates`). `--app=about:blank` was tried and rejected: Edge opens it as an ordinary tabbed window (516 px wide, partly off-screen) |

Interactive tasks for session 1 were started with
`Register-ScheduledTask` + `New-ScheduledTaskPrincipal -LogonType Interactive` (`schtasks /Run` of an `/IT` task
created over WinRM fails with "Element not found").

---

## 8. Agent as a Windows Service on the VM

The provisioning (`setup.ps1`) runs the agent as a console process from the `HeimdallAgentWatcher`
scheduled task. To test the real service lifecycle (STOP vs SHUTDOWN, SCM recovery), install the
release layout with `packaging/agent/install-service.ps1`:

```bash
# host: the release package (single-file HeimdallAgent.exe + scripts), staged in the (git-ignored) shared folder
python3 scripts/package.py agent-win            # -> dist/heimdall-agent-win-x64.zip
mkdir -p infra/windows/shared/agent/winfix
cp dist/heimdall-agent-win-x64.zip infra/windows/shared/agent/winfix/
```

```powershell
# VM, elevated (WinRM sessions of the Docker account are elevated)
Disable-ScheduledTask HeimdallAgentWatcher; Stop-ScheduledTask HeimdallAgentWatcher
Stop-Process -Name heimdall-agent -Force -ErrorAction SilentlyContinue
Expand-Archive C:\Users\Docker\Desktop\Shared\agent\winfix\heimdall-agent-win-x64.zip -DestinationPath C:\Heimdall\winfix-pkg -Force
# Installs to C:\Program Files\Heimdall\Agent; default-config.json goes to %ProgramData%\Heimdall\agent.json
# only when no configuration exists. Re-running it upgrades: it stops the service before replacing the binary.
powershell -NoProfile -ExecutionPolicy Bypass -File C:\Heimdall\winfix-pkg\heimdall-agent-win-x64\install-service.ps1
# dev VM only: publish the API on the host, dev features, the dev local API key
Set-ItemProperty HKLM:\SYSTEM\CurrentControlSet\Services\HeimdallAgent -Name Environment -Type MultiString -Value @(
  'AGENT_URLS=http://0.0.0.0:5998','DOTNET_ENVIRONMENT=Development','HEIMDALL_LOCAL_API_KEY=heimdall-dev-local-api-key',
  'Backend__Url=http://backend:5001','MQTT_BROKER_HOST=backend','MQTT_BROKER_PORT=1883')
Restart-Service HeimdallAgent
```

Without the `Environment` value the service behaves like a production install: the API listens on
`127.0.0.1:5998` only (query it inside the VM) and the key is generated into `local-api.key`.
Afterwards `python3 tools/launch_agent_win.py` (after `just windows-build`) stops the service, points it
at the fresh multi-file build in `C:\Heimdall\Agent`, sets the same environment and starts it again;
without the service it starts a console agent as before (and stops the watcher first, so only one
agent binds port 5998).

**Reading the lifecycle report without a backend.** `GET /api/status` carries the classification of
the previous run under `diagnostics.lifecycle.previousRun` (with the OS evidence used). The queued
reports stay in `C:\ProgramData\Heimdall\state\outbox\event_*.json` until a broker is reachable; each
record's `payload` is a base64 protobuf `AgentEventMessage` (`system_info.proto`) whose `payload_json`
is the `heimdall.lifecycle/1` document. The session marker is `state\session.json` (clean flag, stop
reason, signal), the crash record `state\crash.json`, the boot id
`HKLM\SOFTWARE\Heimdall\BootSession\BootId` (volatile key, new on every boot).

**Hard reset of the VM** (power-loss test): the disk is `infra/windows/storage/data.img` and survives
container restarts (no reinstall), but `docker restart` shuts Windows down cleanly. Reset through the
QEMU monitor instead:

```bash
docker exec heimdall_windows_agent sh -c 'echo system_reset | nc -U -q1 /run/shm/monitor.sock'
```

---

## 9. Verified on Windows 10 LTSC VM (2026-11-13)

Windows 10 Enterprise LTSC Evaluation 10.0.19044, Windows PowerShell 5.1.19041, agent built from
`master` 7cf24f8 (single-file `HeimdallAgent.exe` installed by `install-service.ps1`). The VM cannot
reach the host's backend/MQTT (host firewall), so every result below was read inside the VM.

| Scenario | Result | Evidence |
| --- | --- | --- |
| Install via `install-service.ps1` | OK with `-BinaryPath` (default path fails, see below) | `sc qc`: `AUTO_START`, `LocalSystem`, `ACCEPTS_SHUTDOWN`; `sc qfailure`: reset 86400 s, restart 5 s / 10 s / 60 s; `sc qfailureflag`: `FAILURE_ACTIONS_ON_NONCRASH_FAILURES: TRUE` |
| `local-api.key` / `spool.key` | OK | both ACLs `NT AUTHORITY\SYSTEM:(F)`, `BUILTIN\Administrators:(F)`, inheritance removed; `spool.key` starts with the DPAPI blob header `01 00 00 00 d0 8c 9d df 01 15 d1 11 8c 7a 00 c0 4f c2 97 eb` (needs a non-`Plaintext` `SpoolEncryptionMode` and a spooled record) |
| `sc stop` / `sc start` | `service_stop`, initiator `operator` | marker `Signal: SERVICE_CONTROL_STOP`, `CleanShutdown: true`; `sameBoot: true` |
| OS shutdown by the system | `os_shutdown`, `osAction: shutdown`, initiator `system`, planned | 1074 by `wlms.exe` (`NT AUTHORITY\SYSTEM`, `0x80000000`), 6006; boot id changed |
| `shutdown /r /t 0 /d p:4:1 /c ...` | `os_shutdown`, `osAction: restart`, initiator `user` (`DOCKERW-...\Docker`), planned | 1074 by `shutdown.exe`, reason `Application: Maintenance (Planned)`, comment carried; boot id `8baa32...` -> `609ec3...` |
| `taskkill /F` of the service process | `agent_killed`, `sameBoot: true` | SCM event 7031 "terminated unexpectedly ... Restart the service" and running again within 5 s |
| Supervised restart (`MaxMemoryMb: 64`) | classified `service_stop`, initiator `supervisor`, but the **service stays STOPPED** (exit code 0, no recovery) | `.NET Runtime` 1026 `ObjectDisposedException` in `Program.<Main>$` after `app.Run()`; see the agent issues below |
| Hard reset (QEMU `system_reset`) | `unexpected_shutdown`, cause `power_loss_or_reset` | Kernel-Power 41 and EventLog 6008 in the evidence; boot id changed |
| Tray runner | OK after the ASCII fix | the old file failed to parse in PowerShell 5.1 (emoji in UTF-8 without BOM); the fixed one runs in the user's session 1 |
| `Start-HeimdallTerminal.ps1` | OK | Edge (`msedge.exe`, x86 path) opens a 420x700 app window docked right (860,30-1280,730) and it is `WS_EX_TOPMOST`; with the frontend unreachable it fails after 30 s with the documented message |
| UWF | optional feature `Client-UnifiedWriteFilter` present but disabled in the image; enabled for the test, filter left OFF | `Set-HeimdallUwfExclusions.ps1` added `C:\ProgramData\Heimdall`, `C:\Program Files\Heimdall\Agent\telemetry_spool`, `C:\Windows\System32\Microsoft\Protect\S-1-5-18` (`uwfmgr file get-exclusions`, next session); a second run reports them as existing (after the UTF-16 fix) |

Known problems found there (all but the licence fixed on `feature/windows-agent-fixes`, re-verified below):

- **The evaluation licence of the VM has expired** (`slmgr /dli`: `Notification`, `0xC004F009 grace
  time expired`, `slmgr /rearm` does not help). `wlms.exe` shuts Windows down every hour (event 1074,
  "The license period for this installation of Windows has expired") and the container's restart
  policy boots it again; expect hourly `os_shutdown` reports. Only a fresh install
  (`infra/windows/storage` removed) gets a new evaluation period.
- `install-service.ps1` failed without `-BinaryPath` under Windows PowerShell 5.1 and put `default-config.json`
  where the agent does not read it; every service stop ended in an unhandled `ObjectDisposedException`; the
  supervised restart left the service STOPPED (exit code 0); a console-mode agent stopped by an OS shutdown was
  classified `service_stop`.

### Re-verified after the agent fixes (2026-11-13)

Same VM, agent from `feature/windows-agent-fixes` (2311d22), packaged with `python3 scripts/package.py agent-win`
and installed with the packaged `install-service.ps1` **without** `-BinaryPath`. The host firewall now lets the
VM reach the backend, so every result below was also read from the backend
(`GET /api/v1/ClientPc/{id}/agent-events?source=AgentLifecycle`).

| Scenario | Result | Evidence |
| --- | --- | --- |
| Install / reinstall via `install-service.ps1` (no `-BinaryPath`, Windows PowerShell 5.1) | OK | `BINARY_PATH_NAME "C:\Program Files\Heimdall\Agent\HeimdallAgent.exe"`, recovery 5/10/60 s, `FAILURE_ACTIONS_ON_NONCRASH_FAILURES: TRUE`; "Keeping the existing configuration C:\ProgramData\Heimdall\agent.json" (hash unchanged), no `agent.json` in Program Files; a second run over the running service upgrades it (the first fixed version failed there with "file in use") |
| `sc stop` / `sc start` | `service_stop`, initiator `operator`, **no crash record** | `WIN32_EXIT_CODE 0`, no `crash.json`, no Application 1000/1026; the next `started` has no `crash` (before: every start after a stop carried the `ObjectDisposedException`) |
| Supervised restart (`MaxMemoryMb: 64`) | **restarted by the SCM** | supervisor: "working set 71 MB stayed above MaxMemoryMb 64 MB for 3 checks"; `STOPPED` with `WIN32_EXIT_CODE 75`; System 7031 "... Restart the service" (and 7023); running again 5-6 s later; `stopping`: reason `service_restart`, initiator `supervisor`, signal `INTENT`; next `started`: `service_stop` by `DaemonSupervisorService`, initiator `supervisor`, planned, down 5 s. Config restored to 512 MB afterwards |
| `taskkill /F` | `agent_killed` with SCM evidence | evidence now holds 7031 `service_crashed` ("recovery: Restart the service"); `connection_lost` (last will) reached the backend; running again via recovery |
| OS restart (`shutdown /r /d p:4:1 /c ...`) | `os_shutdown`, `osAction: restart`, initiator `user` (`DOCKERW-50FNM0T\Docker`), planned | evidence only the 1074 / 6006 of that restart; no crash attached |
| Hard reset (QEMU `system_reset`) 4 min after a restart | `unexpected_shutdown`, `power_loss_or_reset` | evidence 41 + 6008 only; with the old 30-minute window the 1074/6006 of the restart 4 min earlier would have been in it |
| Console-mode agent (scheduled task, SYSTEM) + `shutdown /r` | **`os_shutdown`**, `restart`, initiator `user`, planned | marker: clean, reason `unknown`, signal `HOST` at 17:52:08.20; 1074 at 17:52:01.19, 6006 at 17:52:08.44 (before: `service_stop`, "the OS was restarted while the agent was stopped") |
| Broker unreachable (`MQTT_BROKER_PORT=1884`, 2 min) | 1 Application log entry | one Warning "Cannot reach MQTT broker backend:1884 (MqttCommunicationTimedOutException ...); retrying ..." (before: Error with stack trace + 2 Warnings every 10-20 s) |
| Legacy spool records (UTF-8 BOM, older agent) | parsed and drained | the 20 records kept in `corrupt/` were put back: none set aside again; the sanity check then rejected them (`invalid_machine_identifier`, all-zero id of that old build), as designed |
| WMI signed-driver query | no more "Invalid query" | the old build logged a `ManagementException` on every report |

The 59 "Unobserved Task Exception" crash reports the backend had from this VM were all
`MinimalOpcServer.ReadExactAsync` (`SocketException 10054`, a client resetting port 4840); none since.
Not covered in the VM: TLS to the broker (`MQTT_USE_TLS`, tested against an in-process TLS broker only;
the dev broker has no TLS listener) and `build-agent-msi.ps1` (no WiX on the VM).

State left behind: `HeimdallAgent` service installed from the package (Automatic, running), dev `Environment`
value, `agent.json` with `SpoolEncryptionMode: Plaintext`, `HeimdallAgentWatcher` disabled.
