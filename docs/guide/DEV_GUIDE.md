# Heimdall Developer & Operations Guide

This guide provides practical instructions for setting up, developing, testing, and deploying Heimdall.

---

## 1. Monorepo Structure

```text
heimdall/
├── src/
│   ├── agent/                        # Industrial Edge Agent daemon
│   │   └── Heimdall.Agent.Daemon/    # Worker service (MQTT 5 client, lifecycle reports, spool, signed commands, plugins)
│   ├── backend/                      # Backend API and services
│   │   ├── Heimdall.Backend.Api/     # REST controllers, embedded MQTT broker & ingestion, SignalR hub,
│   │   │                             # PKI (Services/Pki/), bounded file logging (Logging/)
│   │   └── Heimdall.Infrastructure/  # Repositories and domain services (delegation, templates, machine tickets)
│   ├── frontend/
│   │   └── web/                      # Nuxt 4 web dashboard & Nitro BFF (server/api/**), Better-Auth
│   └── shared/                       # Shared libraries
│       ├── Heimdall.Contracts/       # Protobuf messages, MQTT topics, DTOs, PLC type sanitizer (No DB dependency)
│       ├── Heimdall.Shared/          # Domain entities, AppDbContext, EF Core migrations
│       └── lua/                      # Lua scripting engine, sandbox guard & UI extension models
├── fixtures/                # Canonical enterprise plant dataset (JSON)
├── seed_data/               # Enterprise seed pipeline and the "Nordvik NV1" demo dataset (demo/)
├── simulators/
│   └── fleet/               # Edge fleet simulator (MQTT 5), mock CMI runner & simulated PC Docker containers
├── infra/
│   ├── database/            # PostgreSQL 18, Redis 7.4, pgAdmin, TLS entrypoint and init scripts
│   └── windows/             # Windows 10 LTSC VM container for agent tests, tray & terminal overlay scripts
├── tools/                   # dev_manager.py, devproc.py (service process sessions), logpipe.py (rotating
│                            # .logs/), tui.py, generate_sequence_diagrams.py, test_staging.py, ...
├── tests/
│   ├── backend/             # xUnit backend and agent tests (~1,050 tests)
│   ├── frontend/unit/       # Vitest unit test suites (~1,450 tests)
│   ├── integration/         # Live Windows endpoint integration test
│   ├── e2e/                 # Playwright browser end-to-end tests
│   └── test_*.py            # Dev tooling tests (devproc, logpipe, TUI actions)
├── docker-compose.yml       # Full stack local development compose file
└── justfile                 # Modern command runner for dev, staging, testing, and production
```

---

## 2. Environment Prerequisites

Ensure the following tools are installed on your workstation:

* **.NET SDK** (version `10.0+`)
* **Bun** (version `1.2+`)
* **Python 3** (version `3.12+`) with `protobuf`
* **just** command runner and **OpenSSL**
* **Docker** and **Docker Compose** (v2 plugin)

---

## 3. Local Development Setup

### 3.1 Starting Infrastructure Services

The development PostgreSQL and Redis containers are defined in `infra/database/docker-compose.yml`. On first run, create the secrets and TLS certificate (see the README Quickstart), then start them:

```bash
just db-up
```

`just db-up` starts both containers and waits until ports `5432` and `6379` accept connections. Alternatively, `just dev-setup` checks prerequisites, starts the containers, applies migrations, and seeds the enterprise dataset in one step.

### 3.2 Applying Database Migrations

Migrations are stored in `src/shared/Heimdall.Shared/Migrations`:

```bash
DOTNET_ROLL_FORWARD=Major dotnet ef database update \
  --project src/shared/Heimdall.Shared \
  --startup-project src/backend/Heimdall.Backend.Api
```

The migrations start from one baseline, `20261122203353_InitialSchema` (the 52 earlier migrations squashed on
2026-11-22). Objects the EF model cannot express (the `pg_trgm` search indexes, the ticket-number, template-tenant
and append-only audit triggers, and a few legacy column defaults) are created by hand-written SQL at the end of the
baseline; their SQL lives in `src/shared/Heimdall.Shared/Data/DatabaseObjects/`.

A database created before the squash has the old chain in its history (last row
`20261118194559_AuditLogImmutability`). `dotnet ef database update` would try to run the baseline on it and fail
with "relation already exists", so baseline it once first; the script changes only the history table and refuses
unless that is the last applied migration:

```bash
psql -v ON_ERROR_STOP=1 "postgresql://ef_admin:migrate@127.0.0.1:5432/heimdall_dev_db" \
  -f infra/database/baseline-existing-database.sql
```

A database on an older migration is first brought to `20261118194559_AuditLogImmutability` with a pre-squash
checkout (commit `75f8fb42`: `dotnet ef database update`), then baselined. Alternatively, rebuild the dev database
from scratch with `just db-rebuild` (below; this deletes its data).

#### Rebuilding the dev database from scratch (`just db-rebuild`)

```bash
just stop backend && just stop frontend   # required: the command refuses while either runs
just db-rebuild                           # schema only (DATASET none)
just db-rebuild enterprise                # + the enterprise dataset (just db-seed)
just db-rebuild demo                      # + the Nordvik NV1 demo dataset (just demo-seed)
SKIP_BACKUP=1 just db-rebuild demo        # without the backup
```

`tools/db_rebuild.py`, dev database only: it refuses unless the database is `heimdall_dev_db` (`POSTGRES_DB`, if set)
and the backend and frontend dev services are stopped (their PID files under `/tmp/heimdall_dev_pids`, as `just stop`
uses them; a service started by hand outside `just` is not detected). Then it

