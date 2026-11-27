# Industrial Edge Agent & Protocol Specification

This document details the architecture, execution lifecycle, scheduling algorithms, bandwidth throttling, offline spooling, and industrial protocol drivers of the Heimdall Edge Agent daemon (`Heimdall.Agent.Daemon`).

---

## 1. Daemon Lifecycle & Execution Architecture

The Heimdall Agent runs as a continuous background daemon on edge compute hardware: as a Windows service (e.g. Windows IoT Enterprise) or as a systemd service on Linux (e.g. Debian, Ubuntu). Beckhoff TwinCAT/BSD is not a supported target. It reports operating-system, hardware and software inventory to the central backend and, when PLC drivers are configured (`AgentConfig.PlcDrivers`), publishes PLC values read over OPC UA, Modbus TCP or Beckhoff ADS (section 7). Without configured drivers an agent publishes no PLC values outside the dev-only ADS simulation.

```text
┌──────────────────────────────────────────────────────────────────────────────┐
│                          HEIMDALL EDGE AGENT DAEMON                          │
│                                                                              │
│  ┌──────────────────────────┐   ┌─────────────────────────────────────────┐  │
│  │ Collectors               │   │ Worker loop: 0-3 s start delay, then    │  │
│  │ SystemInfoService (OS,   │   │ every 10 s +/- 1 s                      │  │
│  │ HW, disks, SW, drivers)  │   │ TelemetryTriggerEngine: heartbeat 60 s, │  │
│  │ ADS: simulated PLC server│──►│ thresholds, ADS state change, on demand │  │
│  │ (dev features only)      │   │ -> selective slices (HW / SW only when  │  │
│  │ PlcDriverHost: OPC UA,   │   │    a trigger asks for them)             │  │
│  │ Modbus TCP, ADS drivers  │   │ dev: AdsMemoryReporter -> plc_memory    │  │
│  │ -> plc_memory (live)     │   │ report carries PLC driver health        │  │
│  └──────────────────────────┘   └────────────────────┬────────────────────┘  │
│                                                      ▼                       │
│  ┌──────────────────────────┐   ┌─────────────────────────────────────────┐  │
│  │ LocalTelemetrySpooler    │   │ SystemInfoReporter                      │  │
│  │ DurableRecordQueue:      │   │ contributors (HW, SW, drives, drivers,  ├─┐│
│  │ one AES-256-GCM file per │   │ extensions, industrial OT), sanity      │ ││
│  │ record (default), atomic │   │ filter, size limit -> SystemInfoRequest │ ││
│  │ write, SHA-256 envelope, │   │ (protobuf, QoS 1 via MqttAgentClient)   │ ││
│  │ FIFO, quota; damaged     │◄──│ publish failed: spool the report        │ ││
│  │ records go to corrupt/   │──►│ next publish succeeds: drain the spool  │ ││
│  └──────────────────────────┘   └─────────────────────────────────────────┘ ││
│                                                                             ││
│  ┌──────────────────────────┐   ┌─────────────────────────────────────────┐ ││
│  │ Local services           │   │ AgentLifecycleService                   │ ││
│  │ HTTP API :5998 (status,  │   │ started (classifies the previous run),  │ ││
│  │ config, trigger-report,  │   │ stopping, connection_lost = last will,  │ ││
│  │ extension API)           │   │ online after a reconnect; reports wait  │ ││
│  │ PluginManager (double-   │   │ in a durable outbox (DurableRecordQueue)│ ││
│  │ signed plugins, sandbox) │   │ until they are delivered                │ ││
│  │ RecipeWatcherService     │   │                                         │ ││
│  └──────────────────────────┘   └────────────────────┬────────────────────┘ ││
│                                                      ▼                      ││
│  ┌──────────────────────────┐   ┌─────────────────────────────────────────┐ ││
│  │ CommandHandler           │   │ MqttAgentClient                         │◄┘│
│  │ RSA-SHA256 signature     │   │ MQTT 5, heimdall_agent:{id} / agent key,│  │
│  │ check (ServerPublicKey), │◄──│ x-agent-key on every publish, QoS 1,    │  │
│  │ then config, file check, │   │ last will on the events topic,          │  │
│  │ diagnostics, plugins     │   │ subscribed to the commands topic        │  │
│  └──────────────────────────┘   └────────────────────┬────────────────────┘  │
│                                                      │                       │
└──────────────────────────────────────────────────────┼───────────────────────┘
                   MQTT 5 over TCP, protobuf payloads  │
                (commands come back on the same link)  ▼
                              Heimdall backend: embedded MQTT broker (port 1883)
```

### 1.1 Initialization & Anti-Thundering-Herd Jitter

When hundreds of industrial controllers restart simultaneously (for example, following a plant-wide power interruption), immediate simultaneous network connections can overwhelm network switches and central collectors.

The daemon prevents this by introducing a randomized startup delay (`Worker.cs`):
$$\Delta t_{\text{startup}} \sim \text{Uniform}(0, 3\,000\text{ ms})$$

After repeated abnormal ends (two or more in a row) the collectors additionally wait $5\text{ s} \cdot 2^{n-2}$, capped at 5 minutes (`SessionTracker.BackoffFor`).

### 1.2 Polling Loop & Drift Compensation

The background worker evaluates its report triggers every 10 seconds with $\pm 1$ s jitter to avoid cyclical lockstep with other nodes:
$$T_{\text{cycle}} = 10\,\text{s} + \text{Uniform}(-1\,\text{s}, +1\,\text{s})$$
A report is sent only when a trigger fires (section 11); the heartbeat trigger fires at least every 60 seconds. An on-demand request (`POST /api/trigger-report`, tray icon) wakes the loop at once; one that arrives while a report is being sent is kept for the next one.

### 1.3 Local Diagnostic Web API

The daemon hosts an HTTP listener on port 5998 (`LocalApi/LocalApiEndpoints.cs`). It binds to `AGENT_URLS`, which defaults to `http://127.0.0.1:5998` (loopback only); containers and the Windows test VM set `http://0.0.0.0:5998` explicitly, and the agent logs a warning at start-up when it listens on a non-loopback address. It answers only requests whose `Host` is an IP address, `localhost`, the machine's own name or a host name of `AGENT_URLS`, plus the names in `AGENT_ALLOWED_HOSTS` (400 otherwise), so a web page cannot reach it through DNS rebinding.

Routes that change state or dump diagnostics require the **local API key** in the `X-Heimdall-Local-Key` header (401 otherwise; a custom header also stops cross-site browser requests). The key is `HEIMDALL_LOCAL_API_KEY` when set; otherwise the agent generates 256 random bits on first start and keeps them in `<state dir>/local-api.key`, readable only by the service account (mode 0600 on Linux; SYSTEM, Administrators and the service account on Windows, inheritance removed). The dashboard asks for the key and keeps it in `sessionStorage`; the tray icon reads the variable or the file and sends it only while the `HeimdallAgent` service alone listens on the port (section 12).

* `GET /`: Agent web dashboard (section 12). Open.
* `GET /api/status`: Host, build flavour (`buildFlavor`: `dev` / `release`), ADS simulation (dev builds with dev features; `null` otherwise), PLC driver health (`plcDrivers`, section 7.6), trigger engine, MQTT, spool and lifecycle state. Open.
* `GET /api/config`: The active configuration with secrets redacted (`ExtensionApiKey` and any property whose name contains `apikey`, `secret`, `password`, `passphrase`, `token`, `privatekey` or `credential` reads `"***"`; empty ones stay empty). Open.
* `GET /api/diagnostics/dump`: Diagnostic snapshot including the redacted configuration (debug features). Key.
* `POST /api/trigger-report`: Requests an immediate report. Key.
* `POST /api/ads/toggle`: Switches the simulated ADS runtime between RUN and STOP (dev features; exists only in dev builds, `HEIMDALL_DEV`). Key.
* `POST /api/config`: Changes `BackendUrl` only (validated before it is applied). Key.

The extension API (`/api/v1/...`, section 8.4) requires `X-Extension-Key` (or a Bearer token) of every caller, loopback ones included (401 otherwise): `ExtensionApiKey`, `HEIMDALL_EXTENSION_KEY`, or the key the agent generates in `<state>/extension-api.key`. `GET /api/v1/agent/status` is open. There is no `/api/health` endpoint.

---

## 2. Declarative Recipe Engine & Schema

A **Recipe** is a declarative configuration document specifying what data points to collect, from which hardware driver, at what frequency, and under what deadband thresholds.

**Implementation status**: design only. The JSON Schema in 2.1 is the recipe format's only definition. The C# recipe models (`RecipeDocument` and its source, strategy and egress records in `Domain/Recipes/RecipeModels.cs`) were removed in November 2026: nothing loaded them and they had drifted from the schema (`sourceType` / `sourceConfig` / `pollingStrategy` against `sourceDriver` / `target` / `strategy`); only `EgressPriority` remains, used by the trigger engine (`Domain/Recipes/EgressPriority.cs`). The runtime merger, deadband evaluator and egress throttler sketched in sections 3 to 5 were removed in November 2026 because nothing produced readings for them (no recipe loader, no probe executors, no PLC driver) and the throttler's gzip/JSON batches had no backend consumer; they are in the git history (`MultiRecipeRuntimeMerger`, `DeadbandEvaluator`, `PriorityBandwidthThrottler`) for when the recipe engine is built. The running agent does not load or execute recipes, and nothing verifies a recipe signature. Signed commands (section 1.4) use RSA-SHA256 only; `Ed25519` in the schema below is not implemented.

### 2.1 JSON Schema

```json
{
  "$schema": "https://json-schema.org/draft/2020-12/schema",
  "title": "HeimdallRecipe",
  "type": "object",
  "required": ["recipeId", "version", "name", "targetSelector", "dataPoints", "security"],
  "properties": {
    "recipeId": { "type": "string", "format": "uuid" },
    "version": { "type": "string", "pattern": "^[0-9]+\\.[0-9]+\\.[0-9]+$" },
    "name": { "type": "string" },
    "description": { "type": "string" },
    "targetSelector": {
      "type": "object",
      "properties": {
        "osPlatform": { "type": "string", "enum": ["Windows", "Linux", "Any"] },
        "controllerRoles": { "type": "array", "items": { "type": "string" } },
        "tags": { "type": "object", "additionalProperties": { "type": "string" } }
      }
    },
    "security": {
      "type": "object",
      "required": ["keyId", "algorithm", "signature", "canonicalHash"],
      "properties": {
        "keyId": { "type": "string" },
        "algorithm": { "type": "string", "enum": ["RSA-SHA256", "Ed25519"] },
        "signature": { "type": "string" },
        "canonicalHash": { "type": "string" }
      }
    },
    "dataPoints": {
      "type": "array",
      "items": {
        "type": "object",
        "required": ["pointId", "sourceDriver", "target", "category", "strategy"],
        "properties": {
          "pointId": { "type": "string" },
          "sourceDriver": { 
            "type": "string", 
            "enum": ["BeckhoffAds", "BeckhoffEtherCat", "SystemCim", "SystemProcess", "SystemDisk", "SystemFileSystem", "OpcUaSubscription", "ModbusTcp"] 
          },
          "target": { "type": "object" },
          "category": { 
            "type": "string", 
            "enum": ["Scalar", "List", "Map", "NestedObject", "Metric", "DeviceState"] 
          },
          "strategy": {
            "type": "object",
            "required": ["type", "intervalMs"],
            "properties": {
              "type": { "type": "string", "enum": ["Periodic", "ChangeOfValue", "OnDemand"] },
              "intervalMs": { "type": "integer", "minimum": 10 },
              "deadband": {
                "type": "object",
                "properties": {
                  "type": { "type": "string", "enum": ["Absolute", "Percentage", "StateChangeOnly"] },
                  "threshold": { "type": "number" },
                  "maxQuietPeriodMs": { "type": "integer" }
                }
              }
            }
          }
        }
      }
    }
  }
}
```

