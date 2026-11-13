# Windows Agent Docker Test Environment & Windows Endpoint Testing

This document details the architecture, configuration, and testing procedures for running the Heimdall Edge Agent daemon (`App.Agent.Daemon`) inside an automated Windows container on Linux.

---

## 1. Architectural Overview

Running Windows in a Linux Docker environment requires hardware-assisted full virtualization (QEMU/KVM) wrapped inside a container. The setup uses `dockurr/windows` as the base engine with customized OEM unattended provisioning.

```
+----------------------------------------------------------------------------------------------------------------+
| Linux Host (KVM Accelerated)                                                                                   |
|                                                                                                                |
|  +-------------------------------+     dotnet publish      +-----------------------------------------------+   |
|  | src/agent/App.Agent.Daemon    | ----------------------> | ./infra/windows/shared/agent                  |   |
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

```
infra/windows/
├── Dockerfile           # Extends dockurr/windows:latest with Windows 10 LTSC defaults
├── oem/
│   ├── install.bat      # Windows SetupComplete hook executing setup.ps1
│   ├── setup.ps1        # WinRM, Firewall, Beckhoff mock registry, daemon watcher, tray runner registration
│   └── Set-HeimdallUwfExclusions.ps1 # UWF exclusions (no-op without UWF)
├── shared/              # Bi-directional host-guest shared mount (C:\Users\Docker\Desktop\Shared in Windows)
│   └── agent/           # Compiled self-contained win-x64 agent binaries (heimdall-agent.exe)
├── tray/                # Copied into the image's /oem next to setup.ps1, installed to C:\Heimdall (Run key)
│   ├── HeimdallTrayRunner.ps1     # Taskbar tray icon (agent dashboard, triggers, terminal overlay)
│   └── Start-HeimdallTerminal.ps1 # Station terminal overlay launcher (see section 7)
└── storage/             # Persistent QEMU virtual disk (ignored by Git)
```

---

## 3. Network Ports & Services

| Port | Service | Description | Credentials |
|------|---------|-------------|-------------|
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
python3 tools/test_windows_agent.py --build-agent
```
This builds a self-contained `win-x64` executable `heimdall-agent.exe` (the project's `AssemblyName`) directly into `infra/windows/shared/agent/`.

### Step 2: Start the Windows Container
The Windows container is gated under the `windows` profile in `docker-compose.yml`:
```bash
docker compose --profile windows up -d windows-agent
```
*Note: First boot will download the official Windows 10 LTSC image and execute the automated unattended setup. You can observe progress in your web browser at `http://localhost:8006`.*

### Step 3: Check Container Status
```bash
python3 tools/test_windows_agent.py --status
```

---

## 5. Running the Tests

### A. Backend Windows Invariant Integration Tests (xUnit)
Validates that the backend MQTT telemetry pipeline accurately ingests and persists Windows-specific WMI UUIDs, `C:\` disk metrics, EventLog items, Beckhoff RT drivers, and command queues:
```bash
dotnet test tests/backend/App.Backend.Tests/App.Backend.Tests.csproj --filter "FullyQualifiedName~WindowsEndpointTelemetryTests"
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
the variable, reads `%ProgramData%\Heimdall\state\local-api.key`, which only elevated administrators can read).
A real installation leaves the variable unset: the agent then generates `local-api.key` in its state directory.

### D. PLC Drivers on the Windows Agent
The VM has no PLC. The agent's dev features still start the simulated ADS server (port 48898) and the
OPC UA `HEL`/`ACK` listener (port 4840); neither is a driver target. To exercise the real drivers
(`PlcDrivers` in `agent.json`, `docs/architecture/EDGE_AGENT_AND_PROTOCOLS.md` 7.1-7.6):

* **OPC UA**: run the OPC PLC simulation server on the host
  (`docker run -d --rm --name opcplc -p 50000:50000 mcr.microsoft.com/iotedge/opc-plc:2.15.13 --pn=50000 --autoaccept --unsecuretransport`)
  and point a driver at `opc.tcp://<host IP>:50000` with `SecurityPolicy`/`SecurityMode` `None`
  (the VM's `HEIMDALL_ENABLE_DEV` environment is not Production; in Production `AllowUnsecured: true`
  is required) and node ids such as `nsu=http://microsoft.com/Opc/OpcPlc/;s=StepUp`. For
  `Basic256Sha256`, copy the refused server certificate from
  `%ProgramData%\Heimdall\state\opcua\pki\rejected\certs` into `TrustedServerCertificatesPem`.
* **Modbus TCP**: any Modbus TCP simulator reachable from the VM (for example `pymodbus` on the host).
* **ADS**: `RouterMode: "System"` needs TwinCAT XAR or the TwinCAT ADS router on the VM, which the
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
`?token=`, which the terminal page forwards to `/api/terminal/*`. Each server entry binds the token to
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

With `HEIMDALL_STATION_ID` (and optionally `HEIMDALL_WEB_URL` / `HEIMDALL_TERMINAL_TOKEN`) set for
the logged-on user, the tray icon (`HeimdallTrayRunner.ps1`) offers **Open Station Terminal
(overlay)**, which runs the launcher from the same folder. The launcher needs Windows PowerShell 5.1+
and Edge or Chrome; it has not been run on Windows by the Linux test suite.
