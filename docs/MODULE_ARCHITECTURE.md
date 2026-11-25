# Heimdall Modular Feature Architecture & Decoupling Specifications

## 1. Overview & Architectural Principles

Heimdall employs a **modular feature architecture** designed around strict unidirectional dependencies. The platform is architected to operate in varying industrial deployment footprints—ranging from full-scale plant monoliths down to lean edge gateways or specialized dispatch terminals.

### Core Tenet: Inward Dependency Rule

All addon modules depend strictly on the **Core Platform**. No addon module directly imports or requires another addon module, and the Core Platform contains zero dependencies on any addon.

```mermaid
graph TD
    classDef core fill:#2563eb,stroke:#1d4ed8,color:#fff;
    classDef addon fill:#4f46e5,stroke:#4338ca,color:#fff;

    Core["Core Platform (always enabled)<br/>(Machines, Controllers, Orgs, Users, Auth, Maps)"]:::core
    Ticketing["Maintenance Ticketing<br/>(/dashboard/tickets, /dashboard/delegations)"]:::addon
    Inventory["Spare Parts & Inventory<br/>(/dashboard/inventory)"]:::addon
    Telemetry["Industrial Telemetry<br/>(/dashboard/telemetry, /dashboard/analytics)"]:::addon

    Ticketing -->|depends on| Core
    Inventory -->|depends on| Core
    Telemetry -->|depends on| Core
```

---

## 2. Module Manifests & Contracts

Each module is governed by a manifest specification (`PlatformModuleManifest`) detailing its identity, version, managed routes, and API prefixes:

| Module ID | Module Name | Type | Managed UI Routes | Managed API Endpoints | Default State |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `core` | Core Platform | Foundation | `/dashboard`, `/dashboard/machines`, `/dashboard/machine-groups`, `/dashboard/clients`, `/dashboard/map`, `/dashboard/users`, `/dashboard/organizations`, `/dashboard/security-groups`, `/dashboard/admin/system-settings`, `/dashboard/settings` | `/api/machines`, `/api/users`, `/api/organizations`, `/api/auth` | **Always Active** |
| `ticketing` | Maintenance Ticketing | Addon | `/dashboard/tickets`, `/dashboard/delegations` | `/api/tickets` | Enabled |
| `inventory` | Inventory & Spare Parts | Addon | `/dashboard/inventory` | `/api/inventory`, `/api/parts` | Enabled |
| `telemetry` | Industrial Telemetry | Addon | `/dashboard/telemetry`, `/dashboard/analytics` | `/api/telemetry`, `/api/kpi` | Enabled |

---

## 3. Minimal Mode Deployment Profiles

Heimdall can be tailored to constrained environments or specific shopfloor roles:

1. **Standard Full Monolith**:
   - `enableTicketing: true`, `enableInventory: true`, `enableTelemetry: true`
   - Complete unified plant suite.

2. **Telemetry + Ticketing (Lean No-Inventory)**:
   - `enableTicketing: true`, `enableInventory: false`, `enableTelemetry: true`
   - Targeted for automated facilities where spare parts are managed exclusively by external ERP (e.g. SAP PM).

3. **Maintenance Dispatch Terminal**:
   - `enableTicketing: true`, `enableInventory: false`, `enableTelemetry: false`
   - Lightweight kiosk display for shopfloor work order tracking and technician dispatch.

4. **Industrial Edge Telemetry Appliance**:
   - `enableTicketing: false`, `enableInventory: false`, `enableTelemetry: true`
   - Edge server performing real-time signal processing, metric trend detection, and recipe tool wear forecasting.

5. **Strict Lean Core**:
   - `enableTicketing: false`, `enableInventory: false`, `enableTelemetry: false`
   - Minimal device registry and plant network map gateway.

---

## 4. Multi-Layer Gating & Enforcement

Module decoupling is enforced across four layers. The backend (D) is the one that holds for every caller: the
browser reaches `/api/v1` and `/hubs` directly through the reverse proxy, without the BFF.

### A. Navigation Layer (`AppSidebar.vue`, `menus.ts`)

Navigation items and navigation groups declare their `requiredModule`. The sidebar computed property `visibleNavMenu` dynamically removes items whose module is disabled. Empty navigation groups are omitted automatically.

### B. Client Routing Layer (`moduleGating.global.ts`)

A global Nuxt route middleware intercepts route transitions. Navigating directly (e.g. via URL bookmark) to a route belonging to a disabled module safely redirects the user to `/dashboard?module_disabled=<module>` rather than triggering runtime render errors.

### C. Server / BFF API Layer (`02.moduleGating.ts`, `featureFlags.ts`, `api/proxy/[...path].ts`)

Nitro server middleware intercepts the BFF's own `/api/*` routes of each module; the generic proxy
(`/api/proxy/<path>`, with or without `v1/`) checks the backend path it forwards (`moduleOfBackendPath`:
`MaintenanceTicket`, `tickets`, `ticket-templates`, `Delegation`, `Technician`, `tasks` are ticketing; `inventory`,
`Component`, `parts-catalogue` inventory; `Analytics`, `DiagnosticSnapshot` telemetry):

- Incoming calls to disabled module endpoints immediately return `503 Service Unavailable` with a descriptive payload:

  ```json
  {
    "statusCode": 503,
    "statusMessage": "Service Unavailable: Module 'ticketing' is currently disabled on this instance."
  }
  ```

### D. Backend API Layer (`Security/ModuleGate.cs`, `[PlatformModule]`)

Every controller and the SignalR hub carries `[PlatformModule(PlatformModuleId.X)]`; `Core` marks one that is always
available, and an action may name another module than its controller (with a stated reason). `ModuleGateMiddleware`
runs before authentication and answers a request to an endpoint of a disabled module, from **any** caller (browser
session, BFF, kiosk, automation key, webhook, agent), with `503` and the BFF's message as an `ApiError`:

```json
{
  "code": 5004,
  "codeName": "ModuleDisabled",
  "message": "Service Unavailable: Module 'ticketing' is currently disabled on this instance.",
  "details": "ticketing",
  "timestamp": "..."
}
```

The switches are read once at start-up from the same environment variables as the BFF, with the same precedence
(`PlatformModuleFlags`, section 5), so **give the backend and the frontend the same values** (the production and
staging compose files pass `HEIMDALL_MODULE_PRESET`, `HEIMDALL_MODULES`, `HEIMDALL_DISABLED_MODULES` and
`HEIMDALL_MODULE_TICKETING|INVENTORY|TELEMETRY` to both). The backend logs the disabled modules at start-up.

| Module | Controllers (route) |
| --- | --- |
| `ticketing` | `MaintenanceTicket` (`MaintenanceTicket`, `tickets`), `TicketAttachment` (`tickets/{id}/attachments`), `TicketTaskLink` (`tickets/{id}/task-links`), `TicketTemplate` (`ticket-templates`), `Delegation`, `Technician`, `TaskBoard` (`tasks`), `TaskTrackerConnection` (`integrations/task-trackers`), `TaskTrackerWebhook` (`integrations/task-trackers/webhooks`), `TerminalTicket` (`terminal/tickets`), `Escalation` (`escalations`) |
| `inventory` | `Inventory`, `Component`, `PartsCatalogue` (`parts-catalogue`); `ReportExport/inventory` |
| `telemetry` | `Analytics`, `DiagnosticSnapshot` (except the two agent report actions below) |
| `core` (always) | every other controller, the maintenance hub (`/hubs/maintenance`), and `DiagnosticSnapshot/crash-telemetry` and `DiagnosticSnapshot/recipe-changed` |

Decisions:

- **Machine callers are refused too.** A disabled module accepts nothing from anyone: machine-raised tickets
  (agent key or BFF service key), kiosk tickets, task tracker webhooks (the tracker retries) and automation callers get
  503. This matches the BFF for what it relays (it refused kiosk tickets).
- **Except the agents' report endpoints.** `crash-telemetry` and `recipe-changed` stay available with `telemetry` off:
  an agent cannot know the installation's modules, and its outboxes keep a refused report and retry it in order forever,
  so a 503 would stall them. What they store becomes readable when the module is enabled.
- **Not in a module:** alert rules, component telemetry of a machine, station models, client PC metrics, skills,
  dashboards and search are core (the BFF does not gate them either); the telemetry exports of `ReportExport` are core.

`PlatformModuleGateTests` fails for a controller or hub without a module, checks the table above, sends a request to
every endpoint of each disabled module (503 `ModuleDisabled`), and compares the switches (variables, presets, list
names, switch words) and the BFF proxy's backend path map (`PROXY_MODULE_SEGMENTS`) with the TypeScript source. The
BFF proxy does not yet gate `escalations`, `integrations/task-trackers` or `terminal/tickets` by backend path (the test
lists them; docs/TODO/TODO.md).

---

## 5. Configuration & Governance

### Environment Variables

Heimdall supports multiple mechanisms for configuring and toggling modules via environment variables:

1. **Individual Module Flags** (supports truthy `true`, `1`, `yes`, `on`, `enabled` and falsy `false`, `0`, `no`, `off`, `disabled`):
   - `HEIMDALL_MODULE_TICKETING` / `HEIMDALL_ENABLE_TICKETING` / `ENABLE_TICKETING`: Toggle Maintenance Ticketing.
   - `HEIMDALL_MODULE_INVENTORY` / `HEIMDALL_ENABLE_INVENTORY` / `ENABLE_INVENTORY`: Toggle Inventory & Spare Parts.
   - `HEIMDALL_MODULE_TELEMETRY` / `HEIMDALL_ENABLE_TELEMETRY` / `ENABLE_TELEMETRY`: Toggle Industrial Telemetry.

2. **Deployment Profile Presets** (`HEIMDALL_MODULE_PRESET` or `HEIMDALL_PRESET`):
   - `all` / `full` / `monolith`: Standard Full Monolith (all modules active).
   - `telemetry-ticketing`: Telemetry + Ticketing active (Inventory disabled).
   - `ticketing-only` / `dispatch`: Maintenance Ticketing only.
   - `telemetry-only` / `edge`: Industrial Telemetry only.
   - `core-only` / `lean` / `minimal`: Core Platform only (all addon modules disabled).

3. **Inclusion and Exclusion Lists**:
   - `HEIMDALL_MODULES` / `HEIMDALL_ENABLED_MODULES`: Comma-separated list of enabled modules (e.g. `core,ticketing`). Unlisted modules are disabled.
   - `HEIMDALL_DISABLED_MODULES` / `HEIMDALL_DISABLE_MODULES`: Comma-separated list of disabled modules (e.g. `inventory,telemetry`).

*Note: Explicit individual module flags always take highest precedence over presets and lists. The first of a module's
switch variables that is set at all decides, even when empty (then the earlier steps stand); a preset or list variable
that is empty falls through to its alias. The backend reads the same variables (`PlatformModuleFlags`), including the
`NUXT_PUBLIC_ENABLE_*` aliases.*

### Runtime Governance UI

System Administrators can inspect and toggle modules dynamically in `/dashboard/admin/system-settings` under **Modular Feature Governance**. Preconfigured presets allow one-click alignment to target shopfloor deployment profiles. These toggles are kept in the
browser (`localStorage`, `heimdall_modules_config`) and change only that browser's navigation; they enable or disable
nothing on the server, where the environment variables above decide (BFF and backend).