---

## 3. Multi-Recipe Runtime Merger DAG

Multiple operational teams (e.g., Quality Assurance, Maintenance, Controls Engineering) may independently deploy recipes to the same edge node. Executing them as separate independent pollers would cause redundant network traffic, redundant PLC CPU cycles, and duplicate fieldbus packets.

The **Multi-Recipe Runtime Merger** consolidates multiple recipes into a single execution Directed Acyclic Graph (DAG):

**Implementation status**: not implemented (design reference; an unwired prototype was removed, see section 2).

### 3.1 Canonical Source Target Key (CSTK) Deduplication

Every data point target is normalized into a deterministic string key:
$$\text{CSTK} = \text{DriverType} : \text{TargetAddress} : \text{ResourcePath}$$

* Example: Two separate recipes requesting Beckhoff TwinCAT tag `MAIN.stRobot.fActualTorque` generate identical CSTKs:
  `Beckhoff.Ads:192.168.1.10.1.1:851:MAIN.stRobot.fActualTorque`
* The engine merges these into **exactly one physical hardware probe**.

### 3.2 Strictest Minimum-Interval Scheduling

If recipe $A$ requests a tag every $1\,000\text{ ms}$ and recipe $B$ requests the same tag every $250\text{ ms}$, the merged probe executes at:
$$T_{\text{exec}} = \min(T_1, T_2, \dots, T_k) = 250\text{ ms}$$
Design (not implemented): when a sample arrives, it is dispatched immediately to the $250\text{ ms}$ subscriber, and decimated (downsampled) for the $1\,000\text{ ms}$ subscriber.

### 3.3 Scope & Property Union

* For WMI / CIM queries: When multiple queries inspect `Win32_OperatingSystem`, their projected property lists are merged via set union ($\bigcup \text{Columns}$), running a single query rather than multiple WMI round-trips.
* For Process monitoring: Inspection depth promotes to $\max(\text{Depth}_1, \dots, \text{Depth}_k)$.

---

## 4. Deadband & Delta Evaluator

To prevent transmission of unchanged readings, every incoming measurement is meant to pass through the `DeadbandEvaluator`.

**Implementation status**: not implemented on the agent (an unwired prototype was removed, see section 2), so the running agent does not filter readings. Unchanged PLC memory blocks are filtered on the backend instead: `PlcMemoryChangeGate` compares a SHA-256 hash of each block with the previous one and forwards an unchanged block only as a keep-alive every 10 seconds.

1. **Absolute Deadband**:
   Suppresses readings where:
   $$|V_{\text{current}} - V_{\text{previous}}| < \text{Threshold}$$
2. **Percentage Deadband**:
   Suppresses readings where:
   $$\frac{|V_{\text{current}} - V_{\text{previous}}|}{|V_{\text{previous}}|} \times 100 < \text{Threshold}\%$$
3. **High-Speed Non-Cryptographic Layout Hashing (`xxHash64`)**:
   For complex DUT structs, array payloads, and maps, numeric deadband calculations are impractical. The evaluator serializes the value to JSON and computes a 64-bit hash via `System.IO.Hashing.XxHash64`. If the hash matches the previous sample, the reading is dropped as zero-delta.
4. **Heartbeat TTL Synchronization (`maxQuietPeriodMs`)**:
   If a measurement remains steady for longer than `maxQuietPeriodMs` (default: 15 minutes), the deadband filter is bypassed and a forced heartbeat reading is emitted (`isHeartbeatForced = true`). This confirms to the backend that the edge sensor is alive and operational.

---

## 5. Bandwidth Throttling & Priority Egress

The agent design uses a 4-tier prioritized queue architecture to protect factory network bandwidth.

**Implementation status**: not implemented (an unwired prototype that never actually delayed a send was removed, see section 2): live reports are published directly over MQTT 5 (QoS 1) without priority queues, rate limiting or compression. The trigger engine's priority (section 11) is only recorded in the report.

| Priority Tier | Max Queue Size | Target Flush Latency | Flush Trigger Condition | Typical Payload Types |
| :--- | :--- | :--- | :--- | :--- |
| **`P0_CriticalAlarm`** | Unbounded | **< 10 ms** | Immediate (0 batch delay) | Emergency stops, safety interlocks, EtherCAT frame drop, thermal limits. Not batched. |
| **`P1_HighOperational`** | 5,000 items | **< 200 ms** | ≥ 10 items or 200 ms elapsed | Soft-PLC state transitions (`Run` → `Stop`), drive error fault codes. |
| **`P2_MediumMetrics`** | 20,000 items | **1 s - 5 s** | ≥ 100 items or 2,000 ms elapsed | Spindle speed RPM, pneumatic line pressure, motor torque. |
| **`P3_LowInventory`** | 50,000 items | **5 m - 15 m** | ≥ 1,000 items or 5 mins elapsed | Installed software versions, SMART disk wear metrics, OS patch levels. |

### Dynamic Alarm Threshold Escalation

Design (not implemented): if a standard metric in tier `P2` (e.g., motor temperature) breaches an alarm threshold ($T > 85^\circ\text{C}$), the evaluator promotes that specific telemetry packet to **`P0_CriticalAlarm`**, flushing it to the network immediately. No code promotes packets yet; the live trigger engine (section 11) escalates whole reports instead.

### Token Bucket Rate Limiter

Design: a token bucket fed by an egress limit (formerly `AgentConfig.MaxNetworkEgressBytesPerSec`, removed from the configuration together with `DeadbandTolerancePercentage` and `DeltaEvaluationAlgorithm`; existing `agent.json` files that contain them still load and keep them as unknown properties), refilled continuously by elapsed wall-clock time, delaying sends when empty (`P0` exempt).

### Adaptive Compression

Design: batch payloads ≥ 256 bytes compressed with GZip. Live reports are protobuf over MQTT without compression.

---

## 6. Offline Store-and-Forward Spooling

During network partitions or central server maintenance, the agent keeps every system_info report whose MQTT publish failed in a local file queue (`LocalTelemetrySpooler` on `DurableRecordQueue`). The SQLite (WAL) spool with priority tiers that this section originally specified was not built; there are no priorities in the spool.

* **Location** (`AgentPaths.Resolve`, first writable directory): `HEIMDALL_SPOOL_DIR` when set (the packaged Linux service uses `/var/lib/heimdall-agent/spool`), otherwise `<install dir>/telemetry_spool`, otherwise `<state dir>/telemetry_spool`. Crash dumps live in `<spool>/crash_dumps`; the supervisor delivers them after a restart to `POST /api/v1/DiagnosticSnapshot/crash-telemetry` with the agent key in `X-Heimdall-Agent-Key` (the same `HEIMDALL_AGENT_KEY` as on MQTT; recipe change events to `recipe-changed` carry it too). The backend stores them in `agent_crash_reports` for the client PC whose machine identifier they name (host names are never matched), with a `Critical` `AgentCrash` agent event; it refuses a report without an identifier (`400`, set aside in `crash_dumps/rejected/`) and stores nothing for an identifier no client PC has (`404`: the agent keeps the report and sends it again, e.g. after its first report registered the PC, for up to 7 days before it sets it aside; the agent's other reports go on meanwhile) and lists them at `GET /api/v1/DiagnosticSnapshot/crash-reports?clientPcId=&machineIdentifier=&limit=` (policy `EndpointConfigManagement`, tenant-filtered, newest first, at most 200).
* **Record format**: one file per record, written atomically (temp file, flush to disk, rename). Each file holds a checksum envelope `{"format":"heimdall.spool","version":1,"enqueuedAtUtc":"...","sha256":"...","payload":"..."}` around the report JSON. The payload is encrypted at rest according to `SpoolEncryptionMode` (`SpoolPayloadProtector`): `AES_256_GCM` (default) and `DPAPI` store `hsenc1:` + base64(nonce, tag, AES-256-GCM ciphertext); `Plaintext` stores the JSON. The 256-bit data key is created on first use in `<state dir>/spool.key`: DPAPI-wrapped (machine scope) with an administrators-only ACL on Windows, raw with mode 0600 on Linux. Plaintext records of earlier versions are still drained, and encrypted records stay readable after switching to `Plaintext` while the key exists. A record that cannot be decrypted (key lost, tampered) is set aside in `corrupt/`; when the key file exists but is unusable, new records are rejected rather than written in clear (counted in `diagnostics.spool.rejectedRecords`). Back up or exclude `spool.key` from write filters together with the state directory (`Set-HeimdallUwfExclusions.ps1`, `DEPLOYMENT_HA.md` section 4).
* **Quota**: `MaxSpoolDiskMb` (default 500 MB); when it is reached the oldest records are evicted first.
* **Damaged records**: an empty, zero-filled, truncated or checksum-failing file (what a power loss or BSOD can leave behind) is moved to `corrupt/` (the last 20 are kept) and skipped; a record whose processing throws 3 times is set aside as poison. Neither blocks the records behind it.
* **Drain Algorithm**: after the next live report has been published successfully, the spool is drained oldest-first, one drain at a time. The drain stops at the first record that cannot be sent, which stays queued. There is no backoff schedule; the next drain follows the next successful report. A drained report is sent with `SystemInfoRequest.replayed = true`: the backend keeps the client PC's current state (inventory, metadata, free disk, CPU / RAM) and files its resource values in the per-minute history under the minute it was collected (its own time plus the device's clock offset), not under the drain's minute. For agents without the field the backend takes a report older, by the agent's clock, than the device's latest one as replayed.

---

## 7. Industrial Protocol Drivers & Specifications

**Implementation status** (November 2026): OPC UA (7.3), Modbus TCP (7.4) and ADS (7.1) clients and an OPC UA PubSub subscriber (7.7) exist and run from `AgentConfig.PlcDrivers` in every environment (7.6). OPC UA, Modbus TCP and OPC UA PubSub over MQTT are verified against real protocol implementations in tests; the ADS client is not verified against a TwinCAT runtime (7.1, *Unverified*), PubSub UDP multicast and vendor publishers are not verified (7.7). ADS sum commands, EtherCAT diagnostics, the double-buffered `_data` block read (7.2), writes to the PLC other than into the command inbox of the Heimdall bridge block over ADS (7.1, 7.2; Lua `plc.write` / `plc.command`, not verified against a TwinCAT runtime) and PubSub message security are not implemented. The operating-system probes (7.5) are real.

### 7.1 Beckhoff TwinCAT ADS & EtherCAT Diagnostics

