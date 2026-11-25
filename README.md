> [!NOTE]
> **Heimdall** is an industrial management system developed as a Bachelor of Science (BSc) Thesis project at the University of Pécs, Faculty of Engineering and Information Technology (PTE MIK).

<!-- markdownlint-disable-file MD041 -- the notices stand above the title on purpose -->

> [!WARNING]
>
> ### ⚠️ Pre-Alpha Advisory: AI-Assisted Engineering, Security Notice & Breaking Changes
>
> - **Early Development Phase:** This project is in an active, experimental pre-alpha stage. Core components, data contracts, and workflows are subject to **constant breaking changes** without backwards compatibility guarantees.
> - **Heavily AI-Generated Codebase:** Substantial portions of this repository—including backend services, frontend logic, infrastructure definitions, and test suites—are engineered and iterated upon with autonomous AI agents and large language models.
> - **High Likelihood of Security Vulnerabilities:** The code may contain unvetted implementations, hardcoded development defaults, or exploitable security flaws. **Do NOT deploy or expose this platform in production, internet-facing environments, or live operational technology (OT/ICS) networks** without exhaustive manual code review, hardening, and independent penetration testing.

# Heimdall - Industrial Management & Telemetry System

Heimdall is a multi-tenant industrial asset management, configuration tracking, and real-time monitoring platform tailored for manufacturing environments. It bridges the gap between **Information Technology (IT)** and **Operational Technology (OT)** by tracking client PCs, Industrial PCs (IPCs), Soft-PLCs (Beckhoff TwinCAT), hardware PLCs, robot controllers, specialized autonomous equipment, software assets, and spatial factory layouts.

---

## Technical Highlights

