# Edge Agent Guide

How to install, configure, connect and operate the Heimdall edge agent on a plant controller (IPC / HMI).
The protocol and design details are in [Edge Agent & Protocols](../architecture/EDGE_AGENT_AND_PROTOCOLS.md);
every variable is listed in the [Configuration Reference](CONFIGURATION_REFERENCE.md) (section 4); Windows
behaviour verified on a real service is in [WINDOWS_AGENT_TESTING](../WINDOWS_AGENT_TESTING.md) §8–9.

## 1. What the agent does

- Reports the controller's inventory (`system_info`): hardware and drivers, OS and installed software, disks and
  physical drives, PLC driver health, plugins and extensions. The first report after a start and every on-demand
  report carry all of it; the heartbeat (every 60 s) and threshold reports carry the disks, PLC driver health,
  plugins and extensions only, and the backend keeps the last full hardware and software inventory meanwhile.
  The agent collects no process list.
- Reads PLC values from configured drivers (OPC UA, OPC UA PubSub, Modbus TCP, Beckhoff ADS) and publishes
  them as station telemetry (`plc_memory`).
- Reports its own lifecycle: starts (with how the previous run ended), stops, crashes, and an MQTT last will.
- Executes commands the backend signs (configuration updates, file checks, plugin installs) after verifying
  the signature, target and validity window.