* **ADS client**: `AdsPlcDriver` (`Infrastructure/Beckhoff/`) on Beckhoff's `Beckhoff.TwinCAT.Ads` 7.0.389 and `Beckhoff.TwinCAT.Ads.TcpRouter` 7.0.389 (both MIT; the PLC side still needs its TwinCAT runtime licence). One driver per `PlcDrivers` entry with `Kind: "Ads"`; `Endpoint` is `AmsNetId[:port]` (port 851 = PLC runtime 1 by default). Per connection it connects through the AMS router, loads the symbol table, reads every configured symbol by its instance path (`MAIN.fSpindleRpm`, `GVL.stLine.nParts`; members of structures are looked up as sub-symbols), then registers an on-change ADS device notification per symbol (`Ads.ReadMode: "Notification"`, cycle = the point's `SamplingIntervalMs`) or reads all symbols every publish interval (`"Poll"`). The ADS state (`Run`, `Stop`, `Config`, ...) is read every 5 s as keep-alive and shown in the driver health (`detail`); a failed read ends the connection and the driver host reconnects with back-off. Values are good only while the runtime is in `Run`: in any other state the program does not update them, so they are bad (no data, nothing is published), also in `Poll` mode. When the runtime returns to `Run`, or the target reports that the notification handles are invalid (a downloaded program changes the symbol version, `AdsSymbolVersionChanged`; 0-size notifications, `AdsNotificationsInvalidated`), the session ends and the next one reloads the symbols and registers the notifications again. An unknown symbol is reported in the health and has no value, as is a symbol that reads but whose notification the target refuses (an ADS error of that symbol, such as the target's notification limit); the others keep updating. Values: IEC primitives as such, `TIME` / `LTIME` as milliseconds, arrays as lists; structures (struct, union, function block, program, or arrays of them) have no value: the point is bad and the driver health says the structure is not supported (configure its members as points).
* **Writes (bridge block only)**: `AdsPlcDriver` is the only driver that implements `IPlcWriter`; OPC UA, Modbus TCP and PubSub drivers refuse writes. It writes only the scalar members of `stCommand` of the Heimdall bridge block named by `Ads.BridgeInstance` (e.g. `MAIN.fbBridge`; unset by default = every write refused; validated as a plain instance path), on behalf of Lua plugins with capability `plc.write` (`plc.write`, `plc.command`, `docs/api/LUA_AGENT_API.md` 4.6). A write is refused, with nothing sent, unless the driver is connected with the runtime in `Run`, the instance's type is `FB_HeimdallTelemetryBridge` and its `stCommand` a `ST_HeimdallBridgeCommand` (fail closed on any other type), the member path is well formed (no `..`, `^`, whitespace, negative or non-decimal index), the symbol table resolves the target to exactly that instance path below `stCommand` as a writable primitive (not a pointer, reference, property, array or structure; the comparison is on the resolved symbol's instance path, not on the requested text), the value converts to the member's type without loss (`AdsWriteValueConverter`: no truncation, rounding or wrap; NaN and infinities refused; REAL only when exact), no command is pending (`nAckRequestId` = `stCommand.nRequestId`), and, for a single member write (`plc.write`), the member is not one of the command hand-over: `nRequestId`, `nCommand` and `fParam[i]` are written only by `SendCommandAsync` (`plc.command`), so no writer combines its command with another's parameters or replays the previous one (security review r8 F4). `IAdsConnection.Describe` / `WriteAsync` carry this; `BeckhoffAdsConnection` walks member and array-element sub-symbols and writes with `IValueSymbol.WriteValueAsync`. A command (`SendCommandAsync`) checks all targets first, is refused while the block's `nAckRequestId` differs from `stCommand.nRequestId`, then writes `fParam[0..3]`, `nCommand` and `nRequestId` last as separate ADS writes (not a sum command), serialised per driver. Writes are refused when the agent cannot audit them durably (no machine identity yet). Every attempt that passed the plugin's capability check is audited (refusals coalesced: one per second per plugin, the same reason once a minute, the rest counted into the next record; refusals stop being stored once the outbox is half full): agent log plus the durable audit outbox (`<state>/audit-outbox`, `IAgentAuditOutbox` in `AgentLifecycleService`), published on the `events` topic as source `AgentPlcWrite` (`heimdall.plc-write/1`) and stored by the backend in `agent_events` (message text with every field; the JSON payload is not stored). *Unverified* against a TwinCAT runtime, like the rest of the ADS client; `AdsPlcDriverTests` covers the checks against a fake connection.
* **Router** (`Ads.RouterMode`): `System` (default) uses the host's AMS router (TwinCAT XAR or the TwinCAT ADS router service on Windows; the route to the PLC is configured there). `Embedded` starts Beckhoff's managed router (`AmsTcpIpRouter`, `AdsRouterService`) inside the agent with `Ads.LocalAmsNetId` and adds a route to `Ads.RemoteHost` per target, for Linux and Windows hosts without TwinCAT. It listens on TCP 48898, for the PLCs and, on 127.0.0.1, for the agent's own ADS clients (also on Linux, where the library would otherwise use a Unix socket under `/run/ams` that only TwinCAT for Linux provides), so it cannot run next to a TwinCAT router or the dev ADS simulation server; a router that does not start (port taken) is not kept: the driver reports `the embedded ADS router did not start` and its next connect attempt tries again, and a router that stopped is started again. All embedded drivers of one agent share the same `LocalAmsNetId`. The PLC needs a static route back to that Net ID and the agent's IP address (TwinCAT XAE: *Routes*, or `StaticRoutes.xml` on the PLC).
* **Unverified** (no TwinCAT runtime is available to the test suite): everything that talks to a real target through `BeckhoffAdsConnection` and `AdsRouterService`: connect and symbol upload, symbol lookup of nested members, the value types the symbol loader returns for `ENUM`, `DATE_AND_TIME`, `STRING(n)` and structures, notification behaviour after a PLC online change or a TwinCAT restart (the driver re-registers on the events above; whether a runtime sends them as Beckhoff documents is not verified), the embedded router's route handling, and Windows hosts with TwinCAT XAR installed. `AdsPlcDriverTests` covers the driver's connection management (keep-alive, reconnect, unknown symbols, notification and poll modes, runtime state changes, invalidated notifications) and value mapping against a fake `IAdsConnection`, and the embedded router's configuration check.
* **Dev simulation**: `AdsSimulationServer` (port 48898, dev features only, section 9) and `AdsMemoryReporter` still publish simulated `MAIN.*` variables as the `MAIN.Station1.Telemetry._data` block; they are independent of the configured drivers and never run in Production.
* **Standard Ports**:
  * Port `10000`: TwinCAT System Service (queries runtime state: Run, Config, Stop).
  * Port `851`: TwinCAT 3 PLC Runtime 1 (symbol browsing and data reading).
  * Port `0xFFFF`: EtherCAT Master diagnostics.
* **ADS Sum Commands (`0xF080`)** (design, not implemented):
  Rather than issuing hundreds of individual network requests, the driver packs multiple symbol handles into a single ADS Sum Command request. The TwinCAT PLC resolves all tags in memory in a single cycle and returns a single concatenated response buffer.
* **EtherCAT Master Diagnostic Registers** (design reference, not implemented): there is no EtherCAT master connection to read them from. An unwired, untested decoder (`EtherCatDiagnosticsHelper`) was removed in November 2026; it is in the git history for when an ADS client exists.
  * IndexGroup `0x00000003`, Offset `0x00000100`: EtherCAT Master State (`0x1`=INIT, `0x2`=PREOP, `0x3`=BOOT, `0x4`=SAFEOP, `0x8`=OP).
  * `DevState` Bitmask:
    * `0x0001`: Physical link error on primary port.
    * `0x0002`: I/O locked.
    * `0x0008`: Missing cyclic frames (frame dropped by network switch or cable defect).
    * `0x0800`: At least one slave in error state.
    * `0x1000`: Distributed Clocks (DC) synchronized flag lost.
  * IndexGroup `0x00000009`: Reads full slave topology array (`ST_EcSlaveState`).
  * IndexGroup `0xF302`: CAN application protocol over EtherCAT (CoE) SDO read/write.
  * Register range `0x0300..0x0307`: Hardware ESC physical CRC error counters per port.

### 7.2 TcOpen OOP Standard & Standalone Double-Buffered Bridge

* **`ITcoHeimdallTelemetry` Contract**:
  Industrial software implementing the TcOpen framework standardizes telemetry via an interface defining:

  ```pascal
  INTERFACE ITcoHeimdallTelemetry EXTENDS ITcoComponent
  METHOD UpdateTelemetry : BOOL
  PROPERTY SequenceId : ULINT
  ```

  Components output their data into a flat, strongly-typed `_data` variable containing pure IEC standard types (scalars, DUTs, flat arrays).
* **Pointer-Free Network Safety**:
  The Heimdall Agent is designed to read `<SymbolPath>._data` as a fixed byte layout. It never attempts to dynamically traverse `POINTER TO` or `REFERENCE TO` fields across the network, eliminating memory violation risks in real-time PLC kernels. The byte-layout decoder (`StructTelemetryBinder`) exists and is unit-tested but is not used by `AdsPlcDriver`, which reads symbols through Beckhoff's typed symbol loader; reading `_data` as one raw block (and the double-buffer sequence check of `FB_HeimdallTelemetryBridge`) is not implemented. Configure the `_data` members as points instead.
* **`FB_HeimdallTelemetryBridge` (Standalone TwinCAT 3)**:
  For vanilla TwinCAT projects not using TcOpen, Heimdall provides a drop-in Function Block (`FB_HeimdallTelemetryBridge.TcPOU`) implementing lock-free double buffering (`stTelemetryBuffer[0..1]`). While the PLC cyclic task writes to buffer index $i$, external ADS clients read from index $1 - i$. A sequence counter validates that no torn reads occurred during copy.
* **Command inbox of the bridge block** (`docs/plc/FB_HeimdallTelemetryBridge.TcPOU`): the only place the agent writes on a PLC. `stCommand : ST_HeimdallBridgeCommand` (`nRequestId : UDINT`, `nCommand : UDINT`, `fParam : ARRAY[0..3] OF LREAL`) is a `VAR_INPUT` that ADS clients write and the call of the block never assigns. When `stCommand.nRequestId` is not 0 and differs from `nAckRequestId`, the block copies the inbox to `stReceivedCommand`, sets `nAckRequestId` to its request id, counts `nCommandsReceived` and sets `bNewCommand` for that one call. Because the agent writes `nRequestId` last and writes nothing into the inbox while a command is pending, a command sent with `plc.command` is never handed over half-written, although the writes are separate ADS requests (`plc.write` cannot write `nRequestId`, `nCommand` or `fParam`, so a command is never assembled from pieces of different writers). The lock is per driver: two driver entries for the same PLC and bridge instance are not serialised against each other. The block only latches and hands over: the PLC programmer decides what each `nCommand` means, ignores unknown ones and validates every `fParam` against the machine's limits and state. `nAckRequestId` means received, not executed; the agent reads it as a normal configured point when a plugin needs it. Not compiled or run in TwinCAT here.

### 7.3 OPC UA Client Driver

`OpcUaPlcDriver` (`Infrastructure/Opc/`), on the OPC Foundation .NET Standard stack (`OPCFoundation.NetStandard.Opc.Ua.Client` 1.5.378.182, MIT). One driver per `PlcDrivers` entry with `Kind: "OpcUa"`; it runs in every environment and never produces simulated values (section 7.6 for the shared driver host).