- **Backend:** .NET 10 Web API (C# 14) with an embedded MQTT 5 broker; agents send protobuf messages over MQTT (no gRPC). Unchanged PLC blocks are filtered before processing.
- **Data Access & Schema Strategy:** Entity Framework Core 10 with Npgsql, PostgreSQL 18 JSONB columns, GIN indexing, and dual-schema separation (`auth` for Better-Auth, `backend` for Heimdall domain).
- **Graph-Relational Domain Model:** Flexible many-to-many relationship topology linking Production Stations with one or more controlling IPCs/PLCs and equipment interconnects.
- **Frontend:** Nuxt 4 (Nuxt 4 Directory Structure), Vue 3, Tailwind CSS v4, shadcn-vue, and Vitest.
- **Client Offloading:** Server-side aggregation, filtering, and caching via Nuxt Nitro BFF (Backend-for-Frontend) routes.
- **Enterprise Dataset & Simulated AD:** Canonical plant fixtures (`fixtures/enterprise_plant_dataset.json`), mock directory REST endpoints (`/api/ad-mock/v1.0/*`), and RFC 4511 LDAP search engine.
- **Better-Auth & Directory Security Group Org Governance:** Dynamic tenant organization mapping and auto-provisioning driven by directory claims, with an interactive claims evaluation sandbox.
- **Keyboard-first launcher (Ctrl/Cmd+K):** finds and acts like KRunner / Raycast - runners for stations, controllers, tickets, people, inventory, pages and commands, keyword scopes (`t `, `s `, `>` ...), per-result actions, fzf-style ranking with per-user frecency and a preview pane, backed by tenant-scoped server search (`GET /api/v1/search`, PostgreSQL `ILIKE` + `pg_trgm`).
- **Enterprise Notification Center & Optimistic UI:** In-app notification popover, sticky toast notifications, browser Web Notifications, and automatic state rollback on server rejection.
- **Unified Cryptographic Audit Feed:** Complete audit trail tracking entity state changes, security group assignments, decommissioning records, and automated PLC auto-closure.
- **Industrial Maintenance Lifecycle & Action QR:** Canonical 5-state Kanban lifecycle (`Open`, `InProgress`, `Pending`, `Resolved`, `Closed`), machine watchdog auto-closure (`/auto-close`), kiosk retract (`/retract`), orthogonal escalation, typed `PendingReason` flags, technician delegation hierarchy, and ISO/IEC 18004 action QR codes rendered as SVG (`qrcode` library, `app/utils/qrSvgRenderer.ts`).
- **Live Station Telemetry & Digital Twin:** PLC block → change gate → `StationTelemetryExtractor` → snapshot (memory + Redis) → org-scoped SignalR events (`StationTelemetryReceived`, `StationOscillationReceived`), rendered as plant-map HUD overlays and 3D digital twin cards. All KPIs, trends, and fleet summaries come from stored snapshots and tickets. Where no data source exists they return `null` instead of synthetic values.
- **Sandboxed Lua Automation:** MoonSharp-based scripting persisted in `backend.lua_scripts` ([Lua Reference](docs/api/LUA_REFERENCE.md)). Scripts react to `TelemetryChange` events, run on schedules and extend the UI; edge agents run signed Lua plugins. `LuaSandboxGuard` enforces per-instruction deadlines, cancellation, allocation budgets, and a re-entrancy depth limit.
- **OT Integrations:** Git-based PLC version control integration blueprint and native OPC UA Server API (`opc.tcp://`).
- **Security & Compliance:** TISAX (VDA ISA 6.0 / High Protection) compliance framework. Per-request tenant scoping (`TenantScopeMiddleware`) and org-scoped SignalR groups. One PKI trust store for AD-issued and Heimdall-issued certificates (Heimdall CA self-signed or subordinate to an enterprise CA); kiosk terminals identified by computer certificates at a TLS-terminating proxy; plugins signed by the installing user and countersigned by the server.
- **Durable Edge Agent:** atomic, checksummed persistence that survives power loss and BSODs, client-side sanity checks, crash records, and lifecycle reports that tell a planned shutdown from a crash or power loss (MQTT last will included).

---

## Screenshots & Demo Gallery

> Captured from a live development instance (enterprise plant dataset: 100 stations on 8 lines, 56 edge controllers, fleet simulator running) with [`tools/capture-gallery.cjs`](tools/capture-gallery.cjs). Click a screenshot for full size, a clip for its MP4.

### Feature clips

<table>
<tr>
<td align="center" width="50%">
<a href="docs/media/videos/kiosk_dispatch_and_qr.mp4"><img src="docs/media/videos/kiosk_dispatch_and_qr.gif" alt="Station kiosk: two-tap fault report, read-only ticket and QR codes" width="100%"/></a>
<br/><sub><b>📟 Station Kiosk — two-tap fault report, ticket opened read-only, check-in QR</b></sub>
</td>
<td align="center" width="50%">
<a href="docs/media/videos/plant_map_live.mp4"><img src="docs/media/videos/plant_map_live.gif" alt="Plant map with live station pins" width="100%"/></a>
<br/><sub><b>🗺️ Plant Map — live station pins, telemetry HUD, station card</b></sub>
</td>
</tr>
<tr>
<td align="center" width="50%">
<a href="docs/media/videos/live_telemetry.mp4"><img src="docs/media/videos/live_telemetry.gif" alt="Live telemetry hub" width="100%"/></a>
<br/><sub><b>📈 Live Telemetry — station dynamics streaming in over MQTT → SignalR</b></sub>
</td>
<td align="center" width="50%">
<a href="docs/media/videos/search_and_context_menu.mp4"><img src="docs/media/videos/search_and_context_menu.gif" alt="Global search and context menu" width="100%"/></a>
<br/><sub><b>🔎 Global Search & Context Menu — Ctrl+K to a station, right-click actions</b></sub>
</td>
</tr>
</table>

### Station kiosk

<table>
<tr>
<td align="center" width="40%">
<a href="docs/media/15_kiosk_terminal.png"><img src="docs/media/15_kiosk_terminal.png" alt="Station kiosk with a ticket opened read-only" width="100%"/></a>
<br/><sub><b>📟 Station Kiosk — live PLC values, two-tap reporting, station tickets opened read-only</b></sub>
</td>
<td align="center" width="40%">
<a href="docs/media/16_kiosk_ticket_qr.png"><img src="docs/media/16_kiosk_ticket_qr.png" alt="Ticket QR code on the kiosk" width="100%"/></a>
<br/><sub><b>📱 Ticket QR Code — technician check-in (QR pickup) or open on a phone</b></sub>
</td>
<td align="center" width="20%">
<a href="docs/media/videos/kiosk_overlay.mp4"><img src="docs/media/videos/kiosk_overlay.gif" alt="Compact kiosk overlay" width="100%"/></a>
<br/><sub><b>🪟 Compact Overlay — always-on-top window beside the machine HMI</b></sub>
</td>
</tr>
</table>

### Screens

<table>
<tr>
<td align="center" width="50%">
<a href="docs/media/01_sign_in.png"><img src="docs/media/01_sign_in.png" alt="Sign-In Screen" width="100%"/></a>
<br/><sub><b>🔐 Sign-In — Entra ID SSO, GitHub & Google OAuth, operator token</b></sub>
</td>
<td align="center" width="50%">
<a href="docs/media/02_dashboard.png"><img src="docs/media/02_dashboard.png" alt="Main Dashboard" width="100%"/></a>
<br/><sub><b>📊 Dashboard — plant KPIs and cell topology by line</b></sub>
</td>
</tr>
<tr>
<td align="center" width="50%">
<a href="docs/media/03_machines_list.png"><img src="docs/media/03_machines_list.png" alt="Machine Directory" width="100%"/></a>
<br/><sub><b>🏭 Machine Directory — 100 stations, live state, controllers, BOM</b></sub>
</td>
<td align="center" width="50%">
<a href="docs/media/04_tickets_kanban.png"><img src="docs/media/04_tickets_kanban.png" alt="Maintenance and floor incidents" width="100%"/></a>
<br/><sub><b>🔧 Maintenance & Floor Incidents — work queue, line-stop alarm, SLA KPIs, List / Kanban / Split</b></sub>
</td>
</tr>
<tr>
<td align="center" width="50%">
<a href="docs/media/10_plant_map.png"><img src="docs/media/10_plant_map.png" alt="Plant Map" width="100%"/></a>
<br/><sub><b>🗺️ Plant Map — CAD floor plan with colour-coded station pins</b></sub>
</td>
<td align="center" width="50%">
<a href="docs/media/17_digital_twin.png"><img src="docs/media/17_digital_twin.png" alt="3D Digital Twin" width="100%"/></a>
<br/><sub><b>🧊 3D Digital Twin — station CAD model with live telemetry labels on its nodes</b></sub>
</td>
</tr>
<tr>
<td align="center" width="50%">
<a href="docs/media/11_live_telemetry.png"><img src="docs/media/11_live_telemetry.png" alt="Telemetry Hub" width="100%"/></a>
<br/><sub><b>📈 Telemetry Hub — live station dynamics and OEE KPIs</b></sub>
</td>
<td align="center" width="50%">
<a href="docs/media/12_fleet_analytics.png"><img src="docs/media/12_fleet_analytics.png" alt="Fleet Analytics" width="100%"/></a>
<br/><sub><b>📋 Fleet Analytics — stations grouped by line with OEE roll-ups</b></sub>
</td>
</tr>
<tr>
<td align="center" width="50%">
<a href="docs/media/13_lua_automation.png"><img src="docs/media/13_lua_automation.png" alt="Lua Automation" width="100%"/></a>
<br/><sub><b>🧩 Lua Automation — sandboxed scripts, starter templates, API reference</b></sub>
</td>
<td align="center" width="50%">
<a href="docs/media/14_tickets_monitor.png"><img src="docs/media/14_tickets_monitor.png" alt="Incident Monitor" width="100%"/></a>
<br/><sub><b>📺 Incident Monitor — shop-floor TV display of the incident queue</b></sub>
</td>
</tr>
<tr>
<td align="center" width="50%">
<a href="docs/media/07_clients.png"><img src="docs/media/07_clients.png" alt="Industrial Controllers" width="100%"/></a>
<br/><sub><b>🖥️ Industrial Controllers — 56 edge IPCs, live CPU / RAM, CAD tags, remote access</b></sub>
</td>
<td align="center" width="50%">
<a href="docs/media/08_inventory.png"><img src="docs/media/08_inventory.png" alt="Inventory" width="100%"/></a>
<br/><sub><b>📦 Inventory — serialized parts, stock levels, provisioning</b></sub>
</td>
</tr>
<tr>
<td align="center" width="50%">
<a href="docs/media/05_security_groups.png"><img src="docs/media/05_security_groups.png" alt="Security Groups" width="100%"/></a>
<br/><sub><b>🛡️ Security Groups — Entra ID group → RBAC role → organization mapping</b></sub>
</td>
<td align="center" width="50%">
<a href="docs/media/06_organizations.png"><img src="docs/media/06_organizations.png" alt="Organizations" width="100%"/></a>
<br/><sub><b>🏢 Organizations — multi-tenant plant organizations and members</b></sub>
</td>
</tr>
<tr>
<td align="center" colspan="2">
<a href="docs/media/09_settings.png"><img src="docs/media/09_settings.png" alt="Settings" width="50%"/></a>
<br/><sub><b>⚙️ Settings — SSO, two-factor authentication, Copia credentials</b></sub>
</td>
</tr>
</table>

---

## Repository Structure

```text
heimdall/
├── src/                     # Core Application Modules
│   ├── agent/                        # .NET 10 Worker Service Daemon (References Heimdall.Contracts only)
│   ├── backend/                      # Backend API and Infrastructure layers
│   │   ├── Heimdall.Backend.Api/     # ASP.NET Core Web API, embedded MQTT broker & ingestion, SignalR hub
│   │   └── Heimdall.Infrastructure/  # Data Repositories & External Service Integrations
│   ├── frontend/
│   │   └── web/                      # Nuxt 4 Web Dashboard & Nitro BFF
│   └── shared/
│       ├── Heimdall.Contracts/       # Protobuf MQTT payloads, PLC TypeSystem, certificate & plugin-signature helpers (NO DB)
│       ├── Heimdall.Shared/          # Domain Entities, EF Core DbContext, Migrations
│       └── lua/                      # Lua scripting engine, sandbox guard & UI extension models
├── docs/                    # Structured Documentation Hub
│   ├── architecture/        # System, Agent, Encryption, Compliance, Protocols
│   ├── api/                 # API Reference, Contracts, Recipe Specification
│   ├── guide/               # Developer Guide, User Guide
│   ├── academic/            # Bachelor's Thesis Research Notes & Academic Formulations
│   └── plc/                 # TwinCAT 3 POU and Interface specifications
├── fixtures/                # Canonical enterprise plant dataset (JSON)
├── seed_data/               # Enterprise seed pipeline & topology
│   └── demo/                # Story-driven "Nordvik NV1" demo dataset (plant, people, tickets, telemetry, Lua)
├── scripts/                 # Demo loader, packaging & dev certificate helpers
├── infra/
│   ├── database/            # PostgreSQL 18 + Redis Docker Compose, TLS entrypoint, init scripts
│   └── windows/             # Windows 10 IoT VM container for agent tests, kiosk overlay launcher
├── simulators/
│   └── fleet/               # Edge fleet simulator, mock CMI runner & simulated PC Docker containers
├── tools/
│   ├── cad/                 # Synthetic DXF CAD floor plan generator
│   ├── completions/         # Shell completions (bash/zsh)
│   ├── dev_manager.py       # Service health monitor (just status / just watch)
│   └── generate_sequence_diagrams.py # Code-to-Mermaid sequence diagram generator
├── tests/                   # Unified Verification Suites
│   ├── backend/             # xUnit integration & unit tests (backend + agent)
│   ├── frontend/unit/       # Vitest unit tests
│   └── e2e/                 # Playwright browser automation tests
└── justfile                 # Modern command runner for dev, staging, testing, and production
```

---

## Architecture Overview

Agents on the industrial PCs publish protobuf messages over **MQTT 5** to the broker embedded in the backend; there is no gRPC and no mTLS on the telemetry path. Browsers talk to the Nuxt BFF over HTTPS and receive live updates from the backend's SignalR hub. Certificates (AD-issued or Heimdall-issued) identify kiosk workstations at the reverse proxy and sign plugins.

```mermaid
graph LR
    subgraph Floor["Factory floor"]
        PLC["PLC / TwinCAT runtime<br/>robots, vision, dispensers"]
        HMI["Machine HMI"]
    end

    subgraph IPC["Industrial PC"]
        Agent["Heimdall agent (.NET)<br/>ADS · OPC UA · system info<br/>durable spool · lifecycle reports<br/>double-signed plugins"]
        Kiosk["Kiosk terminal<br/>chromeless overlay"]
    end

    subgraph Platform["Heimdall platform"]
        subgraph Backend["Backend (.NET 10)"]
            Broker["Embedded MQTT 5 broker :1883"]
            Ingest["Ingestion<br/>change gate → station snapshots<br/>lifecycle ingestor"]
            Rest["REST API /api/v1"]
            Hub["SignalR /hubs/maintenance<br/>org-scoped groups"]
            Lua["Lua automation<br/>(sandboxed)"]
            Pki["PKI: trust store,<br/>issuance, validation"]
            Search["Search<br/>ILIKE + pg_trgm"]
        end
        BFF["Nuxt 4 SSR + Nitro BFF<br/>Better-Auth sessions"]
        Pg[("PostgreSQL 18<br/>backend + auth schemas")]
        Redis[("Redis 7<br/>cache · sessions · snapshots")]
    end

    Browser["Browser dashboards"]
    Proxy["TLS reverse proxy (production)<br/>verifies kiosk client certificates"]
    Dir["Active Directory / Entra ID<br/>groups · SSO · AD CS"]
    Sim["Fleet simulator (dev / demo)"]

    PLC -->|ADS / OPC UA| Agent
    Agent -->|"MQTT 5 + agent key<br/>system_info · plc_memory · events"| Broker
    Broker -->|"commands · recipes"| Agent
    Sim -->|MQTT 5| Broker
    Sim -->|"REST: tickets, parts"| Rest
    Broker --> Ingest
    Ingest --> Hub
    Ingest --> Lua
    Ingest --> Redis
    Ingest --> Pg
    Rest --> Pg
    Rest --> Redis
    Rest --- Search
    Rest --- Pki
    Browser -->|HTTPS| BFF
    Browser -->|WebSocket| Hub
    BFF -->|"session bearer + X-Organization-Id"| Rest
    BFF -->|Drizzle| Pg
    HMI --- Kiosk
    Kiosk -->|"HTTPS + computer certificate"| Proxy
    Proxy -->|"X-Client-Cert"| BFF
    Dir -.->|"SSO · security-group claims"| BFF
    Dir -.->|"CA certificates"| Pki
```

A station can be controlled by several IPCs and an IPC can serve several stations (many-to-many `StationControllers`); each station has one reporting controller.

### Telemetry and lifecycle flow

```mermaid
sequenceDiagram
    participant A as Agent / simulator
    participant B as MQTT broker (backend)
    participant I as Ingestion
    participant C as Snapshot cache (memory + Redis)
    participant H as SignalR hub
    participant D as Dashboard
    A->>B: plc_memory block (protobuf, user property x-agent-key)
    B->>I: deliver (QoS 1)
    alt content unchanged and keep-alive not due
        I->>I: record arrival time only (freshness)
    else changed or keep-alive due
        I->>C: merge station snapshot
        I->>H: StationTelemetryReceived / StationOscillationReceived (org group)
        H-->>D: live update
    end
    A->>B: system_info heartbeat
    B->>I: upsert controller, merge metadata
    A->>B: events: AgentLifecycle started / stopping, last will on disconnect
    B->>I: agent_events + controller lifecycle state
    B-->>A: commands (signed) on heimdall/devices/{id}/commands
```

---

## Quickstart & Local Development

### Prerequisites

Ensure you have the following installed on your machine:

- **.NET 10 SDK** (`dotnet`) **and the ASP.NET Core 10 runtime** (`dotnet --list-runtimes` must list `Microsoft.AspNetCore.App 10.x`; on Arch it is the separate `aspnet-runtime` package)
- **Bun** 1.2+ (`bun`)
- **Python 3.12+** (with `venv`)
- **Docker & Docker Compose** (v2 plugin, daemon running)
- **[just](https://github.com/casey/just)** command runner
- **OpenSSL** (for the local Postgres TLS certificate)

Free ports required: `3000` (Nuxt), `5099` (REST API + Swagger), `5001` (secondary API port), `1883` (embedded MQTT broker), `5432` (PostgreSQL), `6379` (Redis); optional: `5050` (pgAdmin, `just pgadmin`), `5055` (simulator control API). Run `just dev-setup --check-only` to verify prerequisites and ports.

---

### 1. Database Infrastructure Setup

Navigate to `infra/database`:

```bash
cd infra/database
mkdir -p data logs certs secrets init
echo "postgres" > secrets/pg_user.txt
echo "supersecret" > secrets/pg_pw.txt

# Generate SSL certificates for local HTTPS Postgres
openssl req -new -x509 -days 365 -nodes -text -out certs/server.crt \
  -keyout certs/server.key -subj "/CN=localhost"

# Enforce strict file permissions required by PostgreSQL
chmod 600 certs/server.key

# Start PostgreSQL 18 container
docker compose up -d
cd ../..
```

---

### 2. Database Migrations & Local Tooling

Restore local .NET tools and run database migrations:

```bash
# Restore local EF Core CLI tool
dotnet tool restore

# Run EF Core backend migrations
dotnet ef database update --project src/shared/Heimdall.Shared --startup-project src/backend/Heimdall.Backend.Api

# Install frontend dependencies (also runs `nuxt prepare` via postinstall)
cd src/frontend/web
bun install
cd ../../..
```

---

### 3. Python Simulator Setup

Initialize the Python virtual environment and install simulator requirements:

```bash
# Create virtual environment
python3 -m venv venv

# Activate and install dependencies
source venv/bin/activate
pip install -r simulators/fleet/requirements.txt
deactivate

# Generate synthetic DXF factory layout
venv/bin/python tools/cad/generate_plant_dxf.py
```

---

### 4. Command Orchestration with `just`

Heimdall provides a modern, fast [just](https://github.com/casey/just) command runner for development, staging, testing, and production orchestration:

```bash
# Display all available recipes
just --list

# Start development stack and launch the interactive full-screen TUI (default)
just dev

# Launch TUI dashboard directly (interfaced directly via just commands)
just tui

# Restart or stop individual services without detaching/killing the TUI
just restart-service backend
just stop-service frontend

# Check service health and port matrix
just status

# Run test suites (all, backend, frontend, windows, seed, smoke, staging)
just test
just test-staging

# Boot Staging Environment (mirrors production security, NO dev features, ONLY debug)
just staging-up
just staging-status
just staging-down

# Boot Production Stack
just prod-up
just prod-status
just prod-down
```

> [!TIP]
> For in-depth production deployment procedures, Linux filesystem installation hierarchy (`/opt/heimdall`, `/etc/heimdall`, `/var/lib/heimdall`), and environment configuration references, consult the **[Production & Staging Guide](docs/guide/PRODUCTION_AND_STAGING_GUIDE.md)**.

---

### 4.1 Environment Configuration Files

Heimdall includes pre-configured environment templates at the repository root:

- **[`.env.example`](.env.example)**: Comprehensive configuration template documenting every variable across the stack.
- **[`.env.dev`](.env.dev)**: Local development defaults (`HEIMDALL_ENABLE_DEV=true`, `HEIMDALL_ENABLE_DEBUG=true`).
- **[`.env.staging`](.env.staging)**: Staging configuration (`HEIMDALL_ENABLE_DEV=false`, `HEIMDALL_ENABLE_DEBUG=true`, `heimdall_staging_db`); debug features exist only in dev-feature builds, so `docker-compose.staging.yml` builds its images that way.

> [!IMPORTANT]
> Dev-only conveniences are enabled only by an explicit `HEIMDALL_ENABLE_DEV=true`. These include the BFF's anonymous "System Administrator" fallback, the demo kiosk tokens, and the `mock_auth` route-guard bypass. A non-production `NODE_ENV` alone no longer enables them.
> Kiosk terminals (`/api/terminal/*`) authenticate with one of the following:
>
> - a token from `HEIMDALL_TERMINAL_TOKENS` (comma-separated, ≥ 16 characters each; generate with `openssl rand -hex 24`)
> - a computer certificate verified by the TLS-terminating proxy and forwarded in `X-Client-Cert` (only with `HEIMDALL_TRUST_CLIENT_CERT_HEADER=true` and the proxy listed in `HEIMDALL_TRUSTED_PROXIES`); it must chain to the PKI trust store and map to a controller bound to the requested station
> - in development only (`HEIMDALL_ENABLE_DEV=true`, never under `NODE_ENV=production`) the terminal needs no authentication
> - an operator session

---

### 5. Demo Dataset (Nordvik NV1)

A small, fully fictional, story-driven dataset for presentations lives in [`seed_data/demo/`](seed_data/demo/README.md). The loader is idempotent and refuses to run unless `HEIMDALL_ENABLE_DEV=true`. It also refuses Production/Staging environments and database names that look like prod or staging.

```bash
just demo-check      # Validate JSON, references, enums; dry-run against the dev DB (rolled back)
just demo-seed       # Load / refresh the dataset into heimdall_dev_db (+ demo-only logins)
just demo-runtime    # With the backend running: register demo Lua scripts and replay telemetry
just demo-reset      # Delete only demo rows and reload them
```

See the [demo walkthrough](seed_data/demo/README.md) for personas, demo logins, and the presentation script.

## Running Verification Tests

```bash
# 0. Run Unified Verification Suite (seed validation, backend, frontend)
just test

# 1. Run .NET backend and agent unit & integration tests (xUnit, ~1,050 tests)
dotnet test Heimdall.sln

# 2. Run Nuxt frontend unit test suites (Vitest, ~1,450 tests; use --maxWorkers=2)
cd src/frontend/web && bun run test

# 3. Run Python fleet simulator & mock CMI runner tests (58 tests)
./venv/bin/python3 -m unittest discover -s simulators/fleet -p "test_*.py"

# 4. Run dev tooling tests (process supervision, log pipe)
python3 -m unittest discover -s tests -p "test_*.py"

# 5. Run Sequence Diagram validation (Mermaid code-to-diagram check)
python3 tools/generate_sequence_diagrams.py --check

# 6. Run Playwright end-to-end browser tests
cd src/frontend/web && bun x playwright test
```

---

## Enterprise Integrations & Governance

Heimdall includes built-in enterprise tooling for manufacturing IT/OT environments:

- **Canonical Plant Dataset:** Driven by `fixtures/enterprise_plant_dataset.json`, defining 16 tenant organizations, 10 directory security groups, 60 consolidated users, 14 VLAN-partitioned OUs (VLANs 10–60), 56 edge IPC controllers, and 100 plant machines across 8 automated lines.
- **Simulated Directory & Mock Graph:** Emulates directory query protocols (`/api/ad-mock/v1.0/*`, served by the web BFF in dev builds) and RFC 4511 LDAP directory search endpoints.
- **Mock CMI Runner & Edge PC Containers:** Emulates Windows WMI (`wmic`) and PowerShell (`Get-CimInstance`) queries on Linux edge containers (`simulators/fleet/docker-compose.simulated-pc.yml`), exposing hardware diagnostics on port 8080.
- **Better-Auth & Directory Security Group Org Governance:** Evaluates directory claims to dynamically provision organizations and assign tenant roles (`owner`, `admin`, `member`) via `/dashboard/security-groups`.
- **MFA Policy & PKI Certificate Assignment:** Enforces configurable MFA timeout rules per role (e.g., sys admin always, engineers weekly, technicians monthly) and assigns project root CA certificates to hosts by Active Directory OU.

---

## Security & Compliance (TISAX)

Heimdall is designed in accordance with **VDA ISA 6.0 (TISAX High Protection Needs)** guidelines:

- Multi-tenant data segregation with EF Core Global Query Filters (`OrganizationId`). `TenantScopeMiddleware` sets the active organization from the `OrgId` claim on every request. Non-admins without an organization see only global rows.
- Org-scoped real-time delivery: SignalR broadcasts go only to `org:{orgId}` and `platform-admins` groups, never to all clients.
- Hardened BFF → backend proxy:
  - rejects path traversal, including encoded traversal
  - derives `X-Organization-Id` from the session only
  - retries only idempotent methods
  - leaves internal URLs out of error responses
- Sandboxed Lua execution with instruction deadlines, allocation budgets, and removed unsafe globals (`collectgarbage`, `string.dump`, `_MOONSHARP`).
- Server-assigned IDs and tenants on create endpoints (mass-assignment whitelisting).
- Role-Based Access Control (RBAC) powered by Better-Auth (`auth` schema).
- Immutable system and security audit event logging (`agent_events`).
- Cryptographically signed agent command payloads (`Signature` ECDSA/RSA validation).
- Secret management via file-based secrets (`infra/database/secrets`), zero plain-text passwords in code.

---

## Documentation Index

Comprehensive technical documentation is maintained in the [`docs/`](docs/Home.md) directory:

- [Documentation Index](docs/Home.md) - Master documentation directory and overview.
- [Master Sequence Diagrams Gallery](docs/architecture/SEQUENCE_DIAGRAMS.md) - Mermaid sequence diagrams for telemetry, maintenance lifecycle, AD discovery, PKI enrollment, and agent loops.
- [System Architecture & Data Model](docs/architecture/SYSTEM_ARCHITECTURE.md) - Graph-relational Many-to-Many (M:N) domain model, database schemas, and caching architecture.
- [Edge Agent & Protocols](docs/architecture/EDGE_AGENT_AND_PROTOCOLS.md) - Edge daemon lifecycle and power reports, signed command envelopes, encrypted offline spool, MQTT transport, and the PLC drivers (OPC UA, OPC UA PubSub, Modbus TCP, Beckhoff ADS).
- [Security, Encryption & Compliance](docs/architecture/SECURITY_AND_COMPLIANCE.md) - AES-256-GCM field-level encryption, signed remote command execution, PII exclusion engine, and TISAX (VDA ISA 6.0) / GDPR mappings.
- [Frontend, Real-Time PWA & Spatial UI](docs/architecture/FRONTEND_AND_PWA.md) - Nuxt architecture, Nitro BFF proxying, SignalR live Kanban ticketing, offline IndexedDB sync, AutoCAD DXF floor plan engine, and dynamic asset templating.
- [API & Interface Reference](docs/api/API_REFERENCE.md) - Complete REST API endpoints, MQTT topics and protobuf payloads, SignalR hub events, DTOs, and OPC UA address space.
- [Lua Reference](docs/api/LUA_REFERENCE.md) - Scripting and plugin design: server scripts, schedules, UI extensions, browser scripts and edge-agent Lua plugins, every function, a design guide and a cookbook.
- [Developer & Operations Guide](docs/guide/DEV_GUIDE.md) - Local setup, environment prerequisites, building, testing, database migrations, and Docker workflows.
- [User & Operator Guide](docs/guide/USER_GUIDE.md) - Plant floor operator guide for dashboard monitoring, spatial CAD inspection, and mobile maintenance ticketing.
- [Administrator Guide](docs/guide/ADMIN_GUIDE.md) - Roles and the rank rule, organisations, MFA, AD / Entra governance, automation keys, PKI, kiosks, agents, monitoring.
- [Edge Agent Guide](docs/guide/EDGE_AGENT_GUIDE.md) - Installing the agent, connecting it, and configuring PLC drivers.
- [Integration Guide](docs/guide/INTEGRATION_GUIDE.md) - REST with sessions or automation keys, publishing over MQTT, live events, certificate status, webhooks.
- [Task Tracker Integration](docs/guide/TASK_TRACKER_INTEGRATION.md) - task board, Jira and generic trackers linked to SLA tickets; the closure gate and auto-close.
- [Configuration Reference](docs/guide/CONFIGURATION_REFERENCE.md) - Every environment variable and setting per component.
- [Backup and Recovery](docs/guide/BACKUP_AND_RECOVERY.md) and [Troubleshooting](docs/guide/TROUBLESHOOTING.md) - Operating the installation.
- [Contributing](CONTRIBUTING.md) - Worktrees, commits, what a change must update, checks before landing.

---

## License & Commercial Licensing

Heimdall is dual-licensed:

- **Free & Open Source Community Edition:** [GNU Affero General Public License v3.0 (AGPL-3.0-or-later)](LICENSE). Free for individual engineers, researchers, and open-source contributors. In accordance with Section 13 of the AGPLv3, if you run a modified version of Heimdall across a network, the corresponding source code must be made available under the AGPLv3.
- **Commercial Enterprise License:** For industrial enterprises, manufacturing OEMs, and organizations that require deploying Heimdall on factory floor networks without AGPL-3.0 copyleft obligations, or who require closed-source proprietary extensions, dedicated support SLAs, and warranty indemnification, a Commercial Enterprise License is available. Inquire via the repository maintainer.