1. writes a `pg_dump -Fc` backup to `.backups/heimdall_dev_db-<timestamp>.dump` (git-ignored; the command prints the
   `pg_restore` line) unless `SKIP_BACKUP=1`;
2. drops `heimdall_dev_db` (`WITH (FORCE)`: open connections, e.g. pgAdmin, are closed) and creates it again;
3. runs `infra/database/init/01-init-roles.sh` (roles, `backend` / `auth` schemas, grants), then the EF Core migrations
   (`DOTNET_ROLL_FORWARD=Major dotnet ef database update ...`, as above) and the Drizzle auth migrations, with the same
   code as `just dev-setup` (`run_migrations` in `tools/dev_setup.py`);
4. seeds the dataset through `just db-seed` or `just demo-seed`.

The demo dataset's templates extend the backend's built-in generic templates by code (`extends_code` in
`seed_data/demo/templates.json`), and the backend inserts its built-ins only on its first `GET /api/v1/templates`.
After `just db-rebuild demo` the links are therefore still empty; once the backend runs, finish with the command it prints:

```bash
just start backend
curl -fsS http://127.0.0.1:5099/api/v1/templates >/dev/null && just demo-seed && just demo-runtime
```

(`demo-seed` is idempotent; the second run links the templates, `demo-runtime` registers the demo Lua scripts and
replays the demo telemetry.) Then start the frontend and the simulator (`just start frontend`, `just sim-reset demo` or
`just sim-demo`). On a `none` rebuild the frontend's dev plugin `ensureAdminUser` creates the sign-in account `admin`
(`admin@heimdall.dev`) when the frontend starts.

`HEIMDALL_PG_CONTAINER`, `HEIMDALL_PG_HOST`, `HEIMDALL_PG_PORT` and `HEIMDALL_PID_DIR` (defaults `postgres_heimdall`,
`127.0.0.1`, `5432`, `/tmp/heimdall_dev_pids`) point the command at another postgres container, e.g. a throwaway
`postgres:18` with `infra/database/init` mounted at `/docker-entrypoint-initdb.d`, to test it; `just db-seed` and
`just demo-seed` honour `HEIMDALL_PG_CONTAINER` as well. The database name is always `heimdall_dev_db`.

To create a new migration after modifying domain models:

```bash
dotnet ef migrations add <MigrationName> \
  --project src/shared/Heimdall.Shared \
  --startup-project src/backend/Heimdall.Backend.Api \
  --output-dir Migrations
```

### 3.3 Running the Backend API

```bash
just start backend      # background: dotnet watch, rebuilds and restarts the backend on every saved C# file
just restart backend    # stop + start
just stop backend       # stops the watcher, the app and their build processes
just logs backend       # console output incl. build errors (.logs/backend.log)

# or in the foreground, without file watching
cd src/backend/Heimdall.Backend.Api && dotnet run
```

`just start backend` runs `dotnet watch --no-hot-reload`: every save rebuilds and restarts the app (about
13-18 s until Swagger and the MQTT broker answer again). Hot reload is off on purpose: with SDK 10.0.113 C# edits
crashed the watcher in Roslyn's edit-and-continue, after which nothing restarted. The watcher waits for the old
instance to exit before it starts the new one (`DOTNET_WATCH_PROCESS_CLEANUP_TIMEOUT_MS` in the justfile), and in
Development the backend shuts down within 5 s and waits up to 10 s at startup for 5099/5001/1883 to be released.
A failed build leaves the watcher waiting for the next save.

`just stop <service>` stops exactly what `just start <service>` launched: every process of the session that
`setsid` created for it (PID file in `/tmp/heimdall_dev_pids/`), then whatever still listens on the service's
ports (for the backend 5099, 5001, 1883), one process at a time (`tools/devproc.py`). It no longer matches
command lines, so shells, builds and tests that mention the project are left alone. `just start backend` refuses
to start while another process holds one of the ports and names it.