- Spools data while the broker is unreachable (encrypted at rest) and drains it afterwards.
- Runs signed plugins: processes (Python, shell, executables) under OS confinement, and **Lua plugins** inside the
  agent, which call its native functions (PLC values, telemetry, events, state, files, HTTP) gated by their
  capabilities ([Lua API of the edge agent](../api/LUA_AGENT_API.md), part of the [Lua reference](../api/LUA_REFERENCE.md); model in
  [Agent plugins](../architecture/AGENT_PLUGINS.md#7-lua-plugins); a sample is `samples/agent-plugins/spindle-power/`).

Reports, PLC values, lifecycle events, command results and the commands themselves go over MQTT 5 to the
broker embedded in the backend (`:1883`, or `:8883` with TLS). Crash reports and recipe change events go over
HTTP to the backend's API at `BackendUrl` (section 4), so the controller needs that port as well.

## 2. Build the package

```bash
python3 scripts/package.py agent-linux   # dist/heimdall-agent-linux-x64(.tar.gz)
python3 scripts/package.py agent-win     # dist/heimdall-agent-win-x64(.zip)
```

Each package contains the self-contained binary, the service scripts, `default-config.json`,
`plc-drivers.example.json` and (Windows) `Set-HeimdallUwfExclusions.ps1`.

## 3. Install

### Linux (systemd)

```bash
tar xzf heimdall-agent-linux-x64.tar.gz && cd heimdall-agent-linux-x64
sudo ./install-service.sh
sudoedit /etc/heimdall/agent.env                      # broker, agent key (below)
sudoedit /var/lib/heimdall-agent/config/agent.json    # PLC drivers, limits
sudo systemctl restart heimdall-agent
```

The script creates the `heimdall-agent` system user, installs the binary to `/usr/local/bin/heimdall-agent`,
the environment to `/etc/heimdall/agent.env` (root, mode 0600, read by systemd), the configuration to
`/var/lib/heimdall-agent/config/agent.json` (owned by `heimdall-agent`, mode 0600: the agent rewrites it when a
signed `UPDATE_CONFIG`, a trust bundle, plugin settings or the local API change it, and the unit may not write
`/etc`; the unit sets `HEIMDALL_CONFIG_DIR`), data to `/var/lib/heimdall-agent` (`state/`, `spool/`), and enables the systemd unit. The agent writes no
log file: its log goes to the systemd journal (`journalctl -u heimdall-agent`). An existing `agent.json` / `agent.env` is kept; an
`/etc/heimdall/agent.json` of an earlier installation is moved to the new location (the old file is kept as
`agent.json.migrated`). Confined process plugins run as the system account `heimdall-plugin`, which the script
creates; confinement needs an agent running as root, which this unit is not, so process plugins are refused here
unless `AllowUnconfinedPlugins` runs them unconfined (Configuration Reference section 4; the Arch package's root unit
confines them). Lua plugins run inside the agent and need neither.

### Windows (service)

From an elevated PowerShell in the unpacked package:

```powershell
.\install-service.ps1
notepad $env:ProgramData\Heimdall\agent.json
Restart-Service HeimdallAgent
```

The script restricts `%ProgramData%\Heimdall` (configuration and state) to SYSTEM and Administrators, and the
agent keeps `agent.json` and its backup readable by the service account and administrators only (on Linux:
mode 0600, owned by `heimdall-agent`), because the file holds credentials.
The service `HeimdallAgent` runs as LocalSystem, starts automatically, and restarts on failure after 5 s,
10 s and 60 s (`sc failureflag 1` also covers the agent's own supervised restart, exit code 75). The
configuration lives in `%ProgramData%\Heimdall\agent.json`, state in `%ProgramData%\Heimdall\state`.
The script also registers the Event Log source `Heimdall Agent` in the Application log (section 8).
Re-running the script upgrades in place (it stops the service first and keeps the configuration). On
devices with the Unified Write Filter, the script runs `Set-HeimdallUwfExclusions.ps1`; restart once for
the exclusions to take effect.

### Windows (MSI, MDM deployment)

`deployment/agent/build-agent-msi.ps1 [-Version 0.1.42]` publishes the agent and builds `HeimdallAgent.msi` with the
WiX v4 CLI (Windows only; the version defaults to `FileVersion` in `Directory.Build.props`, and a newer MSI upgrades
an installed one only when its first three version parts are higher). `msiexec /i HeimdallAgent.msi /quiet` installs
the same service as the script: `C:\Program Files\Heimdall\Agent`, LocalSystem, automatic start, the same recovery
actions (also after the agent's supervised restart), the same permissions on `%ProgramData%\Heimdall` and the same
Event Log source. The MSI
takes no configuration properties: deploy `agent.json` to `%ProgramData%\Heimdall` and the service environment
(section 4) with your MDM, then restart the service. It adds no UWF exclusions: on write-filtered devices run the
installed `C:\Program Files\Heimdall\Agent\Set-HeimdallUwfExclusions.ps1` once, elevated, and restart. The MSI
has not been built or installed in this repository's test setup yet (`docs/WINDOWS_AGENT_TESTING.md`).

## 4. Connect to the backend

| Setting | Where | Value |
| --- | --- | --- |
| Broker | `MQTT_BROKER_HOST`, `MQTT_BROKER_PORT` (Linux: `agent.env`; Windows: service environment) or the host of `BackendUrl` in `agent.json` | the backend host, 1883 |
| Backend HTTP API | `BackendUrl` in `agent.json`; `BACKEND_URL` (or `Backend__Url`) in the agent's environment fills it in while `agent.json` still has the built-in default | the backend's HTTP address as the controller reaches it, e.g. `https://heimdall.plant.example` (the reverse proxy, which routes `/api/v1/` to the backend) or `http://heimdall.plant.example:5001` (the backend's own port; the compose files publish it on the host's loopback unless `BACKEND_HTTP_BIND=0.0.0.0`). **Required for crash reports and recipe change events** (`POST /api/v1/DiagnosticSnapshot/crash-telemetry` and `recipe-changed`, with the agent key); the default `http://localhost:5001` works only with the backend on the controller itself. Open this port from the controller next to the broker port. Failures are logged as warnings that name the URL; crash reports wait and are sent again, and so do recipe change events (queued in `state/recipe-outbox/`, oldest first, at most 1000 events / 4 MB; beyond that the oldest are dropped and counted in `GET /api/status` → `diagnostics.recipeEvents`). |
| Agent key | `HEIMDALL_AGENT_KEY` | the backend's `HEIMDALL_AGENT_KEY`; the agent connects as `heimdall_agent:{machineIdentifier}` and the broker restricts it to its own topics (agents older than 2026-11-13 are refused unless the backend sets `MQTT_REQUIRE_AGENT_IDENTITY=false`) |
| TLS to the broker | `MQTT_USE_TLS=true` or `MqttUseTls: true` | default port 8883. The broker certificate must name the host and be issued by the Heimdall CA for server authentication (the CA the trust bundle marks with `Heimdall-Trust-Source`), or be pinned in `MqttTrustedBrokerCertificatesPem` in `agent.json` (that certificate or its CA: needed for a broker certificate from an enterprise or public CA, set before the trust bundle push). An agent whose bundle has no marks yet accepts any CA of `TrustedCaCertificatesPem` and logs that the broker is not pinned; without a bundle the OS trust store decides |
| Device certificate (recommended; required once the backend runs `CertificateOnly`) | nothing to configure on the agent | the agent creates its key and `<state>/mqtt/device.csr` and logs the request's location and public key fingerprint. An IT administrator issues it with `POST /api/v1/CertificateManagement/mqtt-device` (`clientPcId`, `csrPem`); the backend sends it as `MqttClientCertificatePem` in a signed configuration update (or copy the certificate PEM to `<state>/mqtt/device.crt`). The agent then connects to the TLS port (`MQTT_TLS_PORT` / `MqttTlsPort`, default 8883) without the shared key; the broker certificate is checked against the Heimdall CA of the pushed trust bundle. The agent renews the certificate by itself before it expires (fresh key, over its certificate session) and signs its HTTP calls (crash reports, recipe events) with the device key. Procedure: `PRODUCTION_AND_STAGING_GUIDE.md` section 4.5. |
| Client certificate from a file or store (instead of the device certificate) | `AuthType: HeimdallCert` or `UserCert` in `agent.json` | `ClientCertificatePath`: a PKCS #12 file (`ClientCertificatePassword`) or a PEM certificate with its key in the same file or in `ClientCertificateKeyPath`. `UserCert` on Windows without a path: the certificate in `LocalMachine\My` with `ClientCertificateThumbprint`, else the newest one with the client-authentication usage issued by a CA of `TrustedCaCertificatesPem`. Without a usable certificate and private key the agent does not connect and logs why. |
| Command trust | `ServerPublicKey` in `agent.json` (required) | the public key (PEM) of the backend's `HEIMDALL_MASTER_PRIVATE_KEY`. Without it the agent rejects every command. It is read only from `agent.json`: `HEIMDALL_MASTER_PUBLIC_KEY` in the environment does not count |
| Clock | NTP on the PC | within 5 minutes of the backend's clock, or the agent rejects signed commands; the backend shows the offset (`agentClockOffsetSeconds`, flagged on the client PC in the dashboard) and records an `AgentClock` event (*Clock offset*) beyond it |

The controller appears under `/dashboard/clients` after its first report. Bind it to its station(s) in the
station panel so PLC values reach the station's live view.

**Organisation.** The agent sends no organisation. An agent that reports in without being registered creates a
client PC without an organisation: a shared row that every organisation sees, which tenants cannot change and
platform administrators can. There is no agent setting for the organisation (an earlier `HEIMDALL_ORGANIZATION_ID`
was never read). A system administrator assigns such a PC to an organisation afterwards: *Assign* in the Controller
panel of its page (`/dashboard/clients/<id>`), or `PUT /api/v1/ClientPc/{id}/organization` with `{ "organizationId": ... }`
(`SystemAdministration`, audited). The same action moves a PC from one organisation to another. Its stations (those of
its old organisation, with their sub-machines), the hardware its agent reported, parts attached to it or its stations,
and its history (agent events, commands, metric and telemetry minutes, snapshots, crash reports, component telemetry
bindings) move with it. The move is refused (`409`, the reasons listed) while another organisation's rows still refer
to the PC or a moving station: another organisation's station it controls, another organisation's PC that also controls
one of its stations, a machine group or parent machine of another organisation (for a move, the old organisation's
groups count too), an open ticket, alert rule, active certificate or part of another organisation. Resolve those first
(regroup the station, close the tickets, revoke the certificate). A PC is never moved back to "no organisation".

**Pre-registered PCs need a system administrator's confirmation.** A PC an organisation user registered before its
agent reported (or whose MAC address they changed before it reported) is only that organisation's claim: the
device's first report adopts the PC without an organisation, and the claim waits. The client PC list marks such a
PC (*Claim to confirm* for system administrators, *Waiting for confirmation* for the claiming organisation); its page
explains it and offers system administrators *Confirm* with the organisation's name (the same assignment, which removes the claim;
before the first report it confirms the claim up front). Platform administrators' registrations are adopted with
their organisation as before.
Registering a controller before its first report under its machine identifier (shown by `GET /api/status` on the
controller) still works: `POST /api/v1/ClientPc` as an endpoint manager of that organisation, as a platform
administrator naming `organizationId`, or an Active Directory host import by that organisation; the agent's reports then
match that row.

## 5. Configure PLC drivers

PLC drivers are entries of `PlcDrivers` in `agent.json`; `packaging/agent/plc-drivers.example.json` has one
of each kind. Common fields: `Name`, `Kind`, `Endpoint`, `StationId` (which station a block belongs to when
the controller serves several), `PublishIntervalMs`, `Points` (`Field` = the station field name, `Address`
= where to read it, optional `Scale` / `Offset`).

**Name points after station fields** (`SpindleRpm`, `TemperatureC`, `PowerKw`, `PartsProduced`,
`CycleTimeSeconds`, `MachineState`, ...): the backend recognises those names and builds the station's live
state, KPIs, alerts and history from them. Other names are stored but not shown as station telemetry.

| Kind | Endpoint | Specific settings | Point `Address` |
| --- | --- | --- | --- |
| `OpcUa` | `opc.tcp://host:4840` | `OpcUa.SecurityPolicy` (default `Basic256Sha256`), `SecurityMode` (`SignAndEncrypt`), `UserName` / `Password`, `TrustedServerCertificatesPem`; per point `SamplingIntervalMs`, `DeadbandType` (`Absolute` / `Percent`), `DeadbandValue` | node id, e.g. `ns=2;s=Line1.Spindle.Speed` |
| `OpcUaPubSub` | `mqtt[s]://broker:port` or `opc.udp://239.0.0.1:4840` | `OpcUaPubSub.Encoding` (`Json` / `Uadp`), `Topic`, `MetaDataTopic`, `PublisherId`, `DataSetWriterId`, `MetaDataSource` (`Configured` / `Publisher`), `DataSetFields`, `MessageTimeoutMs`, credentials | DataSet field name |
| `ModbusTcp` | `host:502` | `Modbus.UnitId`, `PollIntervalMs`, `TimeoutMs`; per point `Area` (`HoldingRegister`, `InputRegister`, `Coil`, `DiscreteInput`), `DataType` (`Int16` … `Float32`, `Bool`), `WordOrder` (`ABCD`, `CDAB`, `BADC`, `DCBA`) | register address |
| `Ads` | `AmsNetId[:port]` (851 = PLC runtime 1) | `Ads.RouterMode` (`Embedded` starts Beckhoff's AMS/TCP router; otherwise the local TwinCAT router), `LocalAmsNetId`, `RemoteHost`, `ReadMode` (`Notification` / `Poll`), `BridgeInstance` (instance path of the Heimdall bridge block, e.g. `MAIN.fbBridge`: the only place Lua plugins with `plc.write` may write, into its `stCommand`; unset = no writes) | symbol path, e.g. `MAIN.fbBridge.stLatest.fBearingTempC` |

**Security in production.** OPC UA never auto-accepts a server certificate: trust it through
`TrustedServerCertificatesPem` or the agent trust bundle, and make the server trust the agent's certificate
in `<state>/opcua/pki/own/certs`. OPC UA with security `None`, plain `mqtt://` and `opc.udp://` PubSub need
`AllowUnsecured: true` in the Production environment. Signed / encrypted PubSub messages are refused (not
supported yet).

**Validation.** A configuration update with a broken enabled driver is refused; a broken driver read from
disk is disabled and reported. Unknown top-level keys in `agent.json` are logged as warnings.

**Verification status.** OPC UA was tested against the OPC PLC simulation server, Modbus against an
in-process server, OPC UA PubSub (MQTT, JSON and UADP) end to end with the OPC Foundation publisher. ADS has
not yet been run against a real TwinCAT runtime, and PubSub UDP multicast not on a real network.

## 6. Local API and dashboard

`http://127.0.0.1:5998` serves the agent dashboard and `GET /api/status` (identity, broker state, PLC driver
health, lifecycle). It listens on loopback unless `AGENT_URLS` says otherwise, and answers only requests addressed
to an IP address, `localhost`, the machine's own name or a host name of `AGENT_URLS` (400 otherwise, against DNS
rebinding): list other DNS names that reach a widened binding in `AGENT_ALLOWED_HOSTS`. State-changing routes
(`POST /api/config`, `/api/trigger-report`, `/api/ads/toggle`) and `GET /api/diagnostics/dump` need the
header `X-Heimdall-Local-Key` with `HEIMDALL_LOCAL_API_KEY` or the generated `<state>/local-api.key`
(readable by the service account and administrators only). Secrets are redacted from every response. Plugins and
local integrations use the extension API on the same port (`/api/v1/agent/status`, `/api/v1/extensions/*`) with its
own key, required also on loopback: `ExtensionApiKey` / `HEIMDALL_EXTENSION_KEY`, or the key the agent generates in
`<state>/extension-api.key` (administrators only); plugins with `localapi` receive it (API Reference section 6.1).

## 7. Files to keep

| File | Purpose |
| --- | --- |
| `agent.json` (and the agent's backup `agent.json.bak`) | configuration |
| `state/identity.json`, `state/session.json`, `state/crash.json` | identity, session markers used to classify the previous run, last crash |
| `state/local-api.key`, `state/spool.key`, `state/extension-api.key` | local API key, spool data key (DPAPI-wrapped on Windows, 0600 on Linux), extension API key |
| `state/plugins/` | installed plugins (current and previous version) and each plugin's data |
| `state/command-nonces.json` | replay protection for signed commands |
| `state/opcua/pki/` | OPC UA application certificate and trust lists |
| `spool/` | data waiting for the broker |
| `state/outbox/`, `state/recipe-outbox/` | lifecycle events waiting for the broker, recipe change events waiting for the backend (encrypted with `spool.key`) |

Back these up and exclude them from write filters; losing `spool.key` makes the existing spool and recipe outbox unreadable.

## 8. Health and troubleshooting

- **In the web app**: the client panel shows the lifecycle timeline, PLC driver health (state, last read /
  publish, error counts, last error) and crash reports. No crash reports although the agent restarted after a
  crash: check `BackendUrl` (the agent log warns with the URL it could not reach).
- **On the controller**: `GET /api/status`. The agent writes no log file; its log goes to the operating system's log
  (and to the console when started by hand):
  - **Linux (systemd)**: the journal, with each entry's priority (the agent writes in the systemd format):
    `journalctl -u heimdall-agent` (`-f` to follow, `--since today`), `journalctl -u heimdall-agent -p warning` for
    warnings and errors only. The journal holds every level from `Information` up (`Logging:LogLevel`, section 4 of
    the [Configuration Reference](CONFIGURATION_REFERENCE.md#4-edge-agent-srcagentheimdallagentdaemon)).
  - **Windows (service)**: Event Viewer → *Windows Logs* → *Application*, source **Heimdall Agent**: warnings and
    errors (`Logging:EventLog:LogLevel`). Each entry names its category (the agent component) in its text, and its
    event ID is fixed per category, so *Filter Current Log* by source and event ID shows one component. From
    PowerShell: `Get-WinEvent -FilterHashtable @{LogName='Application'; ProviderName='Heimdall Agent'} -MaxEvents 50`.
    `install-service.ps1` and the MSI register the source; an agent started by hand logs to the console only.

  An unreachable broker logs one warning and a reminder every 10 minutes.
- Common problems and fixes are in [Troubleshooting](TROUBLESHOOTING.md#edge-agents).
