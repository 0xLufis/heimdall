# Frontend, Real-Time PWA & Spatial UI Architecture

This document details the architecture, component design, reactive state composables, offline synchronization, and spatial CAD map engine of the Heimdall Web Frontend (`frontend/web`).

---

## 1. Application Topology & Nitro BFF

The frontend is a Nuxt application. The browser calls the .NET backend's REST API (`/api/v1/*`) and SignalR hub
(`/hubs/*`) directly on the web app's own origin, authenticated by its Better-Auth session cookie. Nitro, the Nuxt
server, keeps only what it owns (section 1.2): sign-in and the `auth` schema, kiosk authentication, the remote-desktop
relay, external-caller routes and a set of routes whose logic has not moved into the backend yet.

**Rendering: client only (`ssr: false`).** The Vue app renders in the browser; nothing is server-rendered. Nitro still runs in development and production: it serves the HTML shell (with the per-request runtime config, e.g. `public.remoteDesktopGateway` from `server/plugins/remoteDesktopRuntimeConfig.ts`, the colour-mode script and the security headers of `routeRules`), the BFF routes, better-auth, the remote-desktop WebSocket relay and kiosk authentication. Until the JS and the locale have loaded, the shell shows `app/spa-loading-template.html` (self-contained, in the theme color-mode has already set on `<html>`). Every page fetches its data client-side. The route guard (`app/middleware/auth.global.ts`) validates the session with `GET /api/auth/get-session` on the first navigation and tells three outcomes apart: signed in, signed out (login page) and a failed check (503 from the BFF or no answer), which shows `app/error.vue` with a retry instead of a redirect to the login page. Serving the shell as static files (nginx, a CDN) would freeze the runtime config at build time and drop the headers: both would have to move first (a `/config.json` fetch, the proxy's headers).

```text
┌─────────────────────────────────────────────────────────────────────────────┐
│                    BROWSER / MOBILE PWA / KIOSK TERMINAL                    │
│  Vue pages and composables; IndexedDB offline cache and mutation queue      │
└──────┬───────────────────────────────┬──────────────────────────────┬───────┘
       │ /api/* BFF routes              │ /api/v1/*  (session cookie)  │ /hubs/*
       │ (session cookie)               │ same origin                  │ SignalR
       ▼                                ▼                              ▼
┌──────────────────────────────┐  ┌──────────────────────────────────────────┐
│ NITRO (Nuxt 4)               │  │ nginx /api/v1/ and /hubs/ locations, or  │
│ * Better-Auth, SSO, Drizzle  │  │ Nitro's pass-through when only the web   │
│ * kiosk /api/terminal/*      │  │ container is published                   │
│ * remote-desktop relay       │  │ (server/utils/backendPassThrough.ts:     │
│ * routes still with logic    │  │ cookie and browser headers unchanged, no │
│   (section 1.2), as the user │  │ credential added, X-Forwarded-* set)     │
│   with the session bearer    │  └──────────────────────┬───────────────────┘
└──────────────┬───────────────┘                         │
               │ /api/v1 (bearer)                        │
               ▼                                         ▼
┌─────────────────────────────────────────────────────────────────────────────┐
│                             CENTRAL BACKEND API                             │
│  ASP.NET Core 10: session cookie / bearer validation (BetterAuthHandler),   │
│  module gate (503 ModuleDisabled), cross-site request guard (403            │
│  CrossSiteRequestRejected), policies, tenant query filters; MQTT broker     │
└─────────────────────────────────────────────────────────────────────────────┘
```

### 1.1 Direct calls to the backend (`app/utils/apiV1.ts`)

The app calls the backend through one entry point: `apiV1(path, options)` (`$fetch` on `/api/v1/<path>`),
`apiV1Path()` and the `apiV1Url` tagged template (each interpolated value is encoded as one path segment; paths that
would leave `/api/v1` throw). Nothing is caught there: a refusal rejects with the backend's body as `data`, an
`ApiError` (`code`, `codeName`, `message`, `details`) or an ASP.NET ProblemDetails, and `app/utils/fetchError.ts`
reads both (`fetchErrorMessage`, `apiErrorOf`, `isRequestRefused`). The backend's own guards get wording a user can
act on: `ModuleDisabled` (503, code 5004) names the module, `CrossSiteRequestRejected` (403, code 3017) says to reload
Heimdall from its usual address. There is no fallback onto a cached or local copy.

How the request reaches the backend, in every deployment on the web app's own origin:

- **`nuxi dev` and a deployment that publishes only the frontend container:** Nitro's pass-through
  (`server/api/v1/[...path].ts`, `server/routes/hubs/[...path].ts`, both `server/utils/backendPassThrough.ts`). It
  forwards method, query, the streamed body (up to the largest backend limit, 50 MiB plus multipart overhead), the
  cookie and the browser headers (`Origin`, `Referer`, `Sec-Fetch-*`, `Accept`) unchanged, adds no credential (no
  bearer, service key or `X-Organization-Id`), drops client-sent forwarding headers and the BFF-only headers (service
  key, workstation certificate; on `/hubs` also the agent key, machine identifier, automation and extension keys and
  `X-Organization-Id`), and sets `X-Forwarded-For` (received chain plus socket peer), `X-Forwarded-Host` and
  `X-Forwarded-Proto` from what it received first-hand. The backend believes the forwarding headers because the
  frontend container is `RateLimiting:TrustedProxies[0]` in the compose files. Answers, refusals included, come back
  unchanged; a read without response headers within 10 s is 504, an unreachable backend 502; nothing is retried.
  `/api/v1` is outside the BFF's session guard (the backend authenticates).
- **With the documented nginx** (`docs/guide/PRODUCTION_AND_STAGING_GUIDE.md`): `/api/v1/` and `/hubs/` go straight to
  the backend.

In dev the browser's `Origin` is `http://localhost:3000`, which is on the backend's dev origin list
(`BrowserOrigins.DevOrigins`); every current browser also sends `Sec-Fetch-Site: same-origin`, which the cross-site
request guard accepts first. The SignalR WebSocket in dev still connects to `localhost:5099` directly
(`SIGNALR_HUB_URL`), as before.

### 1.2 What Nitro still serves, and why

Everything else the app needs is a backend endpoint called on `/api/v1`. A BFF route that only relayed a backend
call was deleted; one whose check the backend lacked was deleted after the check moved into the backend.

| Routes | Why they stay in Nitro |
| --- | --- |
| `/api/auth/**` (Better-Auth, SSO status), `/admin/studio/**` (Identity Studio) | Nitro owns sign-in, SSO providers, session issuing and the `auth` schema (better-auth). Identity Studio admits platform administrators with a Heimdall session only, and its answers carry no secrets (`SECURITY_AND_COMPLIANCE.md` 13.1). |
| `/api/organizations/**`, `/api/invitations/{token}`, `/api/users`, `/api/users/{id}/permissions`, `/api/user/mfa/**`, `/api/user/preferences/**`, `/api/security-groups/evaluate` | Drizzle-owned data in the `auth` schema (organisations, members, invitations, MFA enrolment with field encryption, preferences). |
| `/api/terminal/**` | Kiosk authentication (terminal tokens, mTLS certificate header, the BFF service key). |
| `/api/remote-desktop/{controllerId}` (WebSocket) | The noVNC relay. |
| `/api/health`, `/api/ready` | Container probes. |
| `/api/v1/automation/security-groups/**`, `/api/v1/certificatemanagement/{crl,ocsp}`, `/api/integrations/task-trackers/webhooks/{id}` | External callers: the presented automation key only, anonymous PKI data, signed webhooks; forwarded without session credentials. |
| `/api/tickets`, `/api/tickets/page`, `/api/tickets/{id}` (GET, PATCH), `.../comments`, `.../attachments` (GET, POST, DELETE), `.../reserve`, `.../qr-pickup` | The ticket decoration cache: fields the backend has no column for yet (`docs/TODO/TODO.md`, "Ticket decoration cache"). |
| `/api/tickets/templates` (POST, PUT), `/api/tickets/templates/import` | `targetKanbanState` is forced to `Open` only here; the standard catalogue seed lives in the BFF. |
| `/api/machine-groups` (GET, POST), `/api/machine-groups/{id}` (PATCH), `/api/machine-groups/overview`, `/api/machine-groups/{id}/overview` | The PATCH merges a partial body onto the stored group (a direct PUT would reset fields and a platform administrator's organisation); the list reshapes the DTO (`machineTypes`, aliases); the overviews aggregate four reads. |
| `/api/machines` (GET), `/api/machines/{id}/model-3d` (PUT) | The list hides decommissioned stations and filters by group (several callers rely on it); the model link is checked for `..` and a glTF extension only here. |
| `/api/inventory/**` (parts, registry, indexing, machine import, templates create / patch / tree, spare parts) | Reshaping into the app's part model, document parsing, facets and template instances computed from the whole inventory, and business rules the backend lacks (cost centre on use, lifecycle states, serialize justification, the edit field list). |
| `/api/pki/ca/self-signed`, `/api/pki/ca/csr`, `/api/pki/certificates` (POST), `/api/pki/certificates/{id}/revoke`, `/api/pki/trust-store` (POST) | Input checks the backend does not make yet (subject DN, revocation reason, validity, notes length, `Cache-Control: no-store` on the PKCS#12 answer). |
| `/api/clients/{id}/plugin-control` | Narrows the fields per plugin operation before they enter the signed command. |
| `/api/telemetry/{config,templates,dispatch,metrics,catalog}` | Gated by the telemetry module here; the backend serves the underlying settings and commands under Core. |
| `/api/dashboard/summary` | Cross-module aggregation (tickets, client PCs, stock) with the organisation's time zone. |
| `/api/integrations/teams/ooo` | Simulated Teams presence (dev builds). |

Paths with dot segments or encoded separators are refused with 400 first (`server/middleware/01.requestPath.ts`,
`SECURITY_AND_COMPLIANCE.md` 12.1). The module gate of these routes is `server/middleware/02.moduleGating.ts`; calls
on `/api/v1` are gated by the backend. Unsafe requests to these routes that carry the session cookie must come from
the app's own or an allowed origin (`server/middleware/04.crossSiteRequestGuard.ts`, the backend guard's rule;
`SECURITY_AND_COMPLIANCE.md` 12.1), because the BFF's bearer calls are exempt from the backend's guard.

### 1.3 Tenancy of the BFF's in-process stores

Nitro keeps some state in process memory (`server/utils/*Store.ts`). Anything that holds tenant data is scoped by the caller's session, never by a request header or body:

- **Tickets** (`server/utils/ticketsStore.ts`, `server/utils/ticketAccess.ts`): the backend is the source of truth for reads. `GET /api/tickets` returns what `GET /api/v1/tickets` returns to the caller (the backend's tenant filter); `GET /api/tickets/{id}` and every write route re-read the ticket from the backend as the caller first, so a cached copy never answers for a caller the backend would refuse (404, the same as a missing ticket). The cache keeps what the backend has no column for (the exact fields are listed in `docs/TODO/TODO.md`, "Ticket decoration cache"), partitioned by `organizationId`; it holds no tickets of its own (the BFF-only dev kiosk and infrastructure-alert tickets were removed: the dev kiosk's tickets are created by the backend's development administrator, `POST /api/v1/tickets` without credentials, dev builds only). Comments are the backend's (`GET/POST /api/v1/tickets/{id}/comments`, author = the session user; `ticketCommentsBackend.ts`): `GET /api/tickets/{id}` answers with them, the cache only adds the author's user id, transition and attachment links and its own status-transition notes. `POST /api/tickets/{id}/comments` takes those decorations from the server, not the body (security review r10 D-4): a `transition` only when it is the status change the same user made on that ticket through `PATCH /api/tickets/{id}` in the last ten minutes (once, actor = the user, no reason), `attachments` only as ids the backend lists for the ticket (name, type, size and link from that list); `content` at most 10,000 characters. Attachments are the backend's too (`ticketAttachmentsBackend.ts`): `POST /api/tickets/{id}/attachments` takes multipart `file` (+ optional `commentId`, 10 MB) and forwards it to `POST /api/v1/tickets/{id}/attachments` as the caller, `GET /api/tickets/{id}/attachments` lists them and the browser downloads one from the backend (`/api/v1/tickets/{id}/attachments/{fileId}`), `DELETE .../{attachmentId}` removes one; the BFF holds no file content. The uploaders keep a picked image as a data URL for the preview and upload it as a file (`app/utils/ticketAttachmentUpload.ts`; PNG/JPEG/WebP/GIF, no SVG). Service journal entries come from the backend directly (`GET /api/v1/tickets/{id}/service-logs`, `GET /api/v1/Machine/{id}/service-logs?limit=&before=`). SLA due dates are set by the backend on creation and compliance / breached counts come from `GET /api/v1/analytics/fleet-summary` (`app/utils/ticketSla.ts`); the web app computes neither. Kiosk tickets are created by the backend (`POST /api/v1/terminal/tickets` for workstation kiosks, `POST /api/v1/tickets` as the operator). A `TicketScope` mirrors `TenantScopeMiddleware`: platform administrators (SystemAdministration) see every partition, other callers their organisation plus global tickets (`organizationId` null), callers without an organisation only global ones. A cached ticket whose organisation the backend did not name is filed as `UNASSIGNED_ORGANIZATION` (platform administrators and that station's kiosk only), so an unknown organisation fails closed. Only while the backend is unreachable does the list answer from the caller's partitions alone (`backendAvailable: false`); a backend 401 / 403 is passed on, not answered from the cache. `PATCH` bodies cannot set `id`, `organizationId` or the comment / attachment / history collections.
- **Station 3D models**: the browser uploads a multipart `file` (.glb / .gltf / .stl, 50 MB; the UI uploads glTF only, which the viewer shows) to the backend's `PUT /api/v1/machine/{id}/model`, which stores it and points the station's `model3dUrl` at `/api/v1/machine/{id}/model`; the 3D twin loads it from there (a link saved as the former BFF path `/api/machines/{id}/model` is mapped to it, `stationModelViewUrl`), `DELETE` removes it. `PUT /api/machines/{id}/model-3d` (BFF) links a same-origin glTF path instead (backend `PUT /api/v1/machine/{id}/model-3d`). Writes need `EndpointConfigManagement`.
- **Component telemetry** (`app/utils/componentTelemetry.ts`): the browser reads `GET /api/v1/machine/{id}/component-telemetry` (components with bound metrics and their latest values, `live` or `history`) and `GET/PUT .../bindings` (`{ bindings: [{ componentId, metric, label?, unit? }] }`, replaces all; PUT `EndpointConfigManagement`; the editor normalises the rows first, the backend validates them). The station's 3D twin polls it (`useComponentTelemetry`, 10 s) and shows each component's values in the node's HUD card (matched by CAD handle, slot or device tag); the 3D tab has a binding editor for endpoint managers.
- **Ticket templates**: the browser reads, deletes and lists versions on the backend's `/api/v1/ticket-templates` directly; POST and PUT by GUID `id` go through the BFF (`/api/tickets/templates`, which forces `targetKanbanState` to `Open`; writes `FunctionalSettingsManagement`; `ticketTemplatesBackend.ts`). `POST /api/tickets/templates/import` forwards `{ templates }` or, with `{ seed: true }`, the former BFF seed catalogue (`ticketTemplateSeed.ts`) to the backend's upsert-by-error-code import; the templates page offers it as "Import standard catalogue". The `.TcDUT` export is built in the browser.
- **Parts catalogues** (`partsCatalogueBackend.ts`): suppliers and template deletion are called on the backend's `/api/v1/parts-catalogue` directly; asset template create / patch / tree (`/api/inventory/templates*`) and machine spare-part policies (`/api/inventory/spare-parts`, `POST .../policies`) go through the BFF as the caller (catalogue keys = the former BFF ids; writes `ComponentManagement`). The BFF adds each template's `instances` (the backend inventory items linked to it) and the reporting totals; a policy's stock and coverage are the backend's for parts that are backend inventory items, else `onHandSpares: null` and `coverageStatus: 'unknown'` (no stock is counted anywhere else). The BFF holds no parts of its own (the BFF-local parts store was removed, review ssr-bff 4.1).
- **Install-wide, not tenant data**: the AD mock and the dev demo fleet used by the kiosk (dev builds only). The MFA policy, automation API keys and security-group mappings live in the backend; MFA enrolment in PostgreSQL (`auth` schema).

---

## 2. Live Maintenance Ticketing & 5-Status Kanban Architecture

The maintenance ticketing module (`/dashboard/tickets`) coordinates real-time equipment incident handling, field telemetry snapshots, error template auto-fill, and photographic audit trails across a 5-column Kanban lifecycle; escalation is a separate flag, not a column.

```text
┌──────────┐   ┌─────────────┐   ┌────────────┐   ┌──────────┐
│   Open   │──►│ In Progress │──►│  Resolved  │──►│  Closed  │
└──────────┘   └───┬─────▲───┘   └────────────┘   └──────────┘
                   │     │
                   │     │ resume
                   ▼     │
               ┌─────────┴───┐  reason: Parts, External OK, Action,
               │   Pending   │  Sign-off, Custom (+ details)
               └─────────────┘

Escalation is orthogonal to the status: a ticket in any column can be
escalated (Notification, Hand-off, Parallel work) and de-escalated
without moving it. Resolved tickets are closed manually or by auto-close.
```

### 2.1 Kanban Status Columns & Operational Roles

The backend stores exactly five statuses (`Open`, `InProgress`, `Pending`, `Resolved`, `Closed`):

- **`Open`**: Newly reported incidents awaiting review. Reserving a ticket (`POST /api/v1/tickets/{id}/reserve`) assigns a technician but keeps the status.
- **`In Progress`** (`InProgress`): Active diagnostics or repair by the designated technician; set by a status change or a QR pickup, which also records the reaction time.
- **`Pending`**: Paused, with a reason: `Parts` (awaiting components or seals), `ExternalOk` (external sign-off, e.g. AOK calibration), `Action`, `SignOff`, `Custom`, plus free-text details. Resuming moves it back to `In Progress`.
- **`Resolved`**: Verified operational and documented, with MTTR metrics.
- **`Closed`**: Retired, either from `Resolved` (manually or by auto-close) or by retracting the ticket (e.g., duplicate, obsolete station). The backend endpoints (`POST /api/v1/tickets/{id}/auto-close`, `.../retract`) append the change-history entry (`ChangeHistory` JSON, same item shape as the BFF's `changeHistory`) and the transition comment (`ticket_comments`) themselves (`TicketAuditTrail`), so direct backend calls are recorded too. On retract the authenticated caller is the author of record and the name sent in `retractedBy` is kept in the note ("on behalf of ...").

**Large ticket lists** (`useTicketPages`, `GET /api/tickets/page` -> backend `GET /api/v1/tickets?limit=`): above `TICKET_SERVER_PAGING_THRESHOLD` (500) tickets and without a page-level filter (URL, tags, metric card), `TicketList` reads server pages of 50 (status tab, priority, group, debounced search and sort go to the server; "Show more" loads the next page) and every kanban column reads `status=<column>` 25 at a time with its header from `countsByStatus`. The pending-reason sub-filter, which the server does not know, falls back to the full list. Both refetch their loaded pages one second after the live list changes. Smaller lists (the enterprise dataset has ~230) keep slicing the full list in the browser (`useIncrementalList`, 25 cards per column). `useMaintenance` still loads the full list for the metrics, tags and deep links.

**Refusals are not local copies**: ticket create and edit write the backend first; a backend `400` (unknown assignee, a machine / client PC / equipment / component that is unknown or another organisation's) or `403` is shown with the backend's message and nothing is cached, queued offline or retried through another route (`isRequestRefused` in `app/utils/fetchError.ts`); only an unreachable server (no answer, 5xx, 401 / 408 / 429) queues a ticket offline, and a queued ticket refused on replay leaves the queue with a toast. The reporter is the session user; `createdBy` and `organizationId` are never sent.

**Escalation** is orthogonal to the status: a ticket in any column can be escalated (`POST /api/v1/tickets/{id}/escalate`, handover state `Notification`, `HandOff` or `ParallelWork`; e.g. safety lockouts or an external vendor) and de-escalated without moving it.

### 2.2 Error Template Engine (`utils/errorTemplateEngine.ts`)

Standardizes incident reporting across 4 industrial categories: `Prevention`, `Error`, `Improvement`, and `ETC`. Selecting a template automatically populates:

- Incident title and detailed diagnostic description.
- Standardized error codes (e.g., `E-MOT-01`, `E-SAFE-01`, `P-CAL-01`).
- Function block states (e.g., `FB_AxisControl` in `ERROR_STOP`).
- Telemetry keys to sample (e.g., `following_error_mm`, `motor_current_A`).
- SFC serial tagging (`#SFC-...`).

### 2.3 SVG Action QR Renderer (`utils/qrSvgRenderer.ts`)

To avoid native Node/canvas QR dependencies in SSR containers, Heimdall renders QR codes as SVG:

- The matrix comes from the `qrcode` library (ISO/IEC 18004, Reed-Solomon error correction level M); the in-house GF(256) encoder was replaced.
- Synchronously renders vector SVG data URLs (`data:image/svg+xml;utf8,...`) without native canvas or C++ bindings.
- Fully compatible with browser, Bun, Node.js, and Nitro SSR.
- Supports composable URI actions (`report-incident`, `view-station`, `check-in`, `view-ticket`, `inspect-machine`, `verify-pm`) via `utils/qrActionGenerator.ts`.

### 2.4 Technician Delegation & Attendance Engine (`utils/technicianInheritance.ts`)

Technician rules, absences, delegation / component recipes, personnel groups and Lua scripts carry `organizationId`; a row without one is global (platform-owned) and read-only for tenants (`isGlobalRowReadOnly`, `app/utils/tenantRows.ts`): the delegations manager shows a *Global* badge instead of delete / return, the Lua console offers *Save as copy* instead of Save / Delete, and a refused change (403) is shown with the backend's message. People named on a rule, an absence or a ticket must exist; nobody gets an account from such a body.

Resolves preferred technicians dynamically through a 4-tier hierarchy:

1. **Machine Override**: Specific technician assigned directly to an individual machine.
2. **Line / Group Rule**: Technician dedicated to an entire production cell or assembly line.
3. **Technology Rule**: Engineer dedicated to a machine type (e.g., `Milling`, `AOI`, `Pressing`).
4. **Shift Absence Fallback**: If the primary technician is marked absent (`Sick`, `Vacation`, `Emergency`) or out of office, tickets automatically route to designated backup personnel.

---

## 3. Real-Time SignalR WebSocket Push Integration

To deliver instantaneous alerts without wasteful client polling, the frontend integrates with the backend's SignalR hub (`/hubs/maintenance`):

### 3.1 Lifecycle & Reconnection Strategy

`HeimdallSignalRMaintenanceProvider` (`app/services/maintenance/`) initializes a `HubConnection` with automatic reconnection. The hub URL is `runtimeConfig.public.signalrHubUrl` (`SIGNALR_HUB_URL`; outside production it defaults to `http://localhost:5099/hubs/maintenance`, the compose files and the production default use the same-origin `/hubs/maintenance`).

Authentication is the httpOnly Better-Auth session cookie, sent by the browser (`withCredentials`); there is no `accessTokenFactory`, because scripts cannot read that cookie and must not hold the session token:

```typescript
const connection = new HubConnectionBuilder()
  .withUrl(hubUrl, {
    transport: HttpTransportType.WebSockets | HttpTransportType.ServerSentEvents | HttpTransportType.LongPolling,
    withCredentials: true
  })
  .withAutomaticReconnect([0, 2000, 5000, 10000, 30000])
  .configureLogging(LogLevel.Warning)
  .build();
```

Who carries the cookie to the backend (`BetterAuthHandler.ResolveSessionToken`, hub policy `MaintenanceOperations`):

- **HTTP legs on the web origin** (`server/routes/hubs/[...path].ts`: negotiate, Server-Sent Events, long polling): the same pass-through as `/api/v1` (section 1.1). The browser's session cookie goes to the backend unchanged; the backend's cross-site request guard checks every `/hubs` request and `MaintenanceHub` requires `MaintenanceOperations`. Bodies are limited to 1 MiB, with no response time limit (long polling waits by design).
- **WebSocket**: development goes through Vite's `/hubs` proxy (`ws: true`) or straight to `localhost:5099` (same site, the cookie is sent); production routes `/hubs/` to the backend in the reverse proxy, which receives the cookie itself. Behind HTTPS Better-Auth names the cookie `__Secure-better-auth.session_token`; the BFF reads both names (`server/utils/sessionCookie.ts`), the backend so far only the unprefixed one. Until the backend accepts the prefixed name, an HTTPS deployment whose reverse proxy sends `/hubs/` straight to the backend gets 401 from the hub; routing `/hubs/` to Nuxt instead works over SSE / long polling (the BFF route cannot upgrade WebSockets).

**Per-station subscriptions.** The hub sends station telemetry to the organisation-wide station group unless the connection calls `SubscribeStations(ids)` (then only those stations; `Unsubscribe()` returns to the organisation-wide group; other events are unaffected). One hub connection serves the whole app, so the provider keeps a registry (`app/utils/stationSubscriptions.ts`): a single-station view (`useTelemetryStream`, e.g. the kiosk terminal) asks for its station GUID and releases it on switch / leave; a fleet view (the station KPI store behind the map, station grid and telemetry hub) holds the organisation-wide telemetry, which wins while it is mounted. The provider applies the difference after connecting and on every change, and again from scratch after each reconnect (the server forgets a connection's groups). `TelemetryReceived` (`TelemetryBroadcastDto`, every agent report) updates the controller's last seen, disk and CPU / RAM averages in the shared list (`app/utils/controllerTelemetry.ts`); `InventoryUpdated` only fires when the inventory changed.

### 3.2 Real-Time Events

The backend sends these `IMaintenanceClient` events to the caller's organization group (`org:{id}`) and `platform-admins`; the provider forwards them to its listeners (Kanban board, notification center, plant map):

- `TicketCreated`, `TicketUpdated`, `TicketDeleted`: Add, refresh or remove the ticket on the active board across all connected technician screens.
- `StatusChanged`: Moves the target ticket to its new status column in real time.
- `ReceiveNotification`: Shows a server notification.
- `InventoryUpdated`, `TelemetryReceived`: Controller inventory and system-info updates (also sent on agent lifecycle changes). Item changes (create, edit, stock movement, delete) send `InventoryUpdated` with `itemIds`; `useInventoryLive` coalesces the events of a 3 s window into one `InventoryChange` (`itemIds: null` when any event named none) and the registry refetches its loaded window only when a loaded row, the row set or an unnamed change is involved, else just its counts.
- `AgentLifecycleChanged` (`AgentLifecycleBroadcastDto`: client PC, phase `started` / `online` / `stopping` / `connection_lost` / `recovered` (the running agent restored or set aside damaged files), folded state `online` / `stopped` / `offline`, stop reason, previous-run classification): `useControllers` updates the controller in the shared list at once (`app/utils/agentLifecycle.ts`), so a graceful stop shows as "Stopped" and a lost connection as "Offline" without waiting for the heartbeat window; an unknown client PC reloads the list. The stored state is read from `systemMetadata.AgentLifecycle` on load. The selected controller's details panel (`ControllerTelemetryCard` → `AgentLifecycleTimeline`) shows a lifecycle timeline: the last report of each phase from `systemMetadata.AgentLifecycle` (`LastStart` with the previous run's classification, cause, initiator, downtime and crash summary; `LastStop` with reason and initiator; `LastConnectionLost`, the MQTT last will; `LastOnline`) plus the live reports of the session, colour-coded by how the previous run ended (crash red, power loss / OS crash dark red, killed / unreported OS shutdown amber). The panel also loads the full history from `GET /api/v1/ClientPc/{id}/agent-events?source=AgentLifecycle&take=50` (called directly on `/api/v1`, `useAgentLifecycleHistory`; "Older reports" pages back with `before=` the oldest timestamp) and merges it with the summary and the live reports, each report once (`mergeTimelines`).
- `PlcMemoryReceived`: A PLC memory block's descriptor changed.
- `StationTelemetryReceived`, `StationOscillationReceived`: Station KPIs and live dynamics for the plant map, station cards and the 3D twin.
- `AlertRaised` (`AlertRaisedBroadcastDto`): a backend alert rule fired; `useAlertRules` prepends it to the alert feed. Rules are stored and evaluated by the backend only (`/api/v1/alert-rules`, `/api/v1/alerts`, acknowledge with `POST /api/v1/alerts/{id}/acknowledge`; mapping in `app/utils/alertRules.ts`); the rules page's sandbox only previews which stored metric rules a sample would trip.

The provider also listens for `NewTicketComment` and `CriticalAlertRaised`, but the backend does not send them; there is no comment or critical-alert hub event yet.

---

## 4. Progressive Web App (PWA) & Offline Storage

Industrial plants frequently have areas with weak or shielded Wi-Fi coverage. Heimdall implements an **Offline-First** strategy allowing technicians to view cached tickets and record actions while completely disconnected.

### 4.1 IndexedDB Multi-Store (`OfflineQueueMaintenanceProvider.ts`)

The offline layer uses IndexedDB database `heimdall-maintenance-db` with two stores:

1. **`cached-tickets`**:
   - Stores complete JSON representations of all fetched tickets.
   - Enables immediate read availability upon app launch, even with zero network connectivity.
2. **`offline-mutation-queue`**:
   - Captures actions executed while offline: ticket creation, status updates, technician notes.
   - Records are serialized with client timestamp and retry counters:

     ```typescript
     interface QueuedMutation {
       id: string;
       action: 'CREATE_TICKET' | 'UPDATE_STATUS' | 'ADD_COMMENT';
       payload: Record<string, any>;
       timestamp: number;
     }
     ```

### 4.2 Automated Replay on Reconnection

When network connectivity returns (`window.addEventListener('online')`):

1. The provider locks the queue to prevent concurrent modifications.
2. Mutations are drained and replayed against the server in chronological FIFO order.
3. The local cache is refreshed with authoritative server state.

### 4.3 Service Worker (`public/sw.js`)

- **Pre-caches**: the web manifest, the favicon and the app icons.
- **Never handled, never cached** (security review r10 D-2): anything under `/api/` (the BFF's routes, Better-Auth's
  `/api/auth` and the backend's `/api/v1`), `/admin/` (Identity Studio and its API) and `/hubs/`, every request to
  another origin, every request other than `GET`, and every URL with a query string (the kiosk's `?token=`). These go
  to the network as if there were no worker; offline, they fail and the page shows its own offline state. The
  worker used to store every `/api` answer by URL (`get-session` included) and serve Identity Studio's API (all
  sessions with their tokens) cache-first, so the next person at a shared browser read the previous user's data.
  Offline ticket reads come from IndexedDB (4.1), which is per sign-in (below), not from this cache.
- **Network-First Strategy**: page navigations (the SPA shell), falling back to the cached shell when offline.
- **Cache-First Strategy**: same-origin static files (icons, fonts, plant DXF layouts).
- **Versioned cache** (`CACHE_NAME`, now `heimdall-maintenance-v3`): activating a new worker deletes every other cache,
  so installations that ran v2 drop what it stored.

### 4.4 Sign-out clears the browser's copy

`signOut` (`useAuthSession`) awaits `clearSignedInClientData` (`app/utils/signOutCleanup.ts`) before it leaves for the
sign-in page: every Cache Storage cache, both IndexedDB stores (`cached-tickets`, `offline-mutation-queue`), the
kiosk and new-ticket offline queue of `useOfflineTickets` in `localStorage` (`heimdall_pending_tickets`,
`heimdall:<organisation>:pending_tickets`) and the new-incident draft (`heimdall_new_incident_draft`). Offline changes that were not sent yet are
discarded: replayed after the next sign-in, they would be sent with the next user's session as that user's. A user
who worked offline should therefore sign out only after the app has synced (the pending count is shown). Each part is
attempted on its own, and a failure (storage blocked by the browser) never stops the sign-out.

---

## 5. Interactive Plant Map Engine (`/dashboard/map`)

Heimdall renders factory floor AutoCAD DXF drawings as interactive SVG, with an HTML overlay layer for station pins and station cards.

```text
┌─────────────────────────────────────────────────────────────────────────────┐
│                            INTERACTIVE PLANT MAP                            │
│                                                                             │
│  [Floor plan: Master Production Hall]   [Telemetry HUD: on]                 │
│  [Filter: Alerts & SLA | All Nodes | Hover Focus]                           │
│ ┌─────────────────────────────────────────────────────────────────────────┐ │
│ │  DXF layers: walls, walkways, conveyors, safety zones, text             │ │
│ │                                                                         │ │
│ │  ┌──────────────┐ [*]        ┌──────────────┐ [*]                       │ │
│ │  │ LINE-01-OP10 │            │ LINE-01-OP20 │                           │ │
│ │  │ DXF block    │            │ DXF block    │                           │ │
│ │  └──────────────┘            └──────────────┘                           │ │
│ │         click a pin                                                     │ │
│ │             ▼                        [*] station pin, colour = state.   │ │
│ │  ┌───────────────────────────────┐   Pins refresh in staggered 500 ms   │ │
│ │  │ Station card: OEE, yield,     │   slots and at once on SignalR       │ │
│ │  │ parts/h, tickets & SLA, live  │   ticket / alert / status events.    │ │
│ │  │ dynamics, "+ Ticket"          │   The card replaces the pin while    │ │
│ │  └───────────────────────────────┘   it is open.                        │ │
│ │  Pin legend: critical, warning, maintenance, idle, running, no data     │ │
│ └─────────────────────────────────────────────────────────────────────────┘ │
│                                                                             │
│  [Zoom in] [Zoom out] [Reset bounds]                                        │
└─────────────────────────────────────────────────────────────────────────────┘
```

### 5.1 DXF Parsing & SVG Pipeline

1. Plant floor layout files (`production_hall.dxf`, `LINE-A.dxf` through `LINE-J.dxf`) are loaded from `public/sample/`.
2. The parser extracts DXF `ENTITIES` sections (lines, polylines, circles, blocks, text labels).
3. Entities are converted into SVG `<path>` and `<g>` elements, preserving CAD layers and entity handles.
4. The canvas applies a pan-and-zoom transformation matrix with smooth mouse wheel and touch gesture support.

### 5.2 Spatial Asset Pinning

- **Handle Linking**: Each machine block in the CAD drawing has an AutoCAD handle (e.g., `5A1F` or `L01-OP010`).
- **Station Association**: In the map editor, clicking a machine block binds its handle to a `ProductionStation.PinnedObjectHandle`.
- **Hover Interaction**: Hovering over a computer row in `/dashboard/clients` highlights its physical machine bounding box on the map canvas.

### 5.3 Station Pins & Station Cards (`MapStationOverlays.vue`, `StationMapPin.vue`, `StationTelemetryBubble.vue`)

To avoid switching between analytics tabs and the shop-floor geography, the map layers an HTML overlay over the SVG drawing: a colour-coded pin per station, and the station card of an opened station.

1. **Viewport transform and placement** (`utils/telemetryOverlayPlacement.ts`):
   Drawing coordinates $(x, y)$ map to overlay pixels with the active viewBox and container size (`preserveAspectRatio="xMidYMid meet"`):
   $$\text{screenX} = \text{offsetX} + (x - \text{viewBox.x}) \times \text{scale}$$
   $$\text{screenY} = \text{offsetY} + (y - \text{viewBox.y}) \times \text{scale}$$
   - **Pins** stand on their station (the tip touches the top edge of the station glyph) and are hidden rather than clamped when they would leave the safe area (14 px at the sides, 62 px under the HUD toolbar, 20 px at the bottom), so a pin never points at the wrong place.
   - **Station cards** are clamped horizontally into the safe area, flip below the station when there is no room above, are height-bounded (`max-h-[min(500px,calc(100vh-140px))]`), and open one at a time; an open card replaces its station's pin.

2. **Pin colours** (`utils/stationPinState.ts`), most urgent first:

   | Colour | Meaning |
   | :--- | :--- |
   | Red | Faulted, or an SLA breached |
   | Amber | Warning state, SLA due within 2 h or a critical ticket open, or OEE below 70 % while running |
   | Purple | Maintenance |
   | Blue | Idle |
   | Green | Running |
   | Grey | No telemetry, or no reported state |

   The tooltip (also the pin's accessible name) gives the reason and the number of open tickets, e.g. `L01-OP100 · SLA due in 45m · 2 open tickets`. A legend under the map lists the colours.

3. **Staggered refresh** (`composables/useStaggeredRefresh.ts`):
   Pin states are sampled instead of bound to the live store. Each pin is recomputed once every 500 ms, a fifth of the pins every 100 ms, and a pin is redrawn only when its state changed. Hub events that matter at once refresh pins immediately, after the ticket list and KPI store have applied the same message: `TicketCreated`, `TicketUpdated`, `TicketDeleted`, `StatusChanged`, `CriticalAlert`, and a `StationTelemetryReceived` whose operational status differs from the pin's. SLA lookups use a per-station ticket index (`indexTicketsByStation`) built once per ticket-list change. The drawing itself does not animate: an animated element inside the SVG repaints the whole floor plan every frame. With live simulator traffic and all 128 pins shown, the page keeps the browser's main thread about 7 % busy (about 40 % with the former pills and pulsing station dots).

4. **Station card** (click a pin):
   - **Operational status** (`RUNNING`, `IDLE`, `WARNING`, `FAULTED`, `MAINTENANCE`, or `NO DATA`).
   - **OEE breakdown**: Availability, Performance and Quality with micro progress bars.
   - **First-pass yield**: yield and scrap parts.
   - **Output cadence**: parts per hour against the target, and the measured cycle time.
   - **SLA tickets**: open maintenance tickets with priority badge and a link to the ticket.
   - **Actions**: "+ Ticket" and "Select Node".

5. **HUD map controls**:
   - **Telemetry HUD toggle**: shows or hides the overlay layer.
   - **Filter modes**:
     - `Alerts & SLA`: pins only on stations that are red or amber, or have open tickets.
     - `All Nodes`: a pin on every visible station.
     - `Hover Focus`: a pin only on the hovered or selected station.
   - **Fleet metric ticker**: average OEE, average yield, fleet output rate and open SLA tickets.

6. **Sub-Second Dynamic Oscillation Streaming & 3D Digital Twin HUD Viewport**:
   - **SignalR Live Stream**: `/hubs/maintenance` delivers `StationTelemetryReceived` and `StationOscillationReceived`. The station telemetry store (`useStationTelemetry.ts`) applies them per station and commits at most every 250 ms, a change of operational status at once, so only the views of the stations that changed re-render.
   - **SVG Sparkline Waveform**: Live rolling vibration RMS oscilloscope waveform with gradient fill and pulse dot rendered inside the station card.
   - **3D Three.js Projection**: `useCadModelViewer.ts` calculates real-time 2D screen coordinates from 3D mesh bounding boxes:
     $$\text{screenX} = (v_{\text{ndc}}.x \times 0.5 + 0.5) \times W_{\text{canvas}}$$
     $$\text{screenY} = (-v_{\text{ndc}}.y \times 0.5 + 0.5) \times H_{\text{canvas}}$$
   - **3D Floating HUD Bubbles**: `Machine3dDigitalTwin.vue` displays interactive telemetry badges and expandable cards over mechanical component slots (`GANTRY-X-01`, `TOOL-HEAD-01`, `CONVEYOR-01`), supporting isometric camera resets, wireframe toggles, and health heatmaps.

---

**Bubble presets.** Which readings the station bubbles show (OEE, yield, parts / h, SLA, dynamics) is chosen with `TelemetryBubblePresetPicker.vue`: built-in presets (Everything, Production, Maintenance), per-reading toggles and the user's own saved presets (at most 20, validated by `app/utils/telemetryBubblePresets.ts`), stored per user by the BFF (`GET/PUT /api/user/preferences/telemetry-bubble-presets`, own account only, table `auth.user_preference`, Drizzle migration `0009_user_preference`).

**Station 3D model link.** Endpoint managers set a station's glTF model in the 3D twin tab (`StationModelLinkEditor.vue` → `PUT /api/machines/{id}/model-3d` → backend `PUT /api/v1/Machine/{id}/model-3d`, stored as `metadata.model3dUrl`). Same-origin `.glb` / `.gltf` paths only, as the viewer loads nothing else (`app/utils/stationModelUrl.ts`); while the backend has no such endpoint the BFF answers 501. There is no upload yet: the file has to be served by the web UI (e.g. `public/models/`).

## 6. Asset Templates

Asset templates are the backend's parts catalogue (`/api/v1/parts-catalogue/asset-templates`, BFF
`server/utils/partsCatalogueBackend.ts`), managed on the inventory page (`AssetTemplatesManager.vue`,
`CreateEditTemplateModal.vue`). An earlier client-side five-tab asset editor with `{{variable | filter}}`
interpolation (`AssetTabbedEditor.vue`, `useJsonTemplateEngine`, `useAssetReferenceCache`) was never mounted on
any page and was removed (2026-11-23).

---

## 7. Global Launcher (`Ctrl+K` / `Cmd+K`)

The launcher (`components/launcher/*`) is the one global search: a keyboard-first box that finds and
acts, like KRunner or Raycast. Page filters (ticket tag pills, inventory / machine filters, the
controller filter field) are separate and stay page-local. User documentation: USER_GUIDE section 7.

### 7.1 Pieces

| File | Role |
| --- | --- |
| `types/launcher.ts` | `LauncherProvider`, `LauncherResult`, `LauncherAction`, `LauncherMatchContext`, `LauncherRunContext` |
| `utils/launcher/launcherEngine.ts` | Runs a query: aborts the previous run, answers local providers synchronously, remote ones after `REMOTE_DEBOUNCE_MS` (120 ms) and streams them in; keeps still-matching stale remote rows until the provider answers again |
| `utils/launcher/launcherRanking.ts` | `match x provider weight + exact-id boost + frecency x 0.35`; groups ordered by their best hit, deduped by frecency key |
| `utils/launcher/fuzzyMatch.ts` | fzf v1-style subsequence scoring (boundary / camelCase / consecutive bonuses, gap penalties), multi-token AND over fields, highlight positions |
| `utils/launcher/launcherQuery.ts` | Scopes and keywords (`t s c i u g` + space, `> = ?`), Tab completion |
| `utils/launcher/entitySearch.ts` | Client of `GET /api/v1/search`: coalesces the kinds asked in one tick into one request, abortable; reads per-kind paging |
| `utils/launcher/entityResults.ts` | Backend hits -> results; the action panel is `buildContextMenuActions` (same rules as the right-click menu) plus copy / QR / assign to me; preview fields from the hit |
| `utils/launcher/entityProviders.ts`, `localProviders.ts`, `luaActionsProvider.ts` | Built-in runners: stations, tickets (+ QR payloads), controllers, people, inventory; pages (from the sidebar menus), commands, calculator / units, help, recent, current page; Lua `ActionButton` extensions |
| `utils/launcher/frecency.ts` | Frecency maths and the validator the BFF shares |
| `composables/useLauncher.ts` | Open state (module-level, one per tab), `open({ raw, scope })` |
| `composables/useLauncherProviders.ts` | The provider registry |
| `composables/useLauncherSession.ts` | Input, scope chip, selection, action panel and the keyboard model of one open launcher |
| `composables/useLauncherFrecency.ts` | Per-user frecency: `GET/PUT /api/user/preferences/launcher-frecency` (`auth.user_preference`), localStorage fallback, debounced save |
| `composables/useLauncherBuiltIns.ts` | Registers the built-in runners (once, by the dialog); `useLauncherMatchContext()` |
| `components/launcher/LauncherDialog.vue` | Mounted by the dashboard layout; global `Ctrl/Cmd+K` and `/`; wires navigation, clipboard, toasts, `$fetch` |
| `components/launcher/LauncherPanel.vue` | ARIA combobox + listbox (`aria-activedescendant`), action menu, preview pane (`lg:`), live region |
| `pages/dashboard/search.vue` | "Show all": every kind of a query, paged with `offset` |

Performance: results are frozen plain objects in one `shallowRef`, replaced as a whole when an answer
arrives; the panel is only mounted while open and subscribes to nothing live, so the SignalR traffic
(~60 messages/s) never re-renders it.

### 7.2 Adding a runner

A runner is a `LauncherProvider`. Register it while a page is mounted (it is removed with the page),
or at app level with `registerLauncherProvider`:

```ts
import { useLauncherProviders } from '~/composables/useLauncherProviders'
import type { LauncherProvider } from '~/types/launcher'

const { register } = useLauncherProviders()
register({
  id: 'alarms',              // unique; registering the same id replaces the provider
  label: 'Active alarms',    // group heading
  scope: 'stations',         // keyword scope it also answers in (omit + scopedOnly: empty state only)
  remote: true,              // debounced, gets an AbortSignal; local providers answer per keystroke
  weight: 0.9,               // multiplies the match score (entities 1, pages 0.85, commands 0.8)
  minQueryLength: 2,         // global queries shorter than this skip it
  order: 15,                 // group order among equally relevant groups
  match: async (query, signal, ctx) => {
    const rows = await $fetch<Alarm[]>(`/api/alarms?q=${encodeURIComponent(query.text)}`, { signal })
    return rows.map(a => ({
      id: `alarms:${a.id}`, providerId: 'alarms', kind: 'station', score: 0,
      title: a.text, subtitle: a.station, icon: 'i-lucide-siren',
      searchFields: [a.text, a.station],      // fuzzy-matched and highlighted (title first)
      exactKeys: [a.code],                    // typing one in full puts the row on top
      baseScore: a.relevance,                 // keep rows the server matched by typo
      frecencyKey: `station:${a.stationId}`,  // shares frecency with the station itself
      actions: [
        { id: 'open', label: 'Open station', route: `/dashboard/machines?id=${a.stationId}` }, // Enter
        { id: 'ack', label: 'Acknowledge', run: ctx2 => ctx2.request(`/api/alarms/${a.id}/ack`, { method: 'POST' }) } // Shift+Enter
      ],
      preview: { title: a.text, fields: [{ label: 'Since', value: a.since }] }
    }))
  }
})
```

Rules: `match` returns everything it offers (the ranking filters by fuzzy match unless `baseScore` is
set); actions navigate (`route`), copy (`copy`) or `run(ctx)` with `navigate`, `copy`, `notify`,
`request`, `setQuery`, `pickEntity(scope, actionId, label)` (ask for an argument), `showQr`; `keepOpen`
leaves the launcher open. Results must not hold reactive data. A new keyword scope is added to
`LAUNCHER_SCOPES` (`launcherQuery.ts`) and `LauncherScopeId`.

### 7.3 Backend contract

`GET /api/v1/search?q=&kinds=&limit=&offset=` (called directly, tenant-scoped, trigram-indexed)
returns one list per kind plus `paging.<kind> = { offset, count, hasMore }`. Hits carry what the
preview and actions need: stations their controller and open-ticket count, controllers their CAD handle
and station, tickets station id / handle / controller / line stop / SLA / reservation, inventory stock
threshold, condition and installed-in station. Paging reaches `MaxOffset` (500).

---

## 8. Frontend Component & Composable Catalog

### Core Composables

- **`useMaintenance()`**: Manages Kanban tickets, SignalR subscription lifecycle, status mutation queues, and offline fallback.
  - `tickets`: Reactive list of maintenance tickets.
  - `updateTicketStatus(id, status)`: Transitions a ticket status with optimistic UI update.
  - `addComment(id, text)`: Appends a comment to a ticket.
- **`useLauncher()`**, **`useLauncherProviders()`**: Open the global launcher and register launcher runners (section 7).
- **`useGlobalContextMenu()`**: Manages application-wide right-click context menu state, viewport bounding, and target entity context data.
- **`useOpsDashboard()`**: The operations dashboard (`/dashboard`): `GET /api/dashboard/summary` (BFF, `server/utils/dashboardSummary.ts`) computes line stops, SLA breaches, unassigned work, the urgency-ranked "needs attention" list, stations with open tickets, the caller's own tickets, controllers not reporting (5 min), spares below minimum and a 7-day opened/resolved trend from the caller's own data; refreshed every 20 s while visible.

### Core Components

- **`InteractiveMapCanvas.vue`**: AutoCAD DXF vector map renderer with zoom/pan, context menus, and clickable anchor pins.
- **`GlobalContextMenu.vue`**: Viewport-clamped context menu providing deep entity navigation and native browser menu pass-through.
- **`TicketMetricsOverview.vue`**: Interactive hero metrics banner with accessible click-to-filter, active rings, and clear toggling.
- **`ui/qr-scanner/QrScanner.vue`**: Camera-based barcode and QR code scanner for mobile floor inspections.
- **`LauncherDialog.vue`** / **`LauncherTrigger.vue`**: The global launcher and the field-like buttons that open it (sidebar, overview).

---

## 9. Global Application Context Menu & Interaction System

The platform provides a unified right-click context menu mounted at the root (`app.vue`) via `GlobalContextMenu.vue` and `useGlobalContextMenu.ts`:

- **Boundary-Aware Clamping**: Dynamically checks window inner width and height, shifting the menu upward or leftward if rendered near viewport edges to prevent clipping.
- **Deep Domain Navigation**:
  - **Go to Machine**: Routes directly to `/dashboard/machines?id=...` with automatic scrolling and search filtering.
  - **Go to Node / Controller**: Routes to `/dashboard/clients?selected=...`.
  - **Go to Owner Team / Person**: Filters incidents by team or assigned engineer (`/dashboard/tickets?team=...`).
  - **Go to Ticket**: Navigates to open tickets or triggers incident creation prefilled with equipment metadata.
  - **Live Telemetry & Diagnostics**: Navigates to `/dashboard/telemetry` for live sensor stream inspection.
  - **Inspect Component Tree**: Opens the Station Component Tree modal directly.
  - **Copy Identifier / Handle**: One-click clipboard copy with animated visual feedback.
- **In-page commands** (`ContextMenuContextData.commands`, built with `listItemContext(kindLabel, item, commands)` in `app/utils/contextMenuActions.ts`): rows of lists without a page of their own carry their row actions, shown first in the menu (destructive ones last, in the danger style), with the kind as the badge. Bound today: machine groups (add sub-group / edit / delete), security-group mappings (enable-disable / copy group / remove) and automation API keys (copy prefix / revoke), alert rules (enable-disable / delete), ticket templates (create ticket / edit), telemetry recipes (open in editor), spare-part policies (edit), delegation rules (delete), technicians (record absence / Teams out-of-office) and machine-group clusters (edit). Commands are left out of "Export Entity Data".
- **Native Browser Pass-Through**:
  - Contains an explicit menu action **"Open Browser Context Menu"** to reveal native browser options.
  - **Shift + Right-Click Bypass**: Holding `Shift` while right-clicking unconditionally opens the native browser menu anywhere in the application.

---

## 10. Dashboard Route Architecture & Interactive Hero Filtering

### 10.1 Descriptive Computer Science Naming (Zero `index.vue`)

To eliminate ambiguous file tabs in development environments, all dashboard pages use clean, descriptive CS names while preserving 100% URL route parity via Nuxt 4 routing and aliases:

- `/dashboard` ➔ `pages/dashboard/overview.vue` (with `alias: ['/dashboard']`)
- `/dashboard/analytics` ➔ `pages/dashboard/analytics.vue`
- `/dashboard/clients` ➔ `pages/dashboard/clients/index.vue`
- `/dashboard/telemetry` ➔ `pages/dashboard/telemetry/stream.vue` (with `alias: ['/dashboard/telemetry']`)
- `/dashboard/admin` ➔ `pages/dashboard/admin/system-settings.vue` (with `alias: ['/dashboard/admin']`)

### 10.1.1 Entity pages (every entity has a URL of its own)

A list page shows many entities; one entity is always opened on its own route, never only in a drawer or an expanded card. A slide-out may stay as a quick view for triage, but it links to the page ("Open page").

| Entity | Route | Accepts | Tabs (`?tab=`) |
| --- | --- | --- | --- |
| Station / machine | `/dashboard/machines/<ref>` (`machines/[id].vue`) | id, custom identifier, name, floor-plan handle | overview, tickets, hardware, twin, coverage, lifecycle |
| Client PC / controller | `/dashboard/clients/<ref>` (`clients/[id].vue`) | id, hostname | overview, agent, software, commands |
| Organisation | `/dashboard/organizations/<ref>` | id, slug | – |
| Task | `/dashboard/tasks/<ref>` | id, task key | – (fields, description with mentions, blockers, linked tickets, comments; the board's overview is `/dashboard/tasks/overview`) |
| Lua script | `/dashboard/scripts/<id>` | id | – |
| Ticket template (error definition) | `/dashboard/tickets/templates/<ref>` | id, error code | – (definition, scope, PLC state, version history) |
| Alert rule | `/dashboard/analytics/alert-rules/<id>` | id | – (definition and the rule's own alerts, asked for with `?ruleId=`: its latest 200, however busy other rules are) |
| Issued certificate | `/dashboard/admin/pki/certificates/<ref>` | id, thumbprint | – (subject, validity, chain, revocation, binding) |
| Supplier (parts catalogue) | `/dashboard/inventory/suppliers/<id>` | id (catalogue key) | – (contact, lead time, notes; edit and delete with ComponentManagement, shared suppliers by platform-wide roles only) |
| Ticket, inventory item, user, machine group, personnel group | `/dashboard/<list>/<id>` | id | – |

- Screens without an entity list of their own: Lua access requests (`/dashboard/scripts/access-requests`, tabs `mine` / `approvals`; the sidebar entry counts what awaits the viewer) and agent plugins (`/dashboard/plugins`: registered packages with their declared confinement, the inspect-then-register flow, and the push to chosen client PCs with a per-target result of queued / delivered, "installed" only from the agent's own report). `/dashboard/analytics/alert-rules` and `/dashboard/admin/pki/certificates` only redirect to the list that holds them, so the breadcrumb of a detail page leads somewhere.
- Administration pages decide access in the browser (`usePageAccess`): a role without the right sees a notice, not a page whose requests answer 403. The role catalogue is `shared/roles.ts`; `app/utils/roles.ts` re-exports it.
- Links are built in one place, `app/utils/entityLinks.ts` (`buildEntityLink`, `machinePath`, `controllerPath`), used by the context menu, the launcher, `EntityLink.vue` and the cross-links of the pages.
- The query links that used to open a station or controller inside its list (`/dashboard/machines?id=|tree=|decommission=`, `/dashboard/clients?selected=|hostname=`) are redirected by the list pages (`machinesRedirect`, `clientsRedirect` in `app/utils/deepLinkQueries.ts`).
- Each detail page registers its entity's name with `usePageBreadcrumb`, which names the last level of the layout's breadcrumb (the only breadcrumb of a page) and sets the document title. The sidebar keeps the list's entry active on its detail routes (`activeNavLink`).
- Shared layout pieces live in `app/components/common/`: `PageHeader`, `PageTabs` (with `useTabQuery`), `DetailLayout` (main column plus facts rail), `PageSection`, `PropertyList`, `DataTable` (sortable, grouped, stacks into rows below 640 px), `StatusBadge`, `EntityLink`, `EmptyState`, `PageState` (not found / no access / error) and `Timeline`. Their props are documented at the top of each file.

### 10.1.1a Labels, dates and access-denied states (one place each)

- **Dates**: pages and components format instants with `app/utils/dateFormat.ts` only: `formatDate` (`2026-11-22`), `formatDateTime` (`2026-11-22 17:34`, `seconds` adds `:ss`), `formatTime` (`17:34`), `formatCalendarDate` for a calendar date without time of day (an absence's last day: the value's own date part, never shifted by the viewer's zone) and `relativeTimeLabel` where a page shows "5 min ago". Viewer's time zone, 24-hour clock, one date order. A day with its weekday (day headings and buckets: the Operations greeting, the ticket trend table, the escalation heat map) is `formatDayLabel` (`Thu 2026-11-26`); the kiosk's times go through `formatDateTime` too. Date entry uses `components/base/DatePicker.vue` (shows ISO, never a native `type="date"` input, whose order follows the browser locale); the shared `Calendar` and `RangeCalendar` start the week on Monday. Not through it, on purpose: chart axes and tooltips and the shop-floor terminal's wall clock. `DateFormat.test.ts` fails when another page or component calls `toLocaleDateString`, `toLocaleTimeString` or a date's `toLocaleString`.
- **Counts**: `countLabel(n, noun, plural?)` from `utils/plural.ts` (`1 ticket`, `3 tickets`); never "ticket(s)".
- **Roles**: `roleLabel()` / `ROLE_LABELS` from `shared/roles.ts` (also through `RoleBadge`); never print the stored identifier.
- **Enum values**: an enum that has a label map keeps it next to its other rules (`ticketStatus` in `utils/stationStatus.ts`, task status in `utils/taskTracking.ts`, `HANDOVER_LABELS` / `handoverLabel` and `escalationActorLabel` in `utils/escalationMatrix.ts`). Every other backend identifier goes through `enumLabel()` in `utils/enumLabels.ts`: sentence case, known acronyms kept (`CncMachining` reads "CNC machining", `UiExtension` "UI extension"); a value that is not an identifier passes through unchanged. Do not add local "split at capitals" helpers or string maps in components.
- **Ids without a name**: show `shortId()` (`utils/entityLinks.ts`, `de30de30…`) under a label that says "id", with the full value as tooltip. Never invent a name or a placeholder value ("Local IPC"). Pickers (`SearchableTargetCombobox`, `MachineSearchCombobox`) show names and labelled attributes (role, machine type), never the record id, user id or organisation slug of an option; derived context of a picked record (a station's controller, machine type and line) is read-only text from that record, not a free-text input.
- **Access denied**: a page whose role check is known in the browser uses `usePageAccess` and `PageState kind="forbidden"`. A page that learns it from the API maps the failure with `pageLoadFailure()` / `isAccessRefused()` (`utils/fetchError.ts`): 401 / 403 is `forbidden` with a sentence naming the roles (an `RBAC_TOOLTIPS` entry built from `POLICY_ROLES`), anything else `error`; the page body (editors, defaults, actions) is replaced, never shown with a bare "Forbidden". Content that may be read but not changed shows `components/common/ReadOnlyNotice.vue` above it and locks its actions with `RbacButton` (same reason as tooltip).
- **Shared rows (no organisation)**: whether the viewer may change a plant-data row (a ticket with its comments, attachments, escalation, hand-over and task links; an inventory item; a station and its editors; a client PC) is decided in one place, `rowChangeRefusal(row, plantWideAccess, kind)` in `utils/tenantRows.ts` (through `useRowWriteAccess().refusal(row, kind)` in components): a row without a real organisation (null, empty, missing, or a legacy stand-in) is read-only for everyone without plant-wide access, as the backend's `TenantWriteScope.EnsureMayChange` answers 403. It returns the sentence for `ReadOnlyNotice` and the locked controls' tooltip, or null. Mappers keep the field with `organizationIdOf(raw)`; a row that lacks it counts as shared (fail closed). Rows of other organisations never reach a tenant. Role checks (who may edit at all) stay with the page; the task board keeps `taskReadOnlyReason` (tasks may still be commented).
- **Connectivity**: `components/layout/ConnectivityBanner.vue` (dashboard layout) shows offline, an interrupted live connection and "Reconnected"; its state is `composables/useConnectivity.ts` (browser online flag, `setLiveConnectionState` from the SignalR provider). A list page registers its reload with `onReconnectRefresh(fn)`; `plugins/chunk-error-offline.client.ts` names a page whose chunk could not load offline. Wording: `utils/connectivity.ts`.
- **Phone width**: header action rows wrap (`flex-wrap`); the layout breadcrumb collapses to a back arrow plus the current level below `sm` (`components/base/BreadcrumbCustom.vue`); a `SegmentedControl` with long labels takes `compactOnPhone` (icons below `sm`, label kept as screen-reader text and tooltip); a hand-written table stacks its rows below 640 px the way `DataTable` does.
- **Feedback**: every write ends in a toast (`toast.success` naming the record, `toast.error` with the server's message) besides any inline error next to a field. The toaster's placement and theme are fixed in one place (section 13.1).
- **Confirmations**: never the browser's `confirm()`, `alert()` or `prompt()` (`NativeDialogsAndLabels.test.ts` fails on one). A button that asks first opens `components/common/ConfirmActionDialog.vue` (title names the object; red confirm only for deletes and removals, `confirm-variant="default"` otherwise). Code that needs the answer in the middle of a function or a route guard awaits `useConfirmDialog().ask({ title, description, confirmLabel, variant })` and renders one `ConfirmActionDialog` bound to it.
- **Accessible names**: every icon-only button has an `aria-label`; an input or checkbox without a wrapping or `for` label gets the visible label's text as `aria-label`. An icon-only link is `Button as-child` around the `NuxtLink`, not a button inside a link. `AccessibleNames.test.ts` checks the administration pages.

### 10.1.2 User text with entity references (mentions)

Task descriptions and comments carry mentions as tokens `@[label](kind:id)` (API reference 1.16). They are shown with `components/tasks/MentionText.vue`, which renders the segments of `utils/taskMentions.ts` as text nodes and components: never `v-html` on user text. A resolved mention becomes `MentionChip` (kind icon, the server's current name, a link built from `entityLinks.ts`, a right-click menu through `v-ctx` with *Show tasks mentioning this*); a token the server did not resolve stays muted text without a link; code spans are literal. Editors use `MentionTextarea.vue` (the `@` picker). Other user text that refers to entities should follow the same split: parse in a Vue-free util, render nodes.

### 10.1.3 Live lists from hub events that carry ids only

An event that only names what changed (`TaskBoardChanged`) is subscribed through a composable (`useTaskBoardLive`) that collects a burst in a fixed window (`utils/taskBoardLive.ts`) and hands over one batch; the page re-reads the named records once each, and reloads the list once when the batch is large. A form the user is editing is never refilled from a live update.

### 10.2 Interactive Hero Metrics Filtering (`TicketMetricsOverview.vue`)

- Incident metric cards (Total Open, Critical, Pending Parts, Overdue SLA, Resolved, SLA Health) serve as accessible toggle buttons (`role="button"`, `tabindex="0"`, Enter/Space keybindings).
- Clicking applies the corresponding filter with an active colored ring (`ring-2 ring-indigo-500`, `ring-rose-500`, etc.) and slight elevation.
- Clicking an active card toggles the filter off.
- An active filter chip bar renders below the cards displaying matched incident counts and a direct "Clear Filter" button.

### 10.3 Intuitive Page Header Click-to-Reset Actions

Clicking any page header title or icon block across dashboard views (`tickets.vue`, `machines.vue`, `clients.vue`, `analytics.vue`, `map.vue`, `stream.vue`) acts as an intuitive reset action:

- Clears active search queries and filter chips.
- Cleans URL query parameters (e.g. `?id=...`, `?selected=...`).
- Restores default view modes (e.g. list, grid).
- Triggers fresh live data fetching and SignalR re-synchronization.

---

## 11. 4-Tier Navigation Hierarchy & Dedicated OT Workspaces

To ensure intuitive discoverability and eliminate modal popup congestion, the platform organizes its frontend navigation into four explicit operational tiers:

```text
┌────────────────────────────────────────────────────────────────────────────────────────┐
│                               4-TIER SIDEBAR NAVIGATION                                │
├────────────────────────────┬───────────────────────┬─────────────┬─────────────────────┤
│         MANAGEMENT         │          DATA         │ MAINTENANCE │       SETTINGS      │
├────────────────────────────┼───────────────────────┼─────────────┼─────────────────────┤
│ * Dashboard                │ * Live Telemetry      │ * Tickets   │ * Users & Roles     │
│ * Inventory                │ * Fleet Analytics     │             │ * Organizations     │
│ * Machines                 │ * Telemetry Templates │             │ * Security Groups   │
│ * Machine Groups           │ * Telemetry Config    │             │ * System Governance │
│ * Client PCs               │                       │             │ * Identity Studio   │
│ * Plant Map                │                       │             │                     │
│ * Lua Automation           │                       │             │                     │
│ * Template & Recipe Studio │                       │             │                     │
├────────────────────────────┴───────────────────────┴─────────────┴─────────────────────┤
│ Sidebar footer: * User Settings   * Help & Support                                     │
│ Items are hidden when their module is disabled or the RBAC capability is missing       │
└────────────────────────────────────────────────────────────────────────────────────────┘
```

### 11.1 Dedicated Delegations & Roster Workspace (`/dashboard/delegations`)

Elevated from an overburdened modal into a first-class responsive workspace:

- **Shift Attendance Tab**: Live clock-in tracking, absence registration (Sick, Vacation, Training), designated backup support, and Microsoft Teams Out-of-Office (OOO) status synchronization.
- **Technician Dedication Tab**: Declarative assignment rules mapping technicians to specific Machine Technologies (Milling, Screwing, AOI), Line Envelopes, or individual machines, guarded by multi-tier RBAC authority tiers (`Self`, `Shift Leader`, `Group Leader`, `Manager`).
- **Machine Group Clusters Tab**: Recursive clustering of factory automation cells and technology groups.
- **Live Role Simulator Bar**: Integrated persona bar (`DEMO_PERSONAS`) enabling instant verification of role-based governance policies.

### 11.2 Dedicated Machine Groups & Factory Hierarchy (`/dashboard/machine-groups`)

Dedicated workspace for managing production envelopes:

- **Hierarchy Tree Explorer**: Multi-level tree visualizing Plant Level &rarr; Production Lines &rarr; Automation Cells &rarr; Workstations.
- **Technology Clusters A through X**: Real-time assignment of equipment specializations (Optical Inspection, Screwing, Soldering, Milling, Pressing, Manipulators).
- **Engineering Ownership**: Dedicated lead engineer metadata, operational descriptions, and line capacity notes.
- **Full CRUD Lifecycle**: Integrated with `/api/machine-groups` REST endpoints for real-time creation, editing, and reparenting.

---

## 12. Global Search

Replaced by the launcher, section 7 (keyword scopes instead of tag prefixes, runners instead of the
search registry).

---

## 13. Enterprise Notification Center, Optimistic UI & Unified Audit Trail

### 13.1 Notification Center Popover & Toast Overlay

- **`NotificationCenterPopover.vue`**: Mounted in the top header, displaying unread badges, multi-source alerts (machine alarms, ticket escalations, Copia Git staging, system policies), and one-click "Mark All as Read" actions.
- **Toasts**: one `vue-sonner` toaster, mounted in `app/app.vue` through `components/ui/sonner/Sonner.vue`. It sits at the bottom right (16 px from the edges; on a phone across the bottom, above the safe area), where it covers neither the page header's actions nor the header of an open sheet, and it follows the colour mode (`data-sonner-theme` is `dark` in dark mode). Pages do not mount their own toaster or pass another position.
- **Out-of-App Web Notifications**: Subscribes to HTML5 / Android Web Notification API for critical line-stop alarms when the browser tab is backgrounded.

### 13.2 Optimistic Actions with Rollback (`runOptimisticAction`)

- Industrial operations (e.g. ticket reservation, status change, equipment transfer) update the Vue reactive state immediately.
- If the asynchronous network request fails or is rejected by backend RBAC:
  1. Executes the provided `rollbackFn()` to restore previous state.
  2. Surfaces a high-priority error toast alerting the operator.
  3. Dispatches a system audit notification detailing the rollback reason.

### 13.3 Unified Audit Log Visualizer (`AuditLogsVisualizer.vue`)

- Integrated into `/dashboard/analytics` under the "Audit Logs" tab.
- Ingests and renders unified audit records spanning tickets, machines, inventory stock movements, policy changes, and machine PLC auto-closures.
- Provides search, entity filtering, severity badges, and an interactive cryptographic diff viewer displaying full JSON payloads.