* **REST API & Swagger UI**: `http://localhost:5099/swagger` (also redirects from `/api-docs` and `/`; the web dev server's `/swagger` and `/api-docs` redirect there too, at the port of `BACKEND_API_URL`, dev builds only: `server/dev/handlers/devPathShims.ts`). Served only when dev features are on (`ASPNETCORE_ENVIRONMENT=Development` or `HEIMDALL_ENABLE_DEV=true`). In Development an unauthenticated request runs as the dev administrator, so "Try it out" works without a token; otherwise paste a Better-Auth session token under **Authorize** (no `Bearer ` prefix).
* **Secondary cleartext HTTP port**: `http://localhost:5001` (same API; there is no gRPC service, agents and simulators report over MQTT)
* **Embedded MQTT Broker**: `localhost:1883` (device topics `heimdall/devices/{machineIdentifier}/system_info|plc_memory|telemetry|events`)
  * Ingestion runs devices in parallel (`Mqtt__IngestionParallelism`, default core count clamped 2..8; set `1` to debug in strict arrival order), keeps only the newest pending PLC block per symbol (`Mqtt__CoalescePlcMemory`) and bounds each device's queue (`Mqtt__IngestionLaneCapacity`, 256). Check whether it keeps up with `GET /api/v1/admin/mqtt-ingestion` (`lastQueueDelayMs` near 0, `dropped` not growing).
* **SignalR WebSocket Hub**: `http://localhost:5099/hubs/maintenance`

### 3.4 Running the Frontend Dashboard

```bash
cd src/frontend/web
bun install
bun run dev
```

Access the application at `http://localhost:3000`.

**Backend calls in dev.** The app calls the backend's `/api/v1/*` on `http://localhost:3000` itself; Nitro passes
them through to `BACKEND_API_URL` (default `http://localhost:5099`) with the browser's cookie and headers unchanged
(`server/api/v1/[...path].ts`, `server/utils/backendPassThrough.ts`), as nginx does in production. The backend sees
`Origin: http://localhost:3000`, an allowed dev origin (`BrowserOrigins.DevOrigins`), so its cross-site request guard
accepts cookie requests and also its anonymous dev administrator. Open the app as `localhost` or `127.0.0.1`: from
another host name (a LAN address) a signed-in session still works (`Sec-Fetch-Site: same-origin`), but requests
without a session are refused instead of running as the dev administrator. The backend treats an unauthenticated
request as the dev administrator in dev builds, so "works locally" says nothing about authorisation: a call that
works without signing in would be 401 in production. Errors come back as the backend's `ApiError` or ProblemDetails
(`app/utils/fetchError.ts`). The BFF's own routes (`/api/auth`, `/api/organizations`, `/api/tickets`, ...) are listed
in `docs/architecture/FRONTEND_AND_PWA.md` 1.2.

`just start frontend` (and `just dev`) additionally exports the dev feature flags from the repository's
`.env.dev`: `HEIMDALL_ENABLE_DEV`, `HEIMDALL_ENABLE_DEBUG`, `HEIMDALL_DEBUG`, `NUXT_PUBLIC_ENABLE_DEV_FEATURES`
and `NUXT_PUBLIC_ENABLE_DEBUG_FEATURES`. These enable the dev conveniences (the BFF's
anonymous "System Administrator" fallback, the demo kiosk tokens and the kiosk terminal's dev auth bypass, the
debug features). It also exports `HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS=127.0.0.1`: the remote-desktop gateway
is off in dev, and with `HEIMDALL_REMOTE_DESKTOP_GATEWAY=true just start frontend` it may then relay to the Windows
container's noVNC port on this machine, which every dev controller is linked to (without the entry it refuses
loopback). Only these keys are loaded. The rest of `.env.dev` is for the backend and docker: its
`DATABASE_URL` is the backend's database role, and its `BETTER_AUTH_SECRET` differs from the frontend's dev
default, so it would invalidate existing sessions and MFA secrets. A variable that is already set wins, so
`HEIMDALL_ENABLE_DEV=false just start frontend` starts without the dev shortcuts. The dev server listens on
`0.0.0.0:3000` and the dev backend on `0.0.0.0:5099`, so on a shared network these shortcuts are reachable by
other hosts. Use the switch above or a firewall there. A plain `bun run dev` does not load `.env.dev`.

**One dev switch in the BFF.** Dev features require a dev build (`__HEIMDALL_DEV__`: `nuxi dev`, Vitest or
`HEIMDALL_DEV_BUILD=true`) and an explicit `HEIMDALL_ENABLE_DEV=true` at run time; a non-production `NODE_ENV` alone
never turns them on. Two helpers apply that rule:

* `featureFlags.enableDevFeatures` (`server/utils/featureFlags.ts`, and in the app the `enableDevFeatures` runtime
  config that `useFeatureFlags()` reads; only unit tests without runtime config still default it to on): gates the dev routes (`/api/ad-mock`; `/api/simulator` uses the
  simulation flag derived from it), the dev boot plugin (`ensureAdminUser`, which creates the bootstrap administrator
  `admin@heimdall.dev` with the password published in this repository), the inventory tree / filter sample fallback,
  the simulated Teams presence and the dev UI aids (sample root CA, QR scanner aids, telemetry template preview).
* `isExplicitDevMode()` (`server/utils/devMode.ts`): the same switch, plus every Vitest run. It gates the stronger
  shortcuts and sample stores: the SSO simulation, the BFF parts store pre-fill, the demo machine fleet of
  `machinesStore`, the AD reconciliation sample directory and the sign-in directory match.

A plain `bun run dev` therefore starts without dev features; `just start frontend` sets the switch from `.env.dev`.

Nuxt DevTools is off by default: it keeps module graphs and inspectors in the Vite main process, which keeps growing over a long session. Start with `HEIMDALL_NUXT_DEVTOOLS=true just start frontend` (or `HEIMDALL_NUXT_DEVTOOLS=true bun run dev`) when you need it; it never runs outside `NODE_ENV=development` (`app/utils/devToolingFlags.ts`).

> [!NOTE]
> On startup, the dev-only Nitro server plugin (`server/dev/plugins/ensureAdminUser.ts`) checks if a platform administrator exists. If not, it automatically seeds `admin@heimdall.dev` (password: `AdminPassword123!`). Sample data comes only from `just db-seed` (enterprise dataset) and `just demo-seed` (Nordvik demo); the former `GET /api/dev/seed-admin` route was removed.

### 3.5 Running the Edge Fleet Simulator

The fleet simulator (`simulators/fleet/fleet_simulator.py`) impersonates the plant's edge IPCs the same way the
real agent talks to the backend: binary protobuf over **MQTT 5** on the backend's embedded broker (`:1883`,
credentials `heimdall_agent` / `HEIMDALL_AGENT_KEY`, user property `x-agent-key`). There is no gRPC ingestion.

| Topic | Message | Effect |
| --- | --- | --- |
| `heimdall/devices/{machineIdentifier}/system_info` | `SystemInfoRequest` | IPC heartbeat: online state, CPU/RAM, disks |
| `heimdall/devices/{machineIdentifier}/plc_memory` | `AdsPlcMemoryBlock` | Station process data: live dynamics + production KPIs (station KPIs, plant-map HUD, `StationOscillationReceived` / `StationTelemetryReceived`, Lua `TelemetryChange`) |
| `heimdall/devices/{machineIdentifier}/events` | `AgentEventMessage` (source `AgentLifecycle`) | Agent lifecycle (contract `heimdall.lifecycle/1`): `started` with the previous run's classification, `online` after a reconnect, `stopping` on SIGTERM / Ctrl+C, `connection_lost` as each IPC's MQTT last will (client details → lifecycle timeline, `AgentLifecycleChanged`) |