* **Endpoint selection**: `GetEndpoints` on the configured `opc.tcp://` URL, then the endpoint with exactly the configured `SecurityPolicy` (`None`, `Basic256Sha256`, `Aes128_Sha256_RsaOaep`, `Aes256_Sha256_RsaPss`) and `SecurityMode` (`None`, `Sign`, `SignAndEncrypt`); there is no downgrade when the server lacks it (the error lists what it offers). The announced host name is replaced by the configured one (servers in containers or behind NAT announce names the agent cannot resolve). Defaults: `Basic256Sha256` / `SignAndEncrypt`. `None` in the Production environment needs `AllowUnsecured: true` on the driver (section 7.6, validation).
* **Certificates** (`OpcUaClientApplication`, under `<state dir>/opcua/pki`): `own/` holds the agent's application instance certificate (RSA 2048, SHA-256, self-signed, created on first connect; application URI `urn:<host>:Heimdall:EdgeAgent`). The server must trust it for `Sign` / `SignAndEncrypt`: copy `own/certs/*.der` into the server's trusted store. `trusted/<driver>/` and `issuers/<driver>/` (the driver name; a name that starts or ends with a dot, or is a Windows device name, is stored as `~` and its hexadecimal UTF-8, so every driver has a directory of its own) are rewritten from the configuration at every connect: the driver's `OpcUa.TrustedServerCertificatesPem` (server certificates or their CAs) and, only with `OpcUa.TrustAgentCaCertificates: true`, the agent's `TrustedCaCertificatesPem` (the agent's general trust bundle, e.g. an enterprise CA that also issues machine certificates, does not vouch for PLC servers by default). For `Sign` / `SignAndEncrypt` the server certificate must name the host of the configured `Endpoint` (DNS name or IP address in its subject alternative names; `BadCertificateHostNameInvalid` otherwise), unless that exact certificate is listed in `TrustedServerCertificatesPem` (pinned), where the host name adds nothing. Untrusted server certificates are never accepted automatically; a refused one is copied to `rejected/` and logged with its thumbprint, so an operator can review it and add it to `TrustedServerCertificatesPem`.
* **Session**: anonymous, or `UserName` / `Password` (the password is redacted by the local API). Session timeout, keep-alive interval and operation timeout are configurable (60 s / 5 s / 15 s).
* **Reads and subscriptions**: every configured node (`Points[].Address`: `ns=2;s=...`, `i=2258`, or `nsu=<namespace URI>;s=...`, resolved against the server's namespace table; a point whose namespace the server does not know is reported and has no value, and the other points go on) is read once at connect, then one subscription (publishing interval `OpcUa.PublishingIntervalMs`, default the driver's `PublishIntervalMs`) monitors each node with its `SamplingIntervalMs`, queue size 1 and an optional data change filter (`DeadbandType` `Absolute` or `Percent` with `DeadbandValue`). A node the server rejects (unknown node id, bad status, or a monitored item the server refuses although the node reads, e.g. a `Percent` deadband on a node without EURange or the server's monitored-item limit) is counted as an error in the driver health and has no value (the value read at connect is not kept); the other nodes keep flowing and the published block is `QUALITY_UNCERTAIN`.
* **Reconnect**: a keep-alive with a bad status ends the session; the driver host marks the values bad and reconnects with back-off (1 s doubling to 60 s, +/- 20 % jitter, reset after a session that delivered values stayed connected for at least 60 s), creating a new session and subscription. Subscriptions are not transferred.
* **Values**: OPC UA built-in types become plain values (numbers and booleans as such, `LocalizedText` as text, `DateTime` as timestamp, arrays and arrays of arrays as lists of at most 256 elements); structures (ExtensionObjects, decoded or not), deeper arrays and other values without a plain form have no value: the point is bad and the driver health says `structure not supported` (configure the structure's members as nodes instead). `Scale` / `Offset` apply to numbers.
* **Not implemented**: address space browsing with continuation points (node ids are configured explicitly; find them with a client such as UaExpert), events and alarms, method calls, writes, reverse connect, GDS certificate management, and the 2.0 line of the stack (1.5.378 is the maintained 1.x line; moving to 2.0 is an API migration).
* **Verified** against the OPC PLC simulation server (`mcr.microsoft.com/iotedge/opc-plc:2.15.13`) by the gated tests in `OpcUaPlcDriverTests` (`HEIMDALL_TEST_OPCUA`): unsecured read and subscription, an unknown node next to good ones, a node whose monitored item the server refuses (bad, not frozen at its first value), `Basic256Sha256` / `SignAndEncrypt` refused for an untrusted server and accepted once its certificate is configured (pinned: opc-plc's certificate names its container, not `localhost`), and reconnect after a server restart. The host-name check for CA-issued certificates and the agent CA opt-in are tested against the stack's certificate validator with a test CA (`OpcUaPlcDriverTests`), not against a server presenting a CA-issued certificate.

### 7.4 Modbus TCP Driver

`ModbusTcpPlcDriver` (`Infrastructure/Modbus/`), with FluentModbus 5.3.2 (MIT) for the Modbus TCP framing. One driver per `PlcDrivers` entry with `Kind: "ModbusTcp"`; `Endpoint` is `host[:port]` (port 502 by default).

* **Function codes**: `FC01` Read Coils, `FC02` Read Discrete Inputs, `FC03` Read Holding Registers, `FC04` Read Input Registers, selected by the point's `Area` (`Coil`, `DiscreteInput`, `HoldingRegister` (default), `InputRegister`). Addresses are 0-based protocol addresses (`40001` in Modicon notation is holding register `0`). Writes (`FC05`/`FC06`/`FC16`) are not implemented.
* **Unit id**: `Modbus.UnitId` (default 1; many TCP-native devices answer only on 255 or 0).
* **Data types** (`DataType`): `Bool` (coils and discrete inputs only), `Int16`, `UInt16` (default for registers), `Int32`, `UInt32`, `Float32`. 32-bit values span two registers in the order of `WordOrder`: `ABCD` (default, big endian, e.g. Siemens), `CDAB` (word swap, e.g. Schneider, ABB and many meters), `BADC`, `DCBA`. `ModbusEndiannessConverter` decodes them (the `Int32` decoder previously honoured only `CDAB`; it now handles all four orders and `UInt32` was added). `Scale` / `Offset` turn raw counts into engineering units (`raw * Scale + Offset`).
* **Request planning** (`ModbusReadPlan`): points of one area whose addresses are at most `Modbus.MaxGap` (default 5) registers apart are merged by `OptimizeRegisterBlocks` into one request of at most `Modbus.MaxRegistersPerRead` (default 120, protocol limit 125) registers; coils and discrete inputs up to 2000 bits per request.
* **Polling and errors**: all requests every `Modbus.PollIntervalMs` (default the driver's `PublishIntervalMs`). An exception response (illegal address, device busy) marks only that request's points bad and counts an error; a response timeout (`Modbus.TimeoutMs`, default 3 s), a closed socket or a failed connect ends the connection, and the driver host reconnects with back-off (section 7.6).
* **Verified** in `ModbusTcpPlcDriverTests` against FluentModbus' in-process Modbus TCP server on a loopback port (hermetic, part of the default suite): unit id, all four areas, `Int16` / `UInt16` / `Int32 CDAB` / `Float32 ABCD`, scaling, an exception response next to good requests, and reconnect after the server went away. Not verified against vendor hardware.

### 7.5 Operating System & Hardware Inspection Probes

* **Windows Hardware Probes**:
  * P/Invoke queries against `setupapi.dll` and `cfgmgr32.dll` matching `GUID_DEVCLASS_NET` to detect installed Beckhoff Real-Time Virtual Ethernet adapters (`TcRTEthernet`, `TcEth`).
  * Registry scanner querying 32-bit and 64-bit uninstall hives:
    * `HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall`
    * `HKLM\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall`
* **Linux Kernel Probes**:
  * Directly reads and parses `/proc/cpuinfo` and `/proc/meminfo`.
  * Network adapters and their link state come from .NET's `NetworkInterface` API; `/proc/net/dev`, `/sys/class/net/*/speed` and `operstate`, and a systemd D-Bus service tracker are not implemented.
* **Process CPU Delta Sampling**:
  Measures process CPU usage by recording user/kernel time deltas divided by system wall-clock elapsed time across sampling intervals, rather than relying on instantaneous, uncalibrated counters.

### 7.6 Driver Host, Configuration & Health

* **Configuration**: `AgentConfig.PlcDrivers` in `agent.json` (local file or signed `UPDATE_CONFIG`; `POST /api/config` changes only `BackendUrl`), a list of `{ Name, Kind, Enabled, Endpoint, StationId, SymbolName, PublishIntervalMs, Points[], OpcUa | Modbus | Ads | OpcUaPubSub }`. A point is `{ Field, Address, Scale, Offset }` plus the protocol's own settings (`SamplingIntervalMs`, `DeadbandType` / `DeadbandValue` for OPC UA; `Area`, `DataType`, `WordOrder` for Modbus; `DataType` for PubSub RawData fields). `packaging/agent/plc-drivers.example.json` has one example per kind and ships with the agent packages; the test suite validates it.
* **Validation** (`PlcDriverConfigValidator`, part of `AgentConfigValidator`): unique names (at most 32 drivers), a block symbol (`SymbolName`, default `{Kind}.{Name}`) that no other enabled driver publishes (ADS: for the same `AmsNetId:port`), because the backend tells blocks apart by AMS address and symbol name, known kinds, endpoint syntax per kind (opc.tcp URL, `host[:port]`, AMS Net ID), 1-1000 points with unique field names, node id / register / symbol syntax, Modbus area and data type compatibility, finite scale, interval and timeout ranges, matching OPC UA policy and mode, parseable trust list, OPC UA `None` in the Production environment only with `AllowUnsecured`, embedded ADS router settings (one shared `LocalAmsNetId`), the PubSub settings of 7.7. A configuration update with a broken enabled driver is refused; a broken driver read from disk is disabled (`Enabled: false`, kept in the file) and the issue is listed under `diagnostics.configuration.issues` in `/api/status`. Problems of disabled drivers are warnings.
* **Running** (`PlcDriverHost`, hosted service): starts every enabled driver in every environment, without dev features and without any simulation fallback, and restarts all drivers when the enabled driver configuration or the agent's CA bundle (`TrustedCaCertificatesPem`, which OPC UA trust lists and `mqtts://` PubSub drivers use) changes (checked every 5 s). Publishing, the configuration check, the Modbus poll interval, the ADS keep-alive and the PubSub message timeout are timed on the monotonic clock, so a wall-clock step (NTP, an operator setting the clock) does not pause them; the timestamps in blocks and health stay wall-clock times. Each driver reconnects on its own with back-off (1 s doubling to 60 s, +/- 20 % jitter, reset after a session that delivered values stayed connected for at least 60 s); while it is disconnected its values are marked bad and nothing is published for it.
* **Publishing**: every `PublishIntervalMs` per driver, while MQTT is connected, one `AdsPlcMemoryBlock` on `heimdall/devices/{id}/plc_memory` at QoS 0 (live values are not spooled): `symbol_name` = `SymbolName` or `{Kind}.{Name}`, `plc_type_name` = `Heimdall.{Kind}`, no raw memory, `structured_value` = a struct with one field per point that currently has a good value (configuration order; a point with bad quality is left out, and the backend then shows its station field as no data instead of its last good value: a block replaces the station fields its source, i.e. device and symbol, reported before, unless another source still reports one), `quality` `QUALITY_GOOD` when all points are good and `QUALITY_UNCERTAIN` otherwise; when every point read so far is bad, the block still goes out with the same symbol and metadata but no field and `QUALITY_BAD` (never a bad point's last value): the backend then clears the block's station fields and broadcasts the clear at once instead of after the source's staleness window (nothing is sent before the driver has read a point, and such a block does not count as a publish in the driver's health), `timestamp` = the newest source timestamp (the PLC's clock; the backend never takes it as later than the block's arrival, so a clock running ahead cannot keep a dead station fresh, and logs such a clock at most every 10 minutes per device), metadata `Driver`, `DriverKind`, `Endpoint` and, when configured, `StationId` (how the backend picks the station when a controller serves several). `ams_net_id` / `ams_port` are set for ADS drivers only. The backend's `StationTelemetryExtractor` recognises fields named after station telemetry (`SpindleRpm`, `TemperatureC`, `PowerKw`, `PartsProduced`, `CycleTimeSeconds`, `MachineState`, ...; prefixes and separators are ignored), so name points after those fields; other fields reach the PLC memory metadata but not the station snapshot. The change gate drops unchanged blocks as for any PLC block.
* **Health**: per driver `name`, `kind`, `endpoint`, `state` (`Connecting`, `Connected`, `Reconnecting`, `Stopped`), `connected`, `lastConnectedAt`, `lastReadAt`, `lastPublishedAt`, `readCount`, `errorCount`, `reconnectCount`, `publishCount`, `lastError` / `lastErrorAt`, `detail` (ADS runtime state; PubSub message summary), `pointsConfigured`, `pointsGood`, and for PubSub drivers `pubSub` (7.7). Shown in `GET /api/status` (`plcDrivers`; `opc` summarises the OPC UA drivers), `GET /api/diagnostics/dump` (with the latest values) and the dashboard's *PLC Drivers* card, and sent with every system report in the `IndustrialOT` component (`PlcDrivers`), which the backend copies into `client_pcs.system_metadata.PlcDrivers`; the web app's client PC view (`/dashboard/clients`, controller card) shows them per driver: state, endpoint, last read / publish, read / publish / error / reconnect counts, good points and the last error (`PlcDriverHealthPanel.vue`, `app/utils/plcDrivers.ts`). No protobuf change was needed. Driver state changes are not sent as `AgentEventMessage` events, and the backend raises no alert for a disconnected driver.
* **Packaging**: the OPC Foundation stack (client and PubSub) and the Beckhoff libraries are bundled into `heimdall-agent.exe`; single-file publishing of them is not verified on Windows.

### 7.7 OPC UA PubSub Subscriber

`OpcUaPubSubPlcDriver` (`Infrastructure/OpcPubSub/`), one driver per `PlcDrivers` entry with `Kind: "OpcUaPubSub"`, for PLCs that publish OPC UA Part 14 NetworkMessages instead of (or next to) serving an OPC UA server. It sits behind the same `IPlcDriver` contract, so validation, back-off, health and the `plc_memory` publish path (7.6) are unchanged.

* **Stack**: decoding uses the OPC Foundation PubSub library (`OPCFoundation.NetStandard.Opc.Ua.PubSub` 1.5.378.182, MIT, the same version as the client stack): `UadpNetworkMessage` / `JsonNetworkMessage` decode each message against one `DataSetReaderDataType` built from the driver configuration (`OpcUaPubSubDecoder`). There is no Heimdall UADP or JSON decoder. The library's own `UaPubSubApplication` and transports are not used: its MQTT connection does not report the broker session, reconnects on its own 5 s loop, logs every message at Information, validates broker certificates through OPC certificate stores on disk and is built against MQTTnet 5.0 (the agent uses 5.2); the agent's transports below feed the library's decoders instead. The library's publisher side (`UaPubSubApplication` with MQTT and UDP transports, `CreateNetworkMessages`) is what the tests publish with.
* **Transports** (by `Endpoint` scheme):
  * `mqtt://host[:1883]` / `mqtts://host[:8883]` (`MqttPubSubTransport`, MQTTnet, MQTT 3.1.1, clean session): `OpcUaPubSub.Topic` (data, `+` / `#` allowed) and `MetaDataTopic`, both at QoS 0; `UserName` / `Password` (the password is redacted like the other secrets); `ClientId` (default `heimdall-pubsub-<name>-<random>`). `mqtts://` checks the broker certificate (host name and chain) against `TrustedBrokerCertificatesPem` plus the agent's `TrustedCaCertificatesPem`, or the operating system's trust store when both are empty; `ClientCertificatePath` / `ClientCertificatePassword` add a PKCS #12 client certificate. "Connected" is the broker session; a lost session or a refused subscription reconnects with the driver back-off. Encodings: `Json` (default) and `Uadp`.
  * `opc.udp://address[:4840]` (`UdpPubSubTransport`, UADP only): a multicast group is joined on `NetworkInterface` (name or IPv4 address; the default interface when empty) with the port bound with address reuse; any other address is bound for unicast (`0.0.0.0` for every interface). A multicast driver hands on only the datagrams whose destination is its group (checked per datagram; on Linux `IP_MULTICAST_ALL` is also turned off): unicast datagrams to the port and other groups joined on the host for the same port are dropped. Each datagram is one NetworkMessage. "Connected" is the bound socket. The agent must be on the publisher's L2 segment or behind multicast routing.
* **Filters**: `PublisherId` (compared as text, so `42` matches a UInt16/UInt32/Byte id and `plc-7` a String id; any when empty), `WriterGroupId` (UADP; JSON messages carry none), `DataSetWriterId` (0 = any). Messages of other publishers, groups or writers, discovery messages and unused metadata count as `filtered`.
* **DataSet metadata** (`MetaDataSource`): `Configured` (default): `DataSetFields` (`{ Name, DataType }` in the publisher's order) or, when empty, the points' addresses in configuration order; `ConfigurationMajorVersion` must equal the major version the publisher puts in its DataSetMessages (0 when it sends none), otherwise every message is a decode error. `Publisher`: the DataSetMetaData of `DataSetWriterId` (JSON `ua-metadata` or UADP discovery response, on `MetaDataTopic` / the data topic, or the UDP address); until one arrived, DataSetMessages are counted as `awaitingMetaData`; a newer ConfigurationVersion replaces it. A DataSetMetaData without the field of a configured point (renamed or removed on the PLC) marks that point bad (no value) and records the field in the driver health, instead of the point keeping its last value as good. Field types matter only for RawData field encoding. JSON field encoding is configured (`FieldEncoding`: `Variant`, `RawData`, `DataValue`); UADP announces it per message. JSON messages with and without DataSetMessage header, as array or single message, are accepted.
* **Mapping**: each DataSet field updates every point whose `Address` is the field name (`Scale` / `Offset` apply); values are converted like OPC UA client values (7.3); the timestamp is the field's source timestamp, else the DataSetMessage timestamp, else the receive time; a field with a bad status is a bad point. With Variant field encoding a Bad field arrives as a Variant holding its StatusCode and an Uncertain one as a Variant holding a DataValue (Part 14): both count by that status, so they are bad points too; a StatusCode is the value only in a field declared as `StatusCode`. Name the points after the station fields (`SpindleRpm`, `TemperatureC`, `PartsProduced`, `MachineState`, ...) so `StationTelemetryExtractor` recognises them. Delta frames update only the fields they carry. `PublishIntervalMs` still sets how often the latest values are published. When no DataSetMessage arrived for `MessageTimeoutMs` (default 30 s) the values are marked bad (the driver's block is then published without values, which clears them on the backend) and the error is recorded; the next message makes them good again.
* **Security**: only unsecured messages are supported. The library decodes the UADP security header but neither verifies signatures nor decrypts, and there is no Security Key Service client, so a UADP DataSetMessage whose header announces message security (`ExtendedFlags1` security bit, i.e. signed or encrypted) is refused before its payload is decoded and counted as `securedRefused` (and as an error with the source). JSON messages have no message security in Part 14; use `mqtts://` and broker authentication. In the Production environment `opc.udp://` and plain `mqtt://` need `AllowUnsecured: true` (messages unsigned, publisher not authenticated); `mqtts://` does not.
* **Health** (`pubSub` in the driver health, 7.6): `messagesReceived`, `dataSetMessages`, `metaDataMessages`, `filtered`, `decodeErrors` (malformed messages, field count or metadata major version mismatch; the stack's swallowed decode exceptions are captured), `securedRefused`, `awaitingMetaData`, `sequenceGaps` (a DataSetMessage sequence number that does not follow the previous one of the same publisher and writer: loss, duplicate or reorder; 0 restarts the count; 16-bit wrap for UADP, 32-bit for JSON; at most 64 publisher/writer pairs are tracked, because their ids come from unauthenticated messages, and the tracking starts over after the message timeout), `lastMessageAt`, `lastDataSetAt`, `metaDataSource`, `metaData` (name, version, field count). `detail` summarises them for the dashboard and the web app, which show it without changes. Messages over 1 MiB are decode errors.
* **Validation** (`PlcDriverConfigValidator`): endpoint scheme and IP address for UDP, MQTT topic filter syntax, `Uadp` for UDP, id ranges, `MetaDataSource` / `FieldEncoding` values, known field types (and a type for every field with RawData), unique `DataSetFields`, points whose address is not in `DataSetFields`, `DataSetWriterId` for publisher metadata, password without user name, parseable broker trust list, `MessageTimeoutMs` 1000..3600000, the Production rule above; warnings for settings the transport ignores (`WriterGroupId` with JSON, TLS settings with `mqtt://`, topics with UDP) and for a user name sent over `mqtt://`.
* **Verified** (hermetic, default suite): `OpcUaPubSubPlcDriverTests` decodes NetworkMessages encoded by the library's publisher side: JSON (array and single message; Variant, RawData and DataValue fields) and UADP, with configured and publisher metadata, the three filters, a major version mismatch, a secured UADP message refused, malformed messages, mapping with scaling, sequence gaps, the `plc_memory` block, the message timeout, UADP datagrams through the UDP transport on a loopback unicast port, and a multicast socket dropping unicast datagrams sent to its port. `OpcUaPubSubMqttIntegrationTests` runs the library's MQTT publisher (JSON and UADP, configured and retained publisher metadata) through MQTTnet's in-process broker on a loopback port, with the driver created by `PlcDriverFactory` and run by `PlcDriverHost`, and checks the published `AdsPlcMemoryBlock` and its station snapshot; also broker authentication (a wrong password keeps the driver reconnecting with the broker's reason) and `mqtts://` with a self-signed broker certificate refused until it is in `TrustedBrokerCertificatesPem`.
* **Not verified**: UDP multicast (the gated test `UdpMulticast_ReceivesTheStackPublishersDatagrams`, `HEIMDALL_TEST_OPCUA_PUBSUB_MULTICAST=1` or an interface name, uses the library's UDP publisher; it could not pass on the development host, whose firewall drops even plain looped-back multicast), IPv6 multicast, real vendor publishers (Siemens, Beckhoff TF6105, B&R, open62541) and their PublisherId / content mask choices, UADP chunked messages and promoted fields, MQTT 5 brokers' specific behaviour, client certificates against a real broker, and the Windows single-file build.
* **Not implemented**: message security (Sign / SignAndEncrypt with group keys from an SKS); secured messages are refused instead. Writing (publishing) PubSub messages, UADP discovery requests (the driver does not ask for metadata; it waits for the publisher to send it), several DataSets per driver (configure one driver per DataSetWriter), Azure / AMQP transports, and the PubSub configuration model (`PubSubConfiguration` files or the information model).

### 1.4 Agent-Backend Transport: MQTT 5

There is no gRPC in Heimdall. Agents and the fleet simulator publish protobuf messages (`src/shared/Heimdall.Contracts/Protos`, messages only) to the MQTTnet broker embedded in the backend (ports 1883 and 8883, see *Authentication*). The backend's `MqttIngestionHostedService` subscribes with wildcards at QoS 1 and hands each message to `MqttIngestionDispatcher`, which feeds `TelemetryIngestionService` (see *Parallel ingestion* below).

**Authentication** (security review r10 C-1): two listeners on the embedded broker.

* **TLS, 8883** (`MQTT_TLS_PORT`): mutual TLS with a device certificate of the Heimdall CA. The device is the one the
  certificate's SAN URI `urn:heimdall:machine:{machineIdentifier}` names (`MqttDeviceCertificate`); the user name may be
  empty or `heimdall_agent:{that id}`, another device's name is refused. The certificate must be registered and not
  revoked, and a certificate an organisation issued only works for that organisation's own client PC
  (`MqttDeviceAuthenticator`). No shared key, no `x-agent-key`: the broker vouches for the connection to ingestion.
* **Plain TCP, 1883**: user name `heimdall_agent:{machineIdentifier}` with the shared agent key as password, plus the
  MQTT 5 user property `x-agent-key` on every publish (needed only with an external broker). Only in
  `MQTT_DEVICE_AUTHENTICATION=CertificateOrSharedKey` (default during the migration), with a warning per connection,
  and refused for a device pinned to its certificate (`backend.mqtt_device_pins`, written at its first certificate
  connection). In `CertificateOnly` the listener binds 127.0.0.1 only, and only the backend's own ingestion client (loopback, per-process secret) connects here.

**Agent side**: the agent creates `<state>/mqtt/device-key.pem` (RSA 2048, restricted file) and `device.csr` on first
start without a certificate and logs the public key's SHA-256. `POST /api/v1/CertificateManagement/mqtt-device` issues
the certificate from the request and queues it as `MqttClientCertificatePem` in a signed `SET_MASTER_POLICY`; a
certificate copied to `<state>/mqtt/device.crt` works too. With a usable certificate (its key, this device, in
validity) the agent connects to the TLS port and checks the broker against the Heimdall CA of `TrustedCaCertificatesPem`
(`MqttBrokerTrust`); without one it uses the shared key if `AuthType` is not `HeimdallCert` / `UserCert`.

**Renewal** (automatic): once the certificate is due (a third of its lifetime before expiry, at most 30 days before,
moved earlier by a fixed per-device share of up to a tenth of that window; `MqttDeviceCertificateRenewalSchedule`) the
agent generates a fresh key in `<state>/mqtt/renewal-key.pem` and publishes its PKCS#10 request (PEM) on
`heimdall/devices/{id}/certificate_renewal`, repeated after 15 minutes doubling to 12 hours until the new certificate
arrives. Only a session that authenticated with that device's certificate may publish there (a shared-key or legacy
session, or another device's topic, is refused and disconnected); the broker handles the request itself and never
forwards it. `MqttDeviceCertificateRenewalService` checks the session's certificate again as at CONNECT (it may have been
revoked or have expired since), requires the device to be pinned, and issues for the same client PC, machine identifier
and organisation, with the replaced certificate's lifetime, for the request's key; the certificate is queued like the
first one (`MqttClientCertificatePem`, signed `SET_MASTER_POLICY`, delivered with the response to the next
`system_info`) and audited (`MqttDeviceCertificateRenewed`). The PUBACK carries the outcome for MQTT 5 clients
(`Success`, `QuotaExceeded`, `NotAuthorized` with the session closed, `PayloadFormatInvalid`). Limits: one request per
device per minute, one issued renewal per device per 12 hours. The replaced certificate is not revoked: it stays valid
until it expires, so a lost delivery or a failed first connection with the new one does not lock the device out. The
agent reconnects with the renewed certificate (paired with the renewal key); only after that connection worked the
renewal key replaces `device-key.pem`. The certificate of the last working connection is kept in `connected.crt`; if the
renewed one is refused, the agent goes on with it and the old key. An expired certificate cannot renew (the TLS
handshake refuses it): the device is enrolled again (`PRODUCTION_AND_STAGING_GUIDE.md` 4.5). Dev builds only:
`HEIMDALL_DEV_MQTT_RENEW_NOW=1` on the agent makes the certificate due at once.

**Agent HTTP calls** (crash telemetry, recipe events): with a usable device certificate the agent signs each call with
the device key instead of sending the shared key (`DeviceRequestSignature`: headers `X-Heimdall-Device-Certificate`,
`-Timestamp`, `-Nonce`, `-Signature`, RSA-PSS SHA-256 over method, path from `/api/` on, timestamp, nonce and the body's
SHA-256). The backend verifies it against the same certificate checks as the broker (`DeviceRequestVerifier`), with a
5-minute clock window and a nonce cache; the device is the certificate's. Without a certificate the agent sends the
shared key as before. Details: `SECURITY_AND_COMPLIANCE.md` section 4 item 5.

**Topic ACL** (embedded broker, `MqttBrokerService` / `MqttTopicAuthorization`): the connection validator binds an agent to the machine identifier of its certificate (TLS listener) or of its user name (`MqttUserNames`; empty, over 200 characters or containing `/`, `+`, `#` is refused). That connection may publish (and leave as last will) only on `heimdall/devices/{its id}/system_info|plc_memory|telemetry|events` (a certificate session also on its own `certificate_renewal`, see *Renewal*) and subscribe only to `heimdall/devices/{its id}/commands` (topic segment = `MqttTopics.SanitizeIdentifier`); wildcards, shared subscriptions and other devices' topics are refused (`NotAuthorized` SUBACK; a refused publish is dropped and the client disconnected, counted and logged). A will on another device's topic is not delivered. The backend's own ingestion client connects as `heimdall_backend` with a per-process random secret (`IMqttBrokerService.InternalClientPassword`, never configured or logged); `heimdall_backend` with the agent key is refused, so no agent-key holder can read every device's `commands`. Agents older than the ACL connect as plain `heimdall_agent` and are refused (`NotAuthorized`, logged with the upgrade hint) unless `MQTT_REQUIRE_AGENT_IDENTITY=false` (`Mqtt:RequireAgentIdentity`), a compatibility switch for the upgrade window: such unbound connections may publish and subscribe on any single device's topics (still no wildcards), so the cross-device isolation does not hold for them. The fleet simulator opens one connection per simulated device (`MqttFleetTransport` in `simulators/fleet/mqtt_transport.py`, reusing the lifecycle connection that carries the device's will).

**External broker** (`MQTT_EMBEDDED_BROKER=false`): the ACL above is the embedded broker's; configure the same on the external broker. Mosquitto example (`mosquitto.conf`: `allow_anonymous false`, `password_file`, `acl_file`; one password entry per agent user name or a plugin that checks the agent key):

```text
# backend ingestion account (MQTT_BACKEND_USERNAME / MQTT_BACKEND_PASSWORD)
user heimdall_backend
topic read heimdall/devices/+/system_info
topic read heimdall/devices/+/plc_memory
topic read heimdall/devices/+/telemetry
topic read heimdall/devices/+/events
topic write heimdall/devices/+/commands

# one block per agent: Mosquitto's %u pattern substitutes the whole user name
# (heimdall_agent:{machineIdentifier}), not the identifier alone
user heimdall_agent:HW-IPC-01
topic write heimdall/devices/HW-IPC-01/system_info
topic write heimdall/devices/HW-IPC-01/plc_memory
topic write heimdall/devices/HW-IPC-01/telemetry
topic write heimdall/devices/HW-IPC-01/events
topic read heimdall/devices/HW-IPC-01/commands
```

EMQX / HiveMQ: an authorization rule per client that allows publish on `heimdall/devices/${id}/(system_info|plc_memory|telemetry|events)` and subscribe on `heimdall/devices/${id}/commands`, where `${id}` is the user name without the `heimdall_agent:` prefix, and a separate backend account with read on the four report wildcards and write on `heimdall/devices/+/commands`.

**Topics** (`src/shared/Heimdall.Contracts/Mqtt/MqttTopics.cs`):

| Topic | Direction | Payload |
| :--- | :--- | :--- |
| `heimdall/devices/{machine_identifier}/system_info` | agent to backend | `SystemInfoRequest` (hardware, OS, metrics) |
| `heimdall/devices/{id}/plc_memory` | agent to backend | `AdsPlcMemoryBlock` (or `AdsPlcMemoryBatch`, told apart by content: a payload with blocks, a timestamp or a host name in fields 2-4 is a batch, whose blocks are ingested one by one) |
| `heimdall/devices/{id}/telemetry` | agent to backend | `TelemetryBatchRequest`: `payload_bytes` is a protobuf `TelemetryDataBatch` or a JSON array of `TelemetryDataPoint`, optionally gzip / deflate / zlib / brotli (`TelemetryBatchDecoder`, 16 MiB decompressed cap; zstd is rejected). Numeric points of good or uncertain quality are routed to a station of the reporting controller (a station identifier, floor-plan handle or name as a segment of the symbol path, otherwise the controller's only station; `TelemetryDataPointRouter`) as metric `dp.<symbol path>` (lower case, at most 64 characters), at most 200 metrics per batch, and reach the station consumers: alert rules, minute history, Lua TelemetryChange. Undecodable payloads are quarantined |
| `heimdall/devices/{id}/events` | agent to backend | `AgentEventMessage` |
| `heimdall/devices/{id}/commands` | backend to agent | `SystemInfoResponse` with queued commands (QoS 1) |
| `heimdall/devices/{id}/recipes/request` | agent to backend | reserved (`RecipeSyncRequest` in `system_info.proto`); nothing publishes it and the backend does not subscribe. Agents load telemetry recipes from local files (`RecipeWatcherService`) |

**Commands**: when a `system_info` report arrives and commands are queued for the device, the backend publishes them to the device's `commands` topic, and marks them delivered only when that publish succeeded (otherwise they stay queued for the next report). The agent's `CommandAuthenticator` verifies the RSA-SHA256 envelope signature (type, target machine identifier, payload, issue/expiry time, nonce; `CommandEnvelope`) against its `ServerPublicKey`, rejects commands addressed to another machine, expired ones and replays (nonce ledger `state/command-nonces.json`), and applies the command, or rejects it. Expired commands are not delivered by the backend. Details and the compatibility window for payload-only signatures: `SECURITY_AND_COMPLIANCE.md` section 4. The outcome is only logged locally; no `AgentEventMessage` is sent for it.

**Device identity** (`ControllerRepository.UpsertReportedDeviceAsync`): a `system_info` report updates the client PC with the reported machine identifier. Only when no PC has it, a PC with the reported MAC address that has no machine identifier yet (registered by an operator) is adopted (a registration by an organisation user is only a claim: the first report adopts that PC without an organisation, and a system administrator confirms the claim; `system_metadata.OrganizationClaim`); a MAC address held by a PC with another machine identifier is a conflict: the report is refused (`Success = false`, logged) and no PC changes. There is no host name fallback. A device may change its own MAC address unless another PC holds the new one. Queued commands are attached only when their `TargetMachineIdentifier` is the reporting device's (every queued command records its target), so a spoofed MAC address or host name can neither rewrite another organisation's PC nor drain its commands.

**Payload identity** (`MqttIngestionHostedService.BindPayloadIdentity`): the machine identifier a `system_info`, `plc_memory` batch, `telemetry` or `events` payload names must be the device of its topic (compared in topic form), which the broker ACL binds to the publishing connection; an empty one takes the topic's. A mismatch is not ingested: it is logged and quarantined in `malformed_telemetry_quarantine` (channel `MQTT_{channel}`, the claimed identifier in the reason). **Unknown devices** (a report or PLC block from a machine identifier no client PC has) still create a client PC without an organisation, but at most `Ingestion:AutoRegistration:MaxPerMinute` (default 30) per minute and only while fewer than `Ingestion:AutoRegistration:MaxUnassigned` (default 500) organisation-less PCs exist (`UnassignedClientPcGate`); beyond that the report is refused (logged at most once a minute) until an administrator assigns or deletes PCs, or the limits are raised.

**Lifecycle and last will**: the agent sends `AgentEventMessage` with source `AgentLifecycle` on the `events` topic: `started` (with a classification of the previous run: clean stop, service stop, crash, killed, power loss / OS crash), `stopping`, `recovered` (damaged files or records the running agent set aside or restored, sent within seconds instead of with the next start), and `connection_lost`, which is registered as the MQTT last will and published by the broker when the agent disappears. `AgentLifecycleIngestor` stores them in `agent_events` and `client_pcs.system_metadata.AgentLifecycle`; the field contract is the comment above `AgentEventMessage` in `system_info.proto`. Stations whose controllers' agents sent their last will are shown OFFLINE. Each applied report is also pushed over SignalR as `AgentLifecycleChanged` (`AgentLifecycleBroadcastDto`: client PC, phase, folded state, previous-run classification, stop reason and initiator) to the client PC's organisation group and platform administrators, followed by the existing `InventoryUpdated`. The fleet simulator emits the same reports per simulated IPC (`simulators/fleet/agent_lifecycle.py`, one MQTT connection with last will per IPC, which also carries that IPC's reports).

**Supervised restart**: when the working set stays above `MaxMemoryMb` for 3 consecutive supervisor checks, each after a full GC, `DaemonSupervisorService` records a stop intent (`service_restart`, initiator `supervisor`, planned) and stops the host; the process exits with code 75 so systemd (`Restart=always`) or the Windows recovery actions (`install-service.ps1` sets `sc failureflag 1`) start it again. The goodbye report and the next start's classification carry that reason.

**Parallel ingestion** (`Services/Mqtt/MqttIngestionDispatcher.cs`): the MQTT receive handler only copies the message, stamps the receive time and queues it; it never waits for the database. Each device (machine identifier in the topic) has its own FIFO lane, so one controller's messages are processed in order (heartbeat before PLC block, change gate per symbol), while up to `Mqtt:IngestionParallelism` devices are processed at once (default `0` = core count clamped to 2..8; `1` = the old strictly sequential behaviour). A worker takes at most 16 messages from a lane before moving it to the back of the ready queue, so a chatty controller cannot starve the others.

* **Coalescing** (`Mqtt:CoalescePlcMemory`, default on): a queued `AdsPlcMemoryBlock` is replaced in place by a newer block of the same symbol (`PlcMemoryChangeGate.Key`), so under load the backend skips intermediate samples instead of falling further behind. Batches (`AdsPlcMemoryBatch`), system info and events are never coalesced.
* **Bound** (`Mqtt:IngestionLaneCapacity`, default 256 per device): on overflow the oldest queued PLC block is dropped. System info and agent events may overrun the capacity, but at most up to twice it per device, and only while all lanes together hold less than `Mqtt:IngestionMaxPendingBytes` (default 256 MiB) of payload; beyond either bound the incoming message is dropped and counted (`overflowed`).
* **Packet size** (`MQTT_MAX_PACKET_SIZE` / `Mqtt:MaxPacketSizeBytes`, default 4 MiB, fixed header included): the embedded broker's TCP endpoint (`PacketSizeLimitedTcpServerAdapter`) follows the MQTT framing on the read side and closes a connection as soon as a packet announces more, before the packet is buffered (MQTTnet 5.2 has no limit of its own and buffers up to 256 MiB); counted and logged. The backend's own client is raised to the protocol maximum after it authenticated (plugin packages travel as commands).
* **Quarantine**: `malformed_telemetry_quarantine` stores at most 64 KiB of a payload (Base64 of the first 48 KiB, with a truncation note in the reason) and keeps records `Telemetry:QuarantineRetentionDays` (default 14), deleted by the hourly retention sweep of `TelemetryHistoryRecorder`.
* **Receive-time freshness**: `ProcessPlcMemoryAsync` gets the MQTT receive time, which the change gate and `StationFreshnessTracker` use, so a backlog no longer makes old data look fresh.
* **Shared state**: the station snapshot read-merge-write is serialised per station (striped in-process locks), since two controllers bound to one station can now be ingested at the same time. Across several backend instances the snapshot is still last-writer-wins.
* **Delivery**: QoS 1 messages are acknowledged when queued. On shutdown the workers get 5 s to drain; whatever is still queued then is lost (the agents resend system info and PLC blocks on their next cycle).
* **Monitoring**: `GET /api/v1/admin/mqtt-ingestion` (system administrators) returns received / processed / failed / coalesced / dropped / overflowed counts, pending messages and bytes, device lanes and the last and maximum queue delay. The backend logs a warning at most once a minute while the queue delay exceeds 5 s.

**Backend processing** of PLC memory blocks: `PlcMemoryChangeGate` drops unchanged blocks (keep-alive every 10 s; arrival is still recorded for freshness), `StationTelemetryExtractor` builds the station snapshot, which is cached and pushed over SignalR (`StationTelemetryReceived`, `StationOscillationReceived`).

```mermaid
sequenceDiagram
    autonumber
    actor Agent as Edge Agent Daemon
    participant Broker as Embedded MQTT Broker (port 1883)
    participant Ingest as MqttIngestionHostedService / TelemetryIngestionService
    participant DB as PostgreSQL

    Agent->>Broker: CONNECT (heimdall_agent:{id} / agent key, bound to {id}), last will on events topic
    Agent->>Broker: PUBLISH heimdall/devices/{id}/events (AgentLifecycle "started", from the durable outbox)
    loop Worker cycle every 10 s +/- 1 s (report when a trigger fires, heartbeat at least every 60 s)
        Agent->>Broker: PUBLISH heimdall/devices/{id}/system_info (SystemInfoRequest, QoS 1)
        Broker->>+Ingest: Deliver message
        Ingest->>DB: Upsert client PC and metadata, fetch queued commands (marked processed)
        Ingest-->>-Broker: PUBLISH heimdall/devices/{id}/commands (SystemInfoResponse, if any)
        Broker->>Agent: Deliver commands (commands topic subscription)

        opt Commands received
            Agent->>Agent: CommandAuthenticator verifies the envelope signature (ServerPublicKey), target, expiry, nonce
            Agent->>Agent: Apply the command (e.g. signed config update) or reject it, result logged
        end
    end
```

---

## 8. Cryptographically Signed Plugins, Sandboxing & Extension API

### 8.1 Plugin signatures: user signature and Heimdall countersignature

Plugins are double-signed; the whole model, the envelope format and the backend checks are in
`SECURITY_AND_COMPLIANCE.md` section 11:

* **Engineer**: signs the SHA-256 of the package (`package.json`, manifest and files) with their user certificate
  (`scripts/sign-plugin.sh`, `Sign-HeimdallPlugin.ps1`) and registers it with `POST /api/v1/plugin/signed`
  (`PluginManagement`). The backend checks the signature, the chain to a trusted CA, revocation and that the
  certificate maps to the caller, then countersigns with its server certificate (`urn:heimdall:machine:heimdall-server`,
  issued by the Heimdall CA). The `INSTALL_PLUGIN` command that carries the bundle is signed with the command key like
  every command (section 1.4).
* **Agent** (`PluginManager.VerifyDoubleSignature`): verifies both signatures and both certificate chains against
  `TrustedCaCertificatesPem`, requires the countersigner's server identity and an issuer the trust bundle marks as the
  Heimdall CA (the `Heimdall-Trust-Source: heimdall-self-signed` / `heimdall-subordinate` line the backend's bundle
  writes before each certificate), checks that the files equal the signed package and takes the manifest and files
  from the signed package. A bundle without the marks (written by hand or before the marks existed) makes the agent
  refuse new plugins with a reason that says to push the trust bundle; plugins installed earlier keep loading on the
  check they passed, with a warning, until the marked bundle arrives. Stored bundles are verified again at every start.
* **Legacy signature**: the backend also signs the payload hash with its command key; the agent counts that single
  signature (checked against `ServerPublicKey`, or `HEIMDALL_MASTER_PUBLIC_KEY` when that is empty) only in plugin
  dev mode (8.2).

### 8.2 Plugin dev mode exists only in dev builds

Release builds have no plugin dev mode: they install, load and run only double-signed plugins in every environment,
and log at start that `AllowUnsignedPlugins` is ignored when it is set. In dev builds (`HEIMDALL_DEV`, `PluginDevMode`)
dev mode applies when `Environment` in `agent.json` is `Development` or `Test`, or with the local
`AllowUnsignedPlugins` switch in any environment but `Production` (a remote configuration update cannot turn the
switch on). In dev mode unsigned, single-signed or legacy-signed bundles are installed and run as sandboxed (and
reported so); everything else about them (capabilities, confinement, supervision) is unchanged.

### 8.3 Secret Scrubbing & Path Traversal Protections

* **Secret Scrubbing**: Sensitive environment variables (`HEIMDALL_AGENT_KEY`, `HEIMDALL_MASTER_PRIVATE_KEY`, `HEIMDALL_ENCRYPTION_KEY`, `HEIMDALL_LOCAL_API_KEY`, `HEIMDALL_EXTENSION_KEY`, `HEIMDALL_TERMINAL_TOKEN`) are stripped before spawning child plugin processes; the extension key is handed over only to plugins that declare `localapi`.
* **Path Containment**: plugin ids are lower-case slugs (`PluginIds`), and every per-plugin directory (stored versions, sandbox, data) must be a direct child of its root (`PluginDirectories.ChildOf`); the sandbox is rebuilt from the signed files for every start and execution without following links, and is read-only for the plugin (`AGENT_PLUGINS.md` section 3).
* **Process Supervision**: Command plugins run with strict execution timeouts controlled via `CancellationTokenSource`; service plugins run under the plugin host's supervisor (8.5).

### 8.5 Plugin lifecycle, capabilities and built-in plugins

Manifest schema 2 (optional fields, schema-1 manifests keep working) adds the plugin kind (`Command` one-shot or
`Service` long-running), declared capabilities (`network`, `fs.read:<path>`, `plc.read`, `plc.write`,
`localapi`, `display`, `process`, `secret:<name>`) checked against `AllowedPluginCapabilities`, agent version /
OS / dependency compatibility, a configuration schema (values in `agent.json` `Plugins.<id>`) and supervision
options. Installed bundles persist in `<state>/plugins` (current + previous version, re-verified at start);
upgrades keep the previous version, downgrades are refused, `rollback` swaps back. `PluginHost` runs service
plugins with restart back-off, hang detection and a crash-loop limit; the signed `PLUGIN_CONTROL` command and
the local API (`/api/plugins/*`) start, stop, restart, roll back, configure and invoke actions; every plugin's
status is reported as inventory component `plugin:<id>`. The first built-in plugin is the kiosk browser
(`heimdall.kiosk-browser`: headless / kiosk / app Chromium supervised over DevTools, tray hand-off for visible
windows on Windows services). Design and details: [`AGENT_PLUGINS.md`](AGENT_PLUGINS.md).

### 8.4 Local Extension REST API (`/api/v1/extensions/*`)

For local applications (e.g., Python vision algorithms, barcode scanners, proprietary C++ test benches), the daemon exposes an authenticated HTTP REST interface:

* `GET /api/v1/agent/status`: Status check and health reporting.
* `POST /api/v1/extensions/components`: Register custom hardware sensors or sub-devices.
* `POST /api/v1/extensions/telemetry`: Push custom time-series measurements.
* `POST /api/v1/extensions/events`: Stream custom alarms and operational events.
* `POST /api/v1/agent/sync`: Trigger immediate synchronization to the backend.
* Guarded by `ExtensionAuthFilter` (constant-time comparison): every caller presents the key, loopback ones too (401 otherwise). There always is one: `ExtensionApiKey` in `agent.json`, `HEIMDALL_EXTENSION_KEY`, or the key the agent generates on its first start in `<state>/extension-api.key`. `GET /api/v1/agent/status` is open.
* Telemetry and events are queued in bounded queues (10,000 points / 1,000 events, 4 MiB each, oldest dropped first) and forwarded by `ExtensionForwarder` while the broker connection is up: points on the device's `telemetry` topic (`canonical_key` `Extension:<source>:<key>`), events on its `events` topic with source `Extension.<source>`. Requests and answers: `docs/api/API_REFERENCE.md` section 6.1.

### 8.5 Component Tree Integration & Inventory Attachment

Custom components registered via the Extension API are merged into the machine hierarchy:

* `ExtensionComponentContributor` packages active sensors into the agent's telemetry payload.
* `TelemetryIngestionService` links the sensor to its parent equipment using `BaseInventoryItem.ParentId`.
* The station component views (`StationPhysicalView.vue`) display custom sensors with `[Signed]` and `[Dev Sandbox]` trust badges, allowing operators to inspect dynamic JSON state directly from the CAD map or machinery views.

---

## 9. Beckhoff TwinCAT ADS Simulation Server (Port 48898)

The agent daemon includes a high-performance in-memory Beckhoff TwinCAT ADS simulation server (`AdsSimulationServer.cs`) listening on standard ADS TCP port **48898**:

* **AMS Net ID**: `5.80.201.44.1.1:851` (TwinCAT 3 PLC Runtime 1).
* **AMS/TCP Protocol Framing**:
  * Decodes 6-byte AMS/TCP headers and 32-byte AMS packet headers.
  * `0x0001` (`ADSCMD_READ_DEVICE_INFO`): Returns TwinCAT 3.1 PLC Runtime, Build 4026.11.
  * `0x0004` (`ADSCMD_READ_STATE`): Returns current PLC state (`ADSSTATE_RUN = 5` or `ADSSTATE_STOP = 6`).
  * `0x0005` (`ADSCMD_WRITE_CONTROL`): Allows remote or local switching between RUN, STOP, and RESET states.
  * `0x0002` (`ADSCMD_READ`) / `0x0009` (`ADSCMD_READ_WRITE`): Serves live simulated PLC variables:
    * `MAIN.CycleCounter` (incrementing 32-bit counter)
    * `MAIN.TemperatureDegC` (sine-wave oscillation: 62.0 °C ± 8.5 °C)
    * `MAIN.PressureBar` (harmonic oscillation: 6.0 bar ± 0.35 bar)
    * `MAIN.MachineRunning` (Boolean: true)
    * `MAIN.PartsProduced` (DINT part accumulation)
    * `MAIN.DriveSpeedRpm` & `MAIN.LineCurrentAmps`
* **Zero-Allocation Struct Unmarshalling**: Compatible with `StructTelemetryBinder.cs` for direct memory-mapped buffer translation.

---

## 10. OPC UA Simulation Listener (Port 4840, dev features)

`MinimalOpcServer` listens on port 4840 with dev features and answers only the binary `HEL` with an `ACK`; it is a port placeholder, not an OPC UA server, and no agent component reads values from it. The former `MinimalOpcClient`, which performed `HEL`/`ACK` and then filled four `ns=2;s=Line01.*` nodes with simulated values whether or not a server answered, was removed in November 2026: OPC UA values now come only from configured `OpcUaPlcDriver` connections (section 7.3). For a local OPC UA server use the OPC PLC simulation container (section 7.3, *Verified*).

---

## 11. Reporting Trigger Engine & Selective Slice Filtering

To eliminate redundant bandwidth usage across industrial OT networks, the worker evaluates `TelemetryTriggerEngine.cs` every 10 s (± 10 %) and sends a report only when a trigger fires:

* **`HeartbeatTrigger`**: a liveness report every 60 s. The interval is fixed in code; `HeartbeatIntervalSeconds` in `agent.json` sets how often the supervisor runs its checks, not this interval. The first report after a start is a full snapshot, later ones carry `HeartbeatOnly` slices.
* **`ThresholdTrigger`**: reports once when a value enters a worse band, not on every 10 s cycle while it stays there (the heartbeat keeps reporting the values); a band is left only 1 GB (1 °C) past its threshold, so a value hovering at a threshold does not fire again and again:
  * OS Drive free space $\le 15$ GB: Triggers `P1_HighOperational`.
  * OS Drive free space $\le 5$ GB: Escalates to `P0_CriticalAlarm`.
  * PLC temperature `MAIN.TemperatureDegC` $\ge 75.0$ °C: Escalates to `P0_CriticalAlarm`. **Dev simulation only**: the value comes from the simulated ADS server (section 9) of a dev build with dev features on. A release agent has no simulation, and the PLC drivers (section 7) do not feed the trigger engine, so a real PLC's temperature never fires this trigger.
* **`StateChangeTrigger`**: a TwinCAT ADS state change (e.g. `RUN (5)` &rarr; `STOP (6)` or `ERROR (11)`; `P0_CriticalAlarm` for STOP and ERROR, else `P1_HighOperational`). **Dev simulation only**, like the temperature: a release build evaluates a constant RUN state. The state of a real ADS driver appears in its driver health (`plcDrivers` in `GET /api/status`, and the `IndustrialOT` component of the next report) without an immediate report. No trigger watches network interfaces or the machine identity.
* **`OnDemandTrigger`**: `POST /api/trigger-report` on the local API (with the local API key; the agent's web dashboard and the tray's *Trigger Immediate Telemetry Report*) wakes the worker at once, and the report that follows is a full snapshot. Outside the trigger engine, the extension API's `POST /api/v1/agent/sync` and the backend's `TRIGGER_DIAGNOSTIC_SNAPSHOT` command (queued when a user captures a diagnostic snapshot of the client PC) send a full report immediately.
* **Priorities and reasons** (`P0` to `P3`) go into the log, `GET /api/status` (`triggers.lastReason`) and the report's `IndustrialOT` component when it has one (`LastTriggerReason`, `TriggerPriority`); the backend stores them with the component but does not act on them.
* **Selective Data Slice Filtering**:
  * When only a metric or PLC variable changes, unchanged static hardware (`HardwareInfo`) and installed software (`SoftwareInfo`) slices are omitted, achieving up to 90% bandwidth reduction. An omitted slice is null in `SystemInfoData`, so its contributors (hardware, software, drivers) send nothing, and the report does not declare those families complete (`SystemInfoRequest.coverage`): the backend keeps the stored components and OS block. Each contributor names its family and says whether it is complete this cycle (`IComponentContributor.Family` / `IsComplete`); an empty driver or physical drive list (a failed probe) is not complete, a failed contributor and a component `TelemetrySanityFilter.EnforceSize` left out make their family incomplete. Contract: `docs/api/API_REFERENCE.md` section 2.

---

## 12. Windows Taskbar Tray Icon & Modernized Agent Web-View

* **Taskbar Tray Runner (`HeimdallTrayRunner.ps1`)**:
  * Lives in the Windows system tray notification area with a Heimdall shield icon.
  * Tooltip from the agent's own status (`GET /api/status`, read at start and every 15 s): MQTT connected or offline,
    `PLC n/m connected` when PLC drivers are configured, and the ADS simulation state on dev builds that run it;
    "Agent not reachable" when the agent does not answer. The balloon at logon says the same, or that the agent does
    not answer.
  * Context Menu:
    * *Open Agent Web Dashboard* (launches `http://127.0.0.1:5998`)
    * *Trigger Immediate Telemetry Report* (asks the agent for a report at once, with balloon confirmation)
    * *Toggle TwinCAT ADS State* (RUN / STOP of the simulated ADS server): shown only while `/api/status` reports the
      simulation, i.e. on dev builds with dev features on; release builds have neither the simulation nor
      `POST /api/ads/toggle`.
    * *View Agent Status Summary* (host, build flavour, MQTT broker, PLC drivers, ADS simulation if any, reports
      triggered since start)
    * *Open Station Terminal* / *Reload Station Terminal* (the kiosk browser plugin, `docs/architecture/AGENT_PLUGINS.md`
      section 6)
    * The trigger, the ADS toggle and the reload send the local API key (`HEIMDALL_LOCAL_API_KEY`, else
      `%ProgramData%\Heimdall\state\local-api.key`, readable by elevated administrators only; section 1.3), and only
      while every listener on the agent's port is the `HeimdallAgent` service (`Test-AgentListener`, the same check as
      for the kiosk launch spec). Otherwise the key is not sent and the balloon says why: an agent started in a
      console, or another process on the port, never receives it.
    * There is no item to restart the agent: restart the `HeimdallAgent` service as an administrator (Services
      console or `Restart-Service HeimdallAgent`).
* **Modernized Web Dashboard (`http://localhost:5998`)**:
  * Industrial dark-theme interface matching Heimdall design language.
  * Live status cards: Host Environment, TwinCAT ADS Simulation, PLC Drivers (state, points, errors per configured driver), and Trigger Engine.
  * Diagnostic and control APIs: `GET /api/status`, `POST /api/trigger-report`, `POST /api/ads/toggle`, and `GET/POST /api/config`; the control and write calls send the local API key typed into the Connection Settings card (section 1.3).