It needs `paho-mqtt` and `protobuf` (`pip install -r simulators/fleet/requirements.txt` into `./venv`; the `just`
recipes use `venv/bin/python` when it exists).

```bash
just sim-reset                       # ONE COMMAND: reseed the enterprise dataset + restart the simulator with plant activity
just sim-reset demo                  # same for the Nordvik NV1 demo plant (demo-seed --unpin-conflicts, simulator on "all")
just sim-rate 0.3 10                 # 0.3 failures per station-hour, 10x speed (defaults: 0.05, 1x)
just start simulator                 # background, enterprise dataset (SIM_DATASET=enterprise|demo|all, SIM_STATION_INTERVAL=4)
just sim-demo                        # foreground, Nordvik NV1 demo dataset (after `just demo-seed`)
just sim-demo --scenario demo_story --speed 10 --seed 7
just test-smoke                      # one round of heartbeats + station blocks, needs the backend running
just test-simulator                  # unit tests, no backend needed
just sim-protos <python>             # regenerate simulators/fleet/proto/*_pb2.py after a .proto change (needs grpcio-tools)

# Direct invocation
venv/bin/python simulators/fleet/fleet_simulator.py --dataset demo --broker 127.0.0.1:1883 --station-interval 2
```

The simulated agents report like a current agent: each system-info report declares its inventory coverage
(`coverage.complete_families`: the family of every component it sends, `Extensions` for all of them, and `Plugins`, as it runs no
plugins) and `replayed: false`. The backend may therefore remove stored inventory items of those families that a
report does not name; it never touches hardware, software, driver or industrial-OT items, which the simulator does not
declare.

Only simulate a dataset that is seeded (`just db-seed` → `enterprise`, `just demo-seed` → `demo`): the backend
auto-registers unknown controllers that report in, and station blocks are only attributed to stations that are
linked to the reporting controller in the database.

**Station model.** Every controller → station link of the dataset gets a process model
(`station_model.py`) with machine-type specific operating points (CNC, laser welder, robot cell, conveyor, …):
vibration, spindle speed, cycle time, power, temperature, frequency, availability / performance / quality,
parts per hour, part and scrap counters and a state machine (`RUNNING`, `IDLE`, `WARNING`, `FAULTED`,
`MAINTENANCE`). WARNING / FAULTED follow from thresholds on the simulated signals; a FAULTED station carries an
alarm code, a stopped station reports no cycle time, zero speed and constant readings (identical PLC blocks, which the
backend forwards only as 10 s keep-alives), sub-machines stop with their cell. The model advances in fixed steps, so
`--seed N` reproduces the same run. `plc_encoding.py` emits only PLC field names the backend's
`StationTelemetryExtractor` recognises. Every seeded station is simulated and reported by its *Primary* controller;
every seeded IPC sends heartbeats whose load and status follow the stations it runs.

**Plant activity** (`--activity`, default for continuous runs; `--no-activity` / `SIM_ACTIVITY=0` turns it off).
`maintenance.py` turns faults into maintenance work in simulated time (deterministic per seed): failures arrive at
`--incident-rate` per station-hour (some through drifts, e.g. laser power, bearing wear), and so do faults injected via the
control API. `backend_client.py` performs the work through the real REST API. On start it auto-closes machine-raised tickets that a previous run left open on the simulated stations
(tickets without a controller source, i.e. raised by people, are left alone; `SIM_CLEANUP_TICKETS=0` keeps them):

| Step | Endpoint |
| --- | --- |
| alarm raises a ticket (assignee from the delegation rules) | `POST /api/v1/tickets/machine-raised` (machine endpoint: agent key in `X-Heimdall-Agent-Key` and the station's controller in `X-Heimdall-Machine-Identifier`, no session) |
| crew technician takes it / arrives | `POST /api/v1/tickets/{id}/reserve`, `POST …/qr-pickup` (station goes to MAINTENANCE) |
| part not in the store | `PATCH …/pending` (Parts), later `PATCH …/status "InProgress"` |
| serialized spare into the component slot | `POST /api/v1/component/assign-part` (part history + service log) |
| consumable used / goods receipt | `PUT /api/v1/inventory/{id}` `{stockQuantity}` |
| long repair | `POST …/escalate`, `POST …/deescalate` |
| repaired, then verified | `PATCH …/status "Resolved"`, `POST …/auto-close` |

Lifecycle calls need a maintenance role: a Development backend accepts unauthenticated calls as the dev admin,
otherwise pass a session token (`--api-token` / `HEIMDALL_SIM_API_TOKEN`). The REST worker queues and retries while the
backend restarts; MQTT reconnects on its own. Progress: `GET /api/status` → `maintenance`.

**Agent lifecycle** (default on; `--no-lifecycle` / `SIM_LIFECYCLE=0` turns it off, `agent_lifecycle.py`). Every
simulated IPC gets its own MQTT connection, like one agent process: it registers the IPC's last will
(`connection_lost`, QoS 1, `x-agent-key` will user property) and reports `started` on connect (`online` on a
reconnect). The previous-run classification comes from session markers in `SIM_LIFECYCLE_STATE` (default
`<tmp>/heimdall-fleet-sim/lifecycle-<dataset>.json`): the first run reports `first_start`, a run stopped with
SIGTERM / Ctrl+C (`just stop simulator`) says goodbye (`stopping`, `service_stop`) and the next start reports
`service_stop`; a killed simulator leaves the broker to publish every IPC's last will and the next start reports
`agent_killed`. `POST /api/agent/power-loss {hostname, duration_s?}` cuts one IPC: its connection drops without a
goodbye (last will), its heartbeats stop, and after `duration_s` (default 30) it boots with a new boot id and reports
`unexpected_shutdown` / `power_loss_or_reset`. Status: `GET /api/status` → `lifecycle`.

**Control API** (`http://127.0.0.1:5055`, loopback only unless `HTTP_HOST` is set; no authentication, dev only).
The web UI reaches it through the BFF proxy `/api/simulator/*` (`SIMULATOR_HOST`, simulation feature flag).

| Method / path | Body | Purpose |
| --- | --- | --- |
| `GET /api/status` | – | fleet counters, MQTT link state, lines, nodes, stations (state, scenario, current values) |
| `GET /api/stations` | – | stations only |
| `POST /api/station/fault` | `{station, duration_s?}` | fault a station (latched until recover when no duration) |
| `POST /api/station/drift` | `{station, profile, duration_s?, magnitude?}` | `laser_drift`, `bearing_wear`, `thermal`, `cycle_slowdown` |
| `POST /api/station/maintenance` | `{station, duration_s?}` | put a station into maintenance |
| `POST /api/line/stop` | `{line, duration_s?}` | stop every station of a line (`L01`, …) |
| `POST /api/recover` | `{station?}` / `{line?}` / `{}` | clear scenarios for a station, a line or everything |
| `POST /api/speed` | `{speed}` | simulated seconds per second (0.1 – 120) |
| `POST /api/scenario` | `{name}` | `demo_story` (Nordvik laser drift story), `clear` |
| `POST /api/activity` | `{incident_rate}` | failures per station and simulated hour (plant activity) |
| `POST /api/fault` | `{hostname?}` or `{station?, duration_s?}` | IPC heartbeat fault (random node when empty) or station fault |
| `POST /api/clear-faults` | `{}` | clear all IPC and station faults |
| `POST /api/rate` | `{fault_rate}` | random IPC heartbeat anomaly rate (0 – 1) |
| `POST /api/agent/power-loss` | `{hostname, duration_s?}` | cut one IPC's power: last will now, `started` / `unexpected_shutdown` after `duration_s` (default 30) |

`station` accepts the station id, name or floor-plan handle (`NV-L2-OP060`, `L02-OP060`).

### 3.6 Frontend Architecture & Key Utilities

* **Global launcher (`components/launcher/*`, `utils/launcher/*`)**:
  * `Ctrl/Cmd+K` launcher with keyword scopes, streamed provider results, fzf-style ranking with per-user frecency and an action panel per result. Add a runner with `useLauncherProviders().register(...)`; see FRONTEND_AND_PWA.md section 7.
* **Canonical 5-State Ticketing & Orthogonal Escalation (`types/maintenance.ts`)**:
  * Statuses strictly adhere to 5 canonical states: `Open`, `InProgress`, `Pending`, `Resolved`, and `Closed`.
  * `PendingReason`: Strongly typed to `None | Parts | ExternalOk | Action`, mapping directly to the backend enum.
  * Orthogonal Escalation: Escalation is decoupled from ticket status (`isEscalated`, `escalationReason`, `escalatedAt`, `escalatedBy`, `escalationClosedAt`, `escalationClosedBy`). A ticket can be escalated or resolved in any status.
* **Modular Settings Architecture**:
  * Tabbed subcomponents located in `src/frontend/web/app/components/settings/` (`SettingsProfileTab`, `SettingsRolesTab`, `SettingsSecurityTab`, `SettingsAppearanceTab`, `SettingsPersonasTab`).
* **Drag-and-Drop Reordering (`reorderList.ts`)**:
  * `reorderAndPrioritize<T>(items, fromIndex, toIndex, options)`: Moves items between indices and recalculates sequential 1-based priority fields (`priority: 1, 2, 3...`).
  * `setDragImageAtClickPoint(event, element)`: Ensures HTML5 drag ghost images stay anchored to the exact cursor click point. Incorporates global `pointerdown` tracking to work around the Linux Chromium bug where `DragEvent.clientX/Y` reports `0` during `dragstart`, rendering temporary clones to force Blink to honor custom offsets.
* **Database Migrations vs. SQL Dumps**:
  * `.gitignore` excludes all `*.sql` database dumps to avoid committing large seed files.
  * Schema migrations in `src/shared/Heimdall.Shared/Migrations/` (EF Core) and `src/frontend/web/server/db/migrations/` (Drizzle) are strictly whitelisted and tracked in git.

---

### 3.7 Logs, Retention & Verbosity

Dev logs are kept on disk under `<repo>/.logs/` (git-ignored). They are never written to `/tmp`, which is
RAM-backed on dev machines; an unbounded backend log once grew to 4.7 GB there overnight. Every output is
bounded by size and age:

| Output | Location | Bounded by |
| --- | --- | --- |
| Console output of each service started by `just` (backend incl. build errors, frontend, simulator, agent) | `.logs/<service>.log`; the previous run and full files go to `.log.1` (newest) … `.log.3` | `tools/logpipe.py`: 10 MB per file, 3 backups, backups older than 7 days deleted. Override with `HEIMDALL_LOG_MAX_MB`, `HEIMDALL_LOG_BACKUPS` and `HEIMDALL_LOG_MAX_AGE_DAYS` |
| Backend file log (`Logging:File`, enabled in Development) | `.logs/backend/backend.log`; rotated files are `backend-YYYYMMDD-HHMMSS-fff.log` | 20 MB per file and a new file each day; files older than 7 days deleted; at most 200 MB in total (the oldest rotated files are deleted first) |

`just logs backend|frontend|simulator|agent` follows the console logs across rotations (`tail -F`).
`just logs backend-file` follows the backend file log. The TUI reads the same files.

**Backend file log settings** live under `Logging:File` in `appsettings*.json`. Environment variables
override them: `Logging__File__Enabled`, `__Path` (relative paths are resolved against the content root;
Development uses `../../../.logs/backend`, and the dev scripts pass an absolute path), `__MaxFileSizeMB`,
`__MaxTotalSizeMB`, `__MaxAgeDays`, `__QueueCapacity`, `__FlushIntervalSeconds` and `__ShutdownTimeoutSeconds`.
Outside Development the file log is off (containers log to the console). Log calls never wait for the disk.
Entries go into a bounded in-memory queue (20 000 entries by default), and a background thread writes them in
batches and flushes once a second (errors immediately). When the queue is full, the oldest
Trace/Debug/Information entries are dropped first, and once the queue has drained the file gets a
`N log entries dropped` warning. On shutdown the queue is written and flushed within 2 s. The console logger
uses `QueueFullMode: DropWrite`, so a stalled stdout cannot block request threads either.

**Verbosity.** Both outputs follow the standard `Logging:LogLevel` section. By default this is `Information`,
with `Microsoft.AspNetCore` and `Microsoft.EntityFrameworkCore.Database.Command` (every SQL statement) at
`Warning`, in Development too. Per-output levels go in `Logging:Console:LogLevel` and `Logging:File:LogLevel`.
.NET always prefers a rule from a provider's own section over any global rule. Once you give an output its
own section, list there every category you want to keep quiet.

```bash
# Persistent (restart needed): environment variables or appsettings.Development.json
Logging__LogLevel__Default=Debug                                            # both outputs
Logging__LogLevel__Microsoft.EntityFrameworkCore.Database.Command=Information  # SQL statements, both outputs
Logging__File__LogLevel__Microsoft.EntityFrameworkCore.Database.Command=Information  # SQL to the file only
```

**At runtime, no restart (in memory, reset on restart):** use the admin endpoint (`SystemAdministration`
policy; in Development an unauthenticated call runs as the dev administrator):

```bash
# Read the effective levels per output, the configured sections, the overrides and the file-log state
curl -s 'http://localhost:5099/api/v1/admin/logging?category=Microsoft.EntityFrameworkCore.Database.Command'
# Turn SQL logging on for the file only (provider: All | Console | File; level: Trace..None, or Reset)
curl -s -X PUT http://localhost:5099/api/v1/admin/logging/levels -H 'Content-Type: application/json' \
     -d '{"category":"Microsoft.EntityFrameworkCore.Database.Command","level":"Information","provider":"File"}'
# Back to the configured level (one category, or every override when no category is given)
curl -s -X DELETE 'http://localhost:5099/api/v1/admin/logging/levels?category=Microsoft.EntityFrameworkCore.Database.Command'
```

A runtime override is placed above every configuration source, environment variables included. `All` writes
the global key and both per-output keys, so it also wins over an output's own `Default`. Each change is
logged as a warning, including the user who made it.

### 3.8 Dev Features and Release Builds

Dev features (dev endpoints and seeding, the anonymous dev administrator, the SSO simulation, the kiosk dev
bypass, the AD mock, the simulator proxy and panel, the agent's ADS / OPC UA simulation servers) and debug
features (raw diagnostic / telemetry dumps, snapshot JSON download, the agent's diagnostic dump, the diagnostic
snapshot panel, the raw-stream option, the alert-rule sandbox, persona simulation) are compiled only into dev
builds, with one build flag for both; the runtime switches (`HEIMDALL_ENABLE_DEV`, `HEIMDALL_ENABLE_DEBUG` & co.)
are a second gate inside them ([Configuration Reference](CONFIGURATION_REFERENCE.md#0-build-time-dev-features)).
A release build with such a switch set logs a start-up warning and ignores it.

| Build | Dev and debug features |
| --- | --- |
| `dotnet run` / `dotnet watch` / `dotnet test` (Debug), `nuxi dev` (`just start`), Vitest | in |
| `dotnet publish -c Release` (Dockerfiles, `scripts/package.py`, `deployment/`), `nuxi build` | out |

A **demo build with dev features** is an explicit, separate build; never ship it to a plant:

```bash
dotnet publish src/backend/Heimdall.Backend.Api -c Release -p:HeimdallDevFeatures=true -o out/backend-demo
dotnet publish src/agent/Heimdall.Agent.Daemon -c Release -p:HeimdallDevFeatures=true -o out/agent-demo
(cd src/frontend/web && HEIMDALL_DEV_BUILD=true bun x nuxi build)
```

It still needs the runtime switches as before: `HEIMDALL_ENABLE_DEV=true` and a non-`Production` environment for
dev features, `HEIMDALL_ENABLE_DEBUG=true` for debug features. The staging compose file builds its images this
way (Docker build args `HEIMDALL_DEV_FEATURES=true`, `HEIMDALL_DEV_BUILD=true`) to run the debug features with
the dev features off.
`just windows-build` publishes the Windows test VM's agent this way, because the VM runs the simulation
servers. `-p:HeimdallDevFeatures=false` builds Debug without them (to reproduce release behaviour under the
debugger).

Checks: `just check-release-backend` runs `DevFeatureBuildTests` against a Release build;
`just check-release-frontend [OUTPUT]` greps a production `.output` for dev routes and dev / debug markers (build it in a
worktree or CI, not next to a running `nuxt dev`: both use `.nuxt`); with `--expect-dev` it checks a
`HEIMDALL_DEV_BUILD=true` output has every marker, so the list cannot go stale unnoticed.

## 4. Running With Docker Compose

The complete 7-service ecosystem can be executed inside container networks:

```bash
# Build all container images
docker compose build

# Start the full stack in background
docker compose up -d

# Inspect service statuses
docker compose ps

# View service logs
docker compose logs -f backend simulator agent

# Tear down the stack
docker compose down
```

### Service Port Allocations

| Service | Container Name | Port Mapping | Purpose |
| :--- | :--- | :--- | :--- |
| **Frontend** | `heimdall_frontend` | `3000:3000` | Nuxt web dashboard & Nitro BFF |
| **Backend API** | `heimdall_backend` | `5099:5099` | REST API, Swagger, SignalR |
| **Backend (alt HTTP)** | `heimdall_backend` | `5001:5001` | Secondary cleartext API port |
| **Backend MQTT** | `heimdall_backend` | `1883:1883` | Embedded MQTT broker |
| **PostgreSQL** | `heimdall_postgres` | `5432:5432` | Primary database with SSL |
| **Redis** | `heimdall_redis` | `6379:6379` | L2 distributed cache |
| **pgAdmin** | `heimdall_pgadmin` (`pgadmin_heimdall` with `just db-up`) | `127.0.0.1:5050:80` | Web database management, `just pgadmin` |
| **Agent** | `heimdall_agent` | `5998` (internal) | Local edge daemon |
| **Simulator** | `heimdall_simulator` | *(Internal)* | Simulated factory node |

---

## 5. Automated Test Verification

### 5.0 Unified Test Execution via `just`

To run all verification suites in one command:

```bash
just test
```

Executes seed validation (`just test-seed`), backend xUnit tests (`just test-backend`), and frontend Vitest suites (`just test-frontend`).

### 5.1 Backend & Agent Unit Tests (xUnit)

```bash
dotnet test Heimdall.sln
```

About 1,050 tests (2026-11-13; the backend and the edge agent share `tests/backend/Heimdall.Backend.Tests`, so an agent compile error breaks the whole run). Gated integration tests run only with their variables: `HEIMDALL_TEST_POSTGRES` (throwaway PostgreSQL), `HEIMDALL_TEST_OPCUA` / `HEIMDALL_TEST_OPCUA_CONTAINER` (OPC PLC server), `HEIMDALL_TEST_OPCUA_PUBSUB_MULTICAST`. With an `--artifacts-path` outside the repository, three tests fail because they look for the repository root from the output directory (`SimulatorStationBlockContractTests` ×2, `WindowsDockerfileAndSetupPs1_…`). Covers multi-tenancy global query filters, MFA policy rules, Active Directory OU synchronization, entity inheritance, AES-256-GCM encryption roundtrips, PII exclusion rules, predictive maintenance thresholds, MQTT broker communication, centralized cache key generation, and API endpoints.

### 5.2 Frontend Unit Tests (Vitest)

```bash
cd src/frontend/web
bun run test
```

About 147 files / 1,450 tests (2026-11-13). Run with `--maxWorkers=2` on a 15 GB machine (the full run is OOM-killed otherwise); files that use the database call `useTestDatabase()` (per-file in-memory PGlite, never the dev database). They cover rule reordering with drag-and-drop point-of-click anchoring, HeimdallSearch keyboard shortcuts, 5-state ticket lifecycle and orthogonal escalation, error template catalog, technician delegation inheritance, zero-dependency SVG QR generation, Better-Auth security group org mapping, remote controller modal quick view, predictive maintenance metrics, feature flag gating, and all page routing.

### 5.3 Python Fleet Simulator & Mock CMI Tests

```bash
just test-simulator
# or: ./venv/bin/python3 -m unittest discover -s simulators/fleet -p "test_*.py"
python3 -m unittest tests/test_logpipe.py   # dev log pipe: size rotation at line breaks, backups, age limit, --pidfile
```

Executes 57 unit tests (plus `python3 -m unittest discover -s seed_data`, run by `just test-seed`, for the seed datasets): `MockCmiEngine` queries (`wmic`, `Get-CimInstance`), `SimulatedPcDaemon` diagnostics, and the
fleet simulator's station model (determinism, counters, state machine, drift story), PLC block encoding against a
mirror of the backend extractor's alias list, dataset topology, MQTT 5 framing (in-process broker stub) and the
HTTP control API, the maintenance desk (lifecycle order, stock, determinism) and its REST calls against an in-process
HTTP stub, and the agent lifecycle reports (contract checks mirroring `AgentLifecycleIngestor`, previous-run
classification, start / stop / power loss, the last will on the wire). No backend or broker is required.

### 5.4 End-to-End Browser Tests (Playwright)

```bash
just start                                   # the suites need the running dev stack; they never start or stop it
just test-e2e                                # all suites, headless, system Chrome
just test-e2e auth_and_navigation            # one file (args go to `playwright test`)
just test-e2e --grep "kanban"
E2E_BASE_URL=http://127.0.0.1:3000 just test-e2e
```

`tests/e2e/*.spec.ts`, config `src/frontend/web/playwright.config.ts`. The browser is the system Chrome
(`PLAYWRIGHT_CHROME_PATH`, default `/opt/google/chrome/chrome`), headless, so no Playwright browser download is needed;
without it Playwright uses its own Chromium (`bun x playwright install chromium`). `just test-e2e` refuses to run when
`$E2E_BASE_URL/api/health` does not answer; `E2E_START_SERVER=1` lets Playwright start `bun run dev` itself. Traces and
screenshots of failures go to `src/frontend/web/test-results/e2e` (`E2E_OUTPUT_DIR`).

Authentication: `tests/e2e/global-setup.ts` signs in once per run through the development SSO simulation
(`POST /api/auth/sso/simulate`, dev features on) as `E2E_SSO_EMAIL` (default the seeded `admin@heimdall.dev`) and writes
the browser state to `test-results/e2e/.auth/session.json` (`E2E_STORAGE_STATE` to use another, e.g. one saved from a
manual sign-in on a stack without the simulation). Every spec starts from that real Better-Auth session plus the dev
bypass cookie `heimdall_test_session=true` (which passes the client route guard only; BFF API calls need the session).
Specs never paste a `better-auth.session_token`: such a token dies with its database row. Without the simulation (403)
the state holds only the bypass cookie and the real-session test in `auth_and_navigation` skips; data-dependent tests
still need the seeded backend.

| Needs | Suites |
| --- | --- |
| Nuxt dev server only (dev features, inventory / ticketing modules on) | `auth_and_navigation`, `controllers_and_map`, `launcher`, `qr_generator_and_scanner`, `maintenance_and_kanban`, `all_pages_deep_audit`, `inventory_and_assets` (tests 1-4), `inventory_details_and_lifecycle` (not-found test), `tickets_lifecycle_and_studio` (dashboard, templates) |
| Backend + seeded data | `machines_and_cad_topology_navigation`, `inventory_details_and_lifecycle` (asset detail, drawers), `security_groups_and_ad_sim`, `tickets_lifecycle_and_studio` (studio, ticket page, inspector), `tickets_teams_escalation_tree`, `kiosk_touch_workflow` (dispatch) |
| Writes data | `kiosk_touch_workflow` and `tickets_lifecycle_and_studio` create tickets; `tickets_teams_escalation_tree` escalates one |
| Opt-in | `mfa_ad_and_pki_governance` adds an MFA group rule, approves the Robotics OU (global, Read/Write) and imports its two hosts, adds the demo CA to the global trust store (which queues a trust bundle push to every agent; Heimdall's own issuing CA stays), adds a Milling OU rule and issues fleet certificates: `E2E_ALLOW_MUTATIONS=1`, disposable database only. The kiosk pairing test needs `E2E_TERMINAL_TOKEN` and a Nuxt server with the terminal bypass off (below). |

**Running the writing suites.** Dump the database first (`docker exec postgres_heimdall pg_dump -U postgres -Fc
heimdall_dev_db > /var/tmp/heimdall_dev_db-before-e2e.dump`). The kiosk pairing test needs a Nuxt server whose terminal
routes ask for credentials: with `HEIMDALL_ENABLE_DEV=true` every kiosk passes unauthenticated. Start a second dev
server (or restart the main one) with the usual dev variables plus `HEIMDALL_TERMINAL_DEV_BYPASS=false` (turns off only
the kiosk bypass; the SSO simulation and the demo kiosk tokens stay) and a workstation token bound to the ClientPc of
the station the test opens (`E2E_TERMINAL_STATION`, default `LINE-01-OP020`, controlled by `IPC-L01-CONVEYOR-MAIN` in
the seeded data). A station's ClientPc, in SQL:
`select sc.client_pc_id from backend."StationControllers" sc join backend.stations s on s.id = sc.machine_id where s.custom_identifier = 'LINE-01-OP020'`.

```bash
# second Nuxt server on :3100 next to the main one (from src/frontend/web, same backend)
HEIMDALL_ENABLE_DEV=true HEIMDALL_ENABLE_DEBUG=true HEIMDALL_DEBUG=true NUXT_PUBLIC_ENABLE_DEV_FEATURES=true \
NUXT_PUBLIC_ENABLE_DEBUG_FEATURES=true HEIMDALL_TERMINAL_DEV_BYPASS=false \
HEIMDALL_TERMINAL_TOKENS='e2e-kiosk-l01-op020-token@<clientPcId of LINE-01-OP020>' \
  nice -n 10 bun x nuxt dev --host 127.0.0.1 --port 3100

E2E_BASE_URL=http://127.0.0.1:3100 E2E_ALLOW_MUTATIONS=1 E2E_TERMINAL_TOKEN=e2e-kiosk-l01-op020-token \
  just test-e2e --workers=1 kiosk_touch_workflow tickets_lifecycle_and_studio tickets_teams_escalation_tree mfa_ad_and_pki_governance
```

Tokens are at least 16 characters; `<token>@<clientPcId>` takes the stations the backend binds to that ClientPc,
`<token>@<clientPcId>:<stationKey>|<stationKey>` pins them. A second server in the same checkout shares the main
one's Vite optimizer cache (`node_modules/.cache`); run it from a separate worktree whose `node_modules` links every
entry of the main one except `.cache`. Each run leaves a 7-day SSO simulation session in `auth.session`.

### 5.5 Sequence Diagram Verification

```bash
python3 tools/generate_sequence_diagrams.py --check
```

Validates that `docs/architecture/SEQUENCE_DIAGRAMS.md` matches what the script generates. The diagrams are written by hand in the script (they are not derived from the C# code), so update them there when the controllers, the MQTT ingestion or the SignalR hub change, then regenerate with `python3 tools/generate_sequence_diagrams.py`. `--update-docs` additionally inserts the embedded diagrams into `SYSTEM_ARCHITECTURE.md` (4.3), `EDGE_AGENT_AND_PROTOCOLS.md` (1.4) and `API_REFERENCE.md` (2.5), but only where the section heading is missing; existing sections are left unchanged.

### 5.6 Documentation Links

```bash
just docs-check            # python3 tools/check_doc_links.py
```

Checks that every relative link and `#anchor` in the repository's markdown files resolves (external links are not fetched); exits 1 on a broken link. Run it after moving or renaming documents or headings.
