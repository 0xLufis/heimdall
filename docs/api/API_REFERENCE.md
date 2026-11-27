# Heimdall API & Interface Reference

This document provides the reference manual for all interfaces exposed by Heimdall:

1. **REST Web API** (`HTTP/JSON`)
2. **MQTT Telemetry Ingestion** (`MQTT 5 + Protobuf`, embedded broker)
3. **SignalR WebSocket Maintenance Hub** (`/hubs/maintenance`)
4. **Data Transfer Objects (DTOs)**
5. **OPC UA Server & Gateway Interface** (`opc.tcp://`)

---

## 1. REST Web API (`/api/v1/`)

The REST Web API is hosted on port `5099` (HTTP; dev also `5001`; `5001` in `docker-compose.prod.yml`). Browsers call it on the web app's own origin, `/api/v1/*`: through the reverse proxy's `/api/v1/` route, or, when only the frontend container is published (and in `nuxi dev`), through Nitro's pass-through (`server/api/v1/[...path].ts`), which forwards the browser's cookie and headers unchanged and adds no credential (`docs/guide/PRODUCTION_AND_STAGING_GUIDE.md` 4.4). The web app's client entry point is `app/utils/apiV1.ts`. The remaining BFF routes (`/api/*` without `v1`) are listed in `docs/architecture/FRONTEND_AND_PWA.md` 1.2.

### 1.1 Authentication & Tenant Context

All non-public endpoints require session authentication:

* `Authorization: Bearer <session_token>`, or the Better-Auth session cookie (`better-auth.session_token`, on HTTPS deployments `__Secure-better-auth.session_token`; the SignalR hub also takes `access_token`)

The organisation is the session's active organisation (the backend reads it from `auth.session` and honours it only while the user is a member). A client `X-Organization-Id` header is not read by any endpoint, and the BFF sends none (its calls carry the session bearer only).

**Cross-site requests (CSRF).** The browser may call `/api/v1` and `/hubs` directly with the session cookie, so the backend checks where such a request comes from (`Security/CrossSiteRequestGuard.cs`):

* Guarded: unsafe methods (anything but `GET`, `HEAD`, `OPTIONS`, `TRACE`) and every `/hubs/*` request (the WebSocket upgrade, SSE and long polling are `GET`s), when they carry the session cookie, or (dev builds, Development / Test) when they carry no credentials and run as the dev administrator.
* Accepted when `Sec-Fetch-Site: same-origin`, or when `Origin` (without one, the origin of `Referer`) is the backend's own origin or an allowed origin. Own origin: the request's scheme and `Host`, or `X-Forwarded-Proto` / `X-Forwarded-Host` (right-most value) when the peer is listed in `RateLimiting:TrustedProxies`. Allowed origins: `ALLOWED_ORIGINS`, or in dev builds with dev features the local dev servers (`http://localhost:3000`, `:5099`, `:5173` and their `127.0.0.1` forms), the same list as CORS.
* Refused with `403` and `ApiError` `CrossSiteRequestRejected` (3017; `details` says why): another origin, `Origin: null`, `Sec-Fetch-Site: none` without a matching `Origin`, and a cookie-authenticated unsafe request with none of `Sec-Fetch-Site`, `Origin`, `Referer`.
* Which credential counts is decided after authentication, from what actually authenticated the request, not from the headers present. Exempt: a session authenticated by a bearer token without the cookie (the BFF), requests whose `Authorization`, `X-Api-Key` or `X-Extension-Key` is left to the endpoint's own scheme (automation keys; a page cannot send these headers cross-origin without a CORS preflight, which only allowed origins pass), and requests without the cookie (agent key, BFF service key, webhook signatures, anonymous endpoints). Not exempt: a request the session cookie authenticated stays a cookie request whatever `Authorization`, `X-Api-Key` or `X-Extension-Key` it adds (the cookie is read first). The dev administrator and hub `GET`s with no `Sec-Fetch-Site`, `Origin` or `Referer` at all (curl, tests, the .NET SignalR client) pass. A browser request running as the dev administrator is accepted only from an allowed origin: `same-origin` and the own origin do not count for it (DNS rebinding). That includes a request whose credential does not resolve (`Authorization: x`, an unknown bearer token, a forged `better-auth.session_token` cookie, a non-`hmd_` `X-Api-Key`): the dev builds run it as the dev administrator, so it gets the dev-administrator rule.

**Disabled modules.** An endpoint of a disabled platform module (docs/MODULE_ARCHITECTURE.md section 4D: ticketing, inventory, telemetry controllers) answers every caller `503` with `ApiError` `ModuleDisabled` (5004), message `Service Unavailable: Module '<module>' is currently disabled on this instance.` and the module in `details`, before authentication.

**Error codes** (`ApiError.code` / `codeName`, `src/shared/Heimdall.Contracts/Errors/ErrorCode.cs`): input 1000-1999, entities 2000-2999 (among them `ConcurrencyConflict` 2011 with 412 for a stale `If-Match`, `TicketNotEscalated` 2012 and `ClosingNoteRequired` 2013), security 3000-3999 (among them `RateLimited` 3016 with 429, `CrossSiteRequestRejected` 3017 with 403), drivers 4000-4999, system 5000-5999 (`ModuleDisabled` 5004 with 503).

**BFF routes (`/api/*` on Nuxt)** are deny-by-default (`server/middleware/03.apiAuth.ts`): every route needs a signed-in session (401 otherwise) except the listed public prefixes, each with its own authentication or a reason to be open: `/api/auth/*` (Better-Auth itself, SSO status; the SSO simulation is dev-only), `/api/health`, `/api/ready` (probes), `/api/terminal/*` (station kiosk, workstation authentication), `/api/v1/*` (the backend's API: passed through with the browser's own credentials, the backend authenticates; the BFF routes under it authenticate differently: `/api/v1/automation/*` forwards only the presented automation key as `X-Api-Key` to the backend's `/api/v1/automation/security-groups/*`, `docs` is a static description; `/api/v1/certificatemanagement/crl` and `/api/v1/certificatemanagement/ocsp[/{base64}]`, the Heimdall CA's public CRL and OCSP responder, are forwarded without caller credentials so certificates issued with `HEIMDALL_PKI_PUBLIC_URL` = the web origin resolve them), `/api/ad-mock/*` (dev builds only, 403 there unless dev features are on; a production build has neither the routes nor the exceptions, Security & Compliance 3.5). Routes add policy checks on top (`requirePolicy`, same role sets as the backend): `ComponentManagement` for BFF inventory writes and the parts-catalogue routes still in the BFF (asset template create / patch, spare-part policies; the backend's `/api/v1/parts-catalogue`); `EndpointConfigManagement` for telemetry metric writes; `FunctionalSettingsManagement` for `POST/PUT /api/tickets/templates` and `POST /api/tickets/templates/import` (error templates, stored by the backend's `/api/v1/ticket-templates`). Security-group mappings and automation API keys are called on the backend directly (`/api/v1/SecurityGroupMapping`, `/api/v1/automation-api-keys`). Personal data routes (`/api/user/mfa/*`) act on the session user only; `POST /api/integrations/teams/ooo` changes another person's status only with `DelegationManagement`. Every BFF call to the backend sends the caller's session bearer (`backendAuthHeaders`), never the raw cookie jar or a tenant header.

**BFF errors.** Every BFF route that calls the backend fails the same way (`server/utils/backendError.ts`): an h3 error whose `statusCode` is the backend's for a `4xx` and for its deliberate `503` (a feature not configured, e.g. no command-signing key) (its `ApiError.message` or ProblemDetails `detail` / `title` as `statusMessage`, its body as `data`, `Retry-After` kept on a `429`), `504` when the backend has not answered within 10 s (`BACKEND_FETCH_TIMEOUT_MS`; the streaming proxies apply it to bodiless reads only, counted until the response headers arrive, so large downloads are not cut; proxied writes, whose wait includes the upload, and `/hubs/*` long-polling have no limit), and `502` when it is unreachable or fails with another `5xx`. The station kiosk's poll reads give up after 8 s (`KIOSK_POLL_TIMEOUT_MS`), ticket attachment uploads after 30 s. Calls that keep their own outcome on purpose: the ticket and comment reads answer from the decoration cache while the backend is unreachable (`backendAvailable: false`), the kiosk routes say a ticket "may have been created" after a timeout (idempotency key), workstation certificate checks and the admin-role delegation read fail closed. The pass-throughs (`/api/v1/**`, `/hubs/**`, and the BFF routes built on `proxyToBackend`) stream a backend response, refusals included, unchanged, and throw the same `400` / `502` / `504` for their own failures. The web app reads both this shape and an ASP.NET ProblemDetails body (`app/utils/fetchError.ts`, `fetchErrorMessage`). No BFF route answers `200` with `{ success: false }` for a backend refusal, answers a refusal as "nothing configured" (`/api/telemetry/{config,templates}`, `systemSettingJson.ts`) or from its cache, and none says a write succeeded before the backend accepted it (`POST /api/tickets/{id}/reserve` and `/qr-pickup` await `POST /api/v1/tickets/{id}/reserve|qr-pickup` and answer the backend's ticket).

BFF routes without a caller were removed rather than kept "for later": thin duplicates of the former generic `/api/proxy/v1/*` (`/api/analytics/kpis`, `/api/components/*`, `/api/delegations/*`, `/api/pki/validate-endpoint`), the device-enrolment demo `/api/pki/enroll-device` (computer certificates come from `POST /api/pki/certificates`, the backend's `certificatemanagement/issue`), fixture-store routes the UI never called (the former BFF `/api/skills/user*`; skills are now a backend pass-through, `/api/inventory/tags`, `/api/inventory/spare-parts/report`, `/api/inventory/tree` (only the never-mounted `InventoryTreeTable.vue` called it), `/api/tickets/templates/export-tcdut`: the templates page builds the `.TcDUT` in the browser), the unused ticket setting (`/api/tickets/settings`, `autoAssignTickets` was read nowhere), the BFF-local Copia demo pipeline (`/api/integrations/copia/{commit-runtime,extract-config,notify-pending}`; the backend owns `/api/v1/copia/*`), and (review ssr-bff 4.6, 2026-11-25) `POST /api/activedirectory/reconcile`, `GET /api/analytics/audit-logs` (it assembled an "audit trail" from the BFF's in-memory caches), `POST /api/infra/alerts/evaluate` (with the BFF-only infrastructure tickets it filed), `POST /api/inventory/catalogue/import`, `/api/inventory/filter`, `GET /api/inventory/templates/{id}/instances`, `GET /api/machines/{id}/model/info`, `POST /api/pki/validate`, `POST /api/security-groups/api-keys/test`, `POST /api/security-groups/sync-orgs`, `/api/skills/*`, the BFF duplicates the app only reached as a retry after a failed `/api/proxy/v1` call (`/api/pki/root-ca`, `POST /api/pki/root-ca/import`, `/api/pki/ou-rules[/{id}]`, `POST /api/pki/sync-ou-certificates`, `POST /api/activedirectory/{preview-import,import-hosts}`; the app now calls the proxy once), the personal Copia key (`/api/user/copia-key`, kept in BFF memory, read only by `POST /api/integrations/copia/sync`, which nothing called; the settings card that stored it is gone too) with `/api/integrations/copia/{sync,pending-syncs}` and `POST /api/tickets/{id}/{auto-close,retract}` (the backend's `/api/v1/tickets/{id}/auto-close` and `retract`, which the fleet simulator calls, stay) and the BFF-local `POST /api/v1/automation/security-groups/sync` (now a forward of the backend's `POST /api/v1/automation/security-groups/sync`, section 1.12: `{ userId | email, groupIdentifiers[] (≤ 500), ticketId? }`, only the presented key as `X-Api-Key`; listed in the automation `docs`). Kept on purpose: `GET /api/v1/automation/security-groups/docs`, the static description ticketing integrators read (public, like the automation routes it describes).

**BFF routes replaced by direct `/api/v1` calls (Stage 2 of review ssr-bff, 2026-11-26).** The browser calls the backend for these; the BFF routes were deleted (the backend enforces the same policies, tenancy and module gates, and the checks only the BFF made were moved into the backend first, Security & Compliance section 12): `/api/proxy/*` (the generic proxy), `/api/v1/lua/*`, `/api/v1/templates/*`, `/api/activedirectory/ous[/approve]`, `/api/analytics/{fleet-stations,fleet-summary,trends}`, `/api/telemetry/station-kpis` (`/api/v1/analytics/station-kpis`), `/api/diagnostics/crash-reports` (`/api/v1/DiagnosticSnapshot/crash-reports`), `/api/search`, `/api/escalations/*`, `/api/tasks/*`, `/api/integrations/task-trackers[/*]` (not the webhooks), `/api/tickets/{id}/task-links/*`, `/api/tickets/stoppage-stats`, `/api/tickets/{id}/service-logs`, `GET /api/tickets/{id}/attachments/{fileId}`, `/api/machines/{id}/{model,component-telemetry[/bindings],service-logs,status,decommission}` (`/api/v1/machine/...`; status is a `PUT` there), `/api/personnel/groups/*` (`/api/v1/Delegation/groups/*`), `/api/dedications/*` (`/api/v1/Delegation/dedications/*`, coverage = `/api/v1/Delegation/resolve/{machineId}`), `/api/technicians/*` (`/api/v1/Technician/*`), `DELETE /api/machine-groups/{id}`, `/api/inventory/suppliers*` (`/api/v1/parts-catalogue/suppliers`), `DELETE /api/inventory/templates/{id}`, `/api/inventory/lookup` and `DELETE /api/inventory/spare-parts/policies/{id}` (no caller), `/api/security-groups/{mappings,api-keys}/*`, `/api/clients/{id}/{commands,metrics}` (`/api/v1/AgentCommand/{id}`, `/api/v1/ClientPc/{id}/metrics`), `GET`/`DELETE /api/tickets/templates[/{id}]`, `.../versions`, `.../catalog`, `/api/system/admin-role-delegation` (`/api/v1/systemsettings/admin-role-delegation/effective`), `/api/pki/{ca,certificates (GET),trust-store (GET),trust-store/{id}/*,trust-bundle[/push],ca/complete}` (`/api/v1/certificatemanagement/...`). `/hubs/*` on the web origin is the same pass-through as `/api/v1` (the browser's cookie, no bearer).

---

### 1.2 Production Stations (`/api/v1/stations`)

#### `GET /api/v1/stations`

Retrieves a paginated list of manufacturing stations in the active tenant organization.

* **Query Parameters**:
  * `page` (`int`, default: `1`): Page index.
  * `pageSize` (`int`, default: `25`): Maximum records per page.
  * `search` (`string`, optional): Filters by station name or custom identifier.
* **Response `200 OK`**:

```json
{
  "items": [
    {
      "id": "c39a82e4-180b-48c4-912f-2d6e3bf8e801",
      "name": "Line 01 - Body Assembly Alpha - Station 10",
      "customIdentifier": "LINE-01-OP10",
      "pinnedObjectHandle": "5A1F",
      "primaryControllerId": "e14b99f2-2b63-4c91-923a-59b43d2c1102",
      "primaryControllerHostname": "ROBOT-CELL-01",
      "isOnline": true,
      "alertCount": 0
    }
  ],
  "totalCount": 1,
  "page": 1,
  "pageSize": 25
}
```

#### `GET /api/v1/stations/{id}`

Retrieves detailed metadata, controller associations, and equipment interconnects for a specific station.

* **Response `200 OK`**:

```json
{
  "id": "c39a82e4-180b-48c4-912f-2d6e3bf8e801",
  "name": "Line 01 - Body Assembly Alpha - Station 10",
  "customIdentifier": "LINE-01-OP10",
  "pinnedObjectHandle": "5A1F",
  "organizationId": "Production Floor A",
  "controllers": [
    {
      "clientPcId": "e14b99f2-2b63-4c91-923a-59b43d2c1102",
      "hostname": "ROBOT-CELL-01",
      "ipAddress": "192.168.1.101",
      "controlRole": "Primary",
      "isPrimary": true,
      "lastOnline": "2026-09-03T18:50:00Z"
    }
  ],
  "interconnects": [
    {
      "id": "7b2e3f4a-5c6d-7e8f-9a0b-1c2d3e4f5a6b",
      "targetControllerHostname": "DISPENSER-CELL-01",
      "protocol": "EtherCAT",
      "channelInfo": "Port 1 -> Slave 04 (EK1100)"
    }
  ]
}
```

---

### 1.3 Industrial Controllers (`/api/v1/ClientPc`, `/api/v1/AgentCommand`)

Edge controllers are client PCs: `GET /api/v1/ClientPc` lists them, and they are registered and edited under
`/api/v1/ClientPc` (below). Commands for an agent are queued per type, each by its own endpoint:
`POST /api/v1/AgentCommand/{clientPcId}/update-config`, `/file-check` and `/plugin-control` (below and section 1.11),
plugin installs with `POST /api/v1/plugin/{id}/push/agent/{clientPcId}` (section 1.11), the fleet master policy with
`POST /api/v1/SystemSettings/push-agent-master-policy` and the trust bundle with
`POST /api/v1/certificatemanagement/trust-bundle/push`; `GET /api/v1/AgentCommand/{clientPcId}` lists a client PC's
commands and their outcome. **The backend signs every command itself** over its envelope (type, target machine
identifier, payload, issue time, expiry, nonce; `architecture/SECURITY_AND_COMPLIANCE.md` section 4): no request
carries a signature, and a caller cannot supply one. A queued command answers `200 { message }`; `404` for an unknown
client PC or one of another organisation, `403` (`AccessDenied`) for a client PC without an organisation unless the
caller has `SystemAdministration` (tenants get `404` as before; platform-wide roles such as the plant director get `403`),
`409` when it never reported a machine identifier, `503` without a signing key. The same rule holds for
`POST /api/v1/ClientPc/{id}/snapshot` (`403`), plugin pushes (`404`, the machine push skips such PCs) and
`GET /api/v1/ClientPc/{id}/remote-access` (`403`), which the dashboard and the remote-desktop gateway open sessions from
(`architecture/SECURITY_AND_COMPLIANCE.md` section 9.1a).

#### `POST /api/v1/AgentCommand/{clientPcId}/plugin-control`

`EndpointConfigManagement`. Queues a signed `PLUGIN_CONTROL` for one plugin of the agent:
`{ pluginId, operation, enabled?, configuration?, actionName?, arguments? }` with `operation` one of `start`, `stop`,
`restart`, `rollback`, `configure` (`enabled` and / or `configuration`, validated by the agent against the plugin's
schema) or `action` (`actionName` required, e.g. the kiosk browser's `reload` or `navigate`). `400` when `pluginId` or
`operation` is missing or the operation is unknown. The agent reports the outcome (`AgentCommand` events; the command
becomes `completed` or `failed` in the list, section 1.11).

BFF: `POST /api/clients/{clientPcId}/plugin-control` (`EndpointConfigManagement`, checked by the BFF too) forwards it as
the caller. It checks the client PC id (a GUID), the plugin id (the agent's id rule) and the operation, and forwards
only the fields that operation uses (`enabled` / `configuration` for `configure`, `actionName` / `arguments` for
`action`); `400` before any backend call otherwise. Backend refusals keep their status and text. The answer is
`{ message }`; the command is followed in `GET /api/clients/{clientPcId}/commands` (summary `Plugin <id>: <operation>`).
The client PC page (Software, Plugins) calls it.

#### `GET /api/v1/ClientPc`

The client PCs visible to the caller (tenant-scoped), as `ClientPcDto`: `id`, `name`, `hostname`, `organizationId` (`null`
for a PC without an organisation, which every organisation sees; earlier versions sent the placeholder `Heimdall Root`),
`macAddress`, `machineIdentifier`, `lastSeen` (receive time of its latest report), `machines`, `inventoryItems`,
`freeDiskSpace`, `systemMetadata`, `resourceAverages` and `agentClockOffsetSeconds`: how far the agent's clock is off the
backend's in whole seconds (receive time minus the time in its latest live report; positive: the agent is behind). Beyond
300 either way the agent rejects signed commands (issued in the future, or expired by its clock). It is kept in memory by
the backend process that ingests the PC's reports: `null` until that process received a live report of the PC. The list
is ordered by `hostname` (case-insensitive; PCs without one last), then `id`: several PCs can share a host name.

#### `GET /api/v1/ClientPc/{id}/metrics?from=&to=&resolution=auto|minute`

The client PC's resource history from the per-minute rows its agent's system reports are aggregated into (same access as
the client PC: tenant-scoped, `404` outside the caller's organization). Window `from` (inclusive) to `to` (exclusive),
default the last 24 hours; `400` when `from` is not earlier than `to` or `resolution` is unknown. `auto` (default) returns
at most 500 points, longer windows bucketed to 5 min, 15 min, 1 h, 6 h or 1 d; `minute` returns minutes up to 7 days
(longer windows are bucketed like `auto`).

* **Response `200 OK`**: `{ controllerId, from, to, retentionDays, resolutionSeconds, points: [{ t, cpuPercent, memoryPercent, diskFreeBytes, samples }] }`,
  oldest first. `retentionDays` is `ClientPc:MetricHistoryRetentionDays` (default 30); `from` is the requested start moved
  up to now minus `retentionDays` (older minutes are deleted, so they are not minutes without a report) and to at most
  90 days before `to`. Minutes or buckets without a report are absent; a value the agent did not report is `null`.

#### `POST /api/v1/ClientPc/{id}/snapshot`

Triggers an immediate, immutable diagnostic snapshot capture for an edge IPC controller. Dispatches a signed `TRIGGER_DIAGNOSTIC_SNAPSHOT` command, seals the captured JSON payload with a SHA-256 cryptographic digest, and logs a non-repudiable audit event.

* **Response `200 OK`**:

```json
{
  "id": "7b1c3d4e-5f6a-7b8c-9d0e-1f2a3b4c5d6e",
  "clientPcId": "e14b99f2-2b63-4c91-923a-59b43d2c1102",
  "hostname": "IPC-L01-01",
  "machineIdentifier": "LINE-01-OP10",
  "capturedByUserId": "usr-admin-01",
  "capturedByUserName": "Admin User",
  "capturedAtUtc": "2026-09-13T22:30:00Z",
  "payloadHashSha256": "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
  "payloadSizeBytes": 14258,
  "snapshotPayloadJson": "{ ... }"
}
```

#### `GET /api/v1/ClientPc/{id}/snapshots`

Retrieves historical diagnostic snapshots for an IPC node, ordered newest first.

* **Response `200 OK`**: Returns array of `DiagnosticSnapshotSummaryDto`.

#### `GET /api/v1/ClientPc/{id}/agent-events?source=&take=50&before=`

Stored agent events of the client PC, newest first (same access as `GET /api/v1/ClientPc/{id}`: any signed-in caller,
tenant-scoped, `404` outside the caller's organization). `source` filters (`AgentLifecycle`, `AgentCrash`,
`DiagnosticSnapshot`, `AgentCommand`: the agent's outcome of each command, `AgentClock`: the agent's clock went beyond or
came back within 5 minutes of the backend's, ...), `take` 1-500, `before` (UTC timestamp) pages backwards.

* **Response `200 OK`**: `[{ id, clientPcId, source, level, message, timestamp, eventId, phase, sessionId, payload }]`;
  `eventId`, `phase` (`started`, `online`, `stopping`, `connection_lost`, `recovered`: damaged files or records the running
  agent recovered from, `payload.recoveries`), `sessionId` and `payload` (the lifecycle report
  object: `previous.classification`, `stop.reason` / `initiator`, `agentVersion`, `bootId` ...) are filled for
  `AgentLifecycle` events ingested since `agent_events` stores them (migration `AgentEventLifecycleColumns`), `eventId` also
  for other MQTT agent events; older rows have nulls.

#### `POST /api/v1/ClientPc`

Registers a client PC (`EndpointConfigManagement`; a tenant caller's PC belongs to its organisation, a platform administrator's to the `organizationId` it names, else to none). A platform administrator's registration under its machine identifier or MAC address before its agent's first report gives the controller its organisation from the start. An organisation user's registration is only a claim (security review r9 B-4: a MAC address or machine identifier proves nothing, and another site's device could be captured by registering it first): the PC is the organisation's while it has not reported (an agentless PC stays so), but the device's first report adopts it without an organisation, read-only for tenants and not commandable by them, with `systemMetadata.OrganizationClaim` = `{ organizationId, claimedAt }` until a system administrator assigns it with `PUT /api/v1/ClientPc/{id}/organization` (below; assigning it to the claiming organisation before the first report confirms the claim up front). An organisation user changing an agentless PC's MAC address claims it the same way. An agent's first report of an unregistered device creates an organisation-less PC, which that endpoint assigns later. The machine
identifier is trimmed and unique across organisations (agent reports are matched and commands signed by it): `409`
(`DuplicateEntity`) when another client PC, of any organisation, holds it or the MAC address. `ipAddress` must be an IPv4
or IPv6 address and `hostname` a host name or an IP address (`400` otherwise): the remote-desktop gateway relays to them.

#### `PUT /api/v1/ClientPc/{id}`, `DELETE /api/v1/ClientPc/{id}`, `PUT` / `DELETE /api/v1/ClientPc/{id}/remote-access/vnc`

Change a client PC's operator fields (`name`, `hostname`, `macAddress`, `pinnedObjectHandle`, `controlledMachineIds`),
delete it, or set / clear its VNC link (`{ host, port, path, secure }`; `GET .../remote-access` reads it: same access as
the PC, except `403` for a PC without an organisation unless the caller has `SystemAdministration`).
`EndpointConfigManagement`. `404` for a PC of another organisation; a PC without an organisation (shared, e.g.
auto-registered) is read-only for tenant callers (`403`, `ApiError` `AccessDenied`) and changed only by platform
administrators, also through bindings: `controlledMachineIds` that add or remove a shared station are `403` for a
tenant (and so are `controllerIds` of `PUT /api/v1/Machine/{id}` that add or remove a shared PC). The host name of a PC with a reporting agent (a machine identifier and at least one report) is the
agent's: changing it needs `SystemAdministration` (`403` otherwise; sending the current name is accepted); for an
agentless PC it must be a host name or an IP address (`400`). The same for its MAC address (reports are matched by
it, and the agent sets it with every report): `403` for another value without `SystemAdministration`, the current one
(in any case) is accepted and left as stored; an agentless PC's MAC address stays editable. A MAC address another PC
holds: `409` (`DuplicateEntity`).

#### `PUT /api/v1/ClientPc/{id}/organization`

Assigns a client PC without an organisation to one, or moves it to another (`SystemAdministration`). Body
`{ "organizationId": "<id>" }`, required: `400` (`MissingRequiredField`) without one (a PC is never moved back to "no
organisation"), `400` (`InvalidInput`) for an organisation that does not exist, `404` for an unknown PC. Moves with it, in
one transaction: its stations (the machines it controls that were in its old organisation, or shared for a PC without
one, with their sub-machines), inventory rows on the PC or those stations (agent-reported hardware, parts), and the
history of the PC and the stations (agent events, queued commands, metric and telemetry minutes, diagnostic snapshots,
crash reports, component telemetry bindings). Closed tickets, alert events and stock movements keep the organisation they
were written in. `409` (`ApiError` `CrossOrganizationReference`, 2008; each reason in `details`) when rows of an
organisation other than the target (global rows never count) would still refer to the PC or a moving station: a station
it controls, another PC controlling a moving station, a machine group (sub-line to business unit, or a manual group) or
parent machine of a moving station, an open ticket, an alert rule, an active certificate bound to the PC, or an inventory
item. Nothing is written then. `200` with `ClientPcOrganizationDto` (`clientPcId`, `previousOrganizationId`,
`organizationId`, `changed` (false when it already belonged there), `movedStationIds`, `movedInventoryItems`). Audited as
`ClientPcOrganizationAssigned` / `ClientPcOrganizationMoved` (`EntityType` `ClientPc`, old and new organisation, the moved
stations), visible to the new organisation and to platform administrators.

---

### 1.4 Maintenance Tickets (`/api/v1/tickets`)

#### `GET /api/v1/tickets`

Returns incident tickets, optionally filtered by status.

* Every ticket carries `ticketNumber` (`TKT-000042`): assigned when the ticket is first saved from a per-organization
  sequence (`ticket_number_counters`; tickets without an organization share one), unique per organization, never
  reused or changed. Clients display it instead of deriving a number from the id. `organizationId` is part of the
  list and detail payloads (null for global tickets).
* **Query Parameters**:
  * `status` (`string`, optional): `Open`, `InProgress`, `Pending`, `Resolved`, `Closed`.
  * `stationId` (`uuid`, optional): only the tickets of that station (machine id), with or without paging; the tenant
    filter applies first, so it never reaches another organisation's tickets (`400` for a value that is not a uuid).
    The station kiosk's BFF route asks with it and still narrows the answer itself.
* **Paging** (`TicketListService`): with `limit` (1-200, default 50) or `cursor` the answer is one
  `TicketPageDto` `{ items, nextCursor, total, countsByStatus }` instead of the whole list, filtered, sorted and
  counted in SQL. Further parameters: `priority`, `group` (the station's `Machine.GroupId`, line or sub-line group
  id), `q` (case-insensitive substring of ticket number, title, description, assignee, department; ILIKE served by
  the ticket trigram indexes), `sort` = `lifecycle` (default: Open, InProgress, Pending, Resolved, Closed) |
  `created` | `priority` (Critical first ascending) | `sla` (undated last) | `title`, `dir` = `asc` | `desc`; ties are
  newest first, then by id. `cursor` is the previous page's opaque `nextCursor` (keyset: sort key, creation time,
  id) and is only valid with the same sort and direction (`400` otherwise, and for an unknown sort).
  `countsByStatus` counts the filter without `status` (the kanban column headers); `total` the whole filter.
  Not cached. Without `limit` / `cursor` the whole (status-filtered, 2-minute cached) list as before.
  BFF: `GET /api/tickets/page?status=&priority=&group=&q=&sort=&dir=&cursor=&limit=` relays it as the caller
  (tickets merged with the BFF cache like the full list; `pagedBy: "backend"`) and pages the caller's full list
  itself with an offset cursor when the backend answers an array (older backend; `pagedBy: "bff"`).
* **`blockingTaskCount`** (`int`): every ticket of the list (whole or paged) and of `GET /api/v1/tickets/{id}` carries
  the number of its linked tasks that still block closing it, counted as the closure gate counts them (blocks closure
  and not `Done`; `Unknown` included) and, like the gate, without the caller's tenant filter. Computed fresh on every
  call in one grouped query for the list or page (the cached whole list included). Other ticket payloads (writes,
  SignalR broadcasts other than the task-link notifications) carry `null`: not computed. The BFF passes it through
  (`/api/tickets`, `/api/tickets/page`, `/api/tickets/{id}`; omitted when null, so the cached count is kept); the
  kanban and list views refuse a move to Closed with the reason ("2 linked tasks still open") instead of sending it,
  and the `409` stays the fallback.

#### `POST /api/v1/tickets`

Creates a new maintenance incident. Triggers real-time SignalR broadcasts.

* **Request Body**:

```json
{
  "title": "Axis X Servo Motor Thermal Warning",
  "description": "Temperature probe reads 87C during high-speed cycle. Bearing inspection required.",
  "priority": "High",
  "machineId": "c39a82e4-180b-48c4-912f-2d6e3bf8e801",
  "clientPcId": "e14b99f2-2b63-4c91-923a-59b43d2c1102"
}
```

* **Response `201 Created`**: Returns the complete `MaintenanceTicketDto`.
* The body is `CreateTicketRequest`: `title`, `description`, `status` (`Open`, default, or `InProgress`, which starts the ticket at its creation with reaction time 0; any other status is `400`), `priority`, `isLineStop`, `lineStopDurationMinutes` (kept when above 0, else measured when the ticket resolves), `responsibleDepartment`, `originatorType`, `issueType`, `externalOperatorId` / `externalOperatorName`, `tags`, `assignedTo`, the arriving escalation (`isEscalated`, `escalationReason`, `escalationTarget`, `escalationHandoverState`), the links (`machineId`, `clientPcId`, `equipmentId` / `assetId`, `targetComponentId`, `targetComponentBmk`), the reported error and telemetry fields (`alarmCode`, `plcErrorId`, `reportedErrorNumber`, `reportedErrorName`, `reportedCatalogRevision`, `reportedErrorVersion`, `controllerSource`, `telemetrySnapshot`, `telemetryProbesJson`, `affectedComponentIdsJson`) and, for platform administrators only, `organizationId` and a past `createdAt`. Anything else is ignored: the id and number, `createdBy`, `changeHistory`, `startedAt`, `qrScannedAt`, `reactionTimeMinutes`, `resolvedAt`, `reservedBy`, `escalatedAt` and the SLA and escalation level are the server's.
* A tenant caller's ticket belongs to its organisation. A signed-in user without an organisation is refused with `403` (`AccessDenied`), as on every other create path; its ticket used to become a shared one (no organisation) that every tenant saw and none could close.
* `createdBy` is the caller (a body value is ignored). `assignedTo` must name an existing user (id, name or e-mail) who is a member of the ticket's organisation (any existing user for a ticket without one; review r9 A-7): anything else is `400`, no account is created (accounts come from user administration only). The same holds for `technicianId` / `backupTechnicianId` of `POST /api/v1/Technician/rules`.
* `POST /api/v1/Technician/rules` and `PUT /api/v1/Technician/rules/{id}` (`MaintenanceOperations`) take `TechnicianRuleWriteDto` `{ name, technicianId, technicianName, technicianEmail?, scopeType, targetId, categoryFilter?, backupTechnicianId?, backupTechnicianName? }`: id, organisation, `createdAt` and `assignedByRole` are set by the server (`PUT` keeps the stored `assignedByRole`). Dedication governance, from the caller's roles (the widest tier wins) and the dedicated users' stored roles, `403` otherwise: administrators, the plant director, `manager`, `engineering_admin`, `plant_engineering_manager` and `senior_engineering_manager` dedicate anyone to any scope; `group_leader` and `lead_engineer` anyone but those roles; `shift_leader` only users with role `technician`, and not to a technology scope (`scopeType` containing `tech`); every other role only itself (technician and backup must be the caller). `PUT` and `DELETE /api/v1/Technician/rules/{id}` also need that authority over the stored rule. A tenant's rule names members of its own organisation only (`technicianId` / `backupTechnicianId`, `400` otherwise), and its `targetId` must be visible to the caller: a station (id, custom identifier or name) for a machine scope, a machine group for a group scope given as an id (`400`; review r9 C-3).
* `POST /api/v1/Technician/absences` and `PUT /api/v1/Technician/absences/{id}` (`MaintenanceOperations`) take `ShiftAbsenceWriteDto` `{ technicianId, technicianName?, reason, startDate? (now), endDate, backupTechnicianId?, backupTechnicianName?, active? }` (review r9 C-4): id, organisation and `markedBy` (the caller) are the server's. `technicianId` and `backupTechnicianId` must be users of the caller's organisation (`400`), and the caller must be allowed to manage the absent person by the dedication governance above (everyone marks themselves, shift leaders their technicians, group leaders and lead engineers anyone but management, managers and administrators anyone; `403`). `PUT` and `DELETE .../absences/{id}` also need that authority over the stored absence's person.
* `GET /api/v1/Technician/candidates?role=&search=&organizationId=` lists the people a dedication or absence may name (review r9 C-5): a tenant caller gets the members of its own organisation, whatever `organizationId` says (a user without an organisation: none); a platform administrator everybody, or the members of `organizationId`.
* The machine dedications of the delegation API run the same check (`Security/DedicationChecks.cs`, review r9 C-2): `POST /api/v1/Delegation/machine/{machineId}/dedicate` (person target) and `POST /api/v1/Delegation/user/{userId}/dedicate-machine/{machineId}` need an existing user who is a member of the caller's organisation (a platform administrator: of the machine's organisation, if it has one; `400` otherwise) and the governance above (`403`); a group target must be a personnel group the caller can see (`400`). `DELETE .../machine/{machineId}/dedicate` and `DELETE .../user/{userId}/dedicate-machine/{machineId}` need the governance over every person dedication they remove (`403`). A machine without an organisation (global) is read-only for tenants: dedicating or clearing its dedications (and its preferred technician) answers `403`.
* The recipe-based dedications run it as well (security review r10 A3-8): `POST /api/v1/Delegation/dedications/machine-group` with a person target (member of the caller's organisation, or for a platform administrator of the machine group's; `400` / `403`), `DELETE .../dedications/machine-group/{id}` of a person (governance, `403`), `POST /api/v1/Delegation/recipes` for `primaryUserId` and `onCallFallbackUserId`, and `POST /api/v1/Delegation/groups/{id}/members` (a member inherits the personnel group's dedications; governance, `403`).
* BFF: `POST /api/tickets` creates the ticket in the backend first as the caller and relays a `4xx` with the backend's message (`ApiError.message`); `PATCH /api/tickets/{id}` writes escalation, status and the entity to the backend before the BFF cache takes the edit (`4xx` relayed, `502` otherwise, cache unchanged). Neither sends `createdBy` or `organizationId`, and neither creates accounts for the people named.
* `Idempotency-Key` (optional header, 1 to 128 printable ASCII characters, anything else `400`): a repeat with the same key from the same caller (user and organisation) within 10 minutes creates no second ticket and answers `201` with the ticket the first request created (as it is now). A repeat while the first request is still being processed waits up to 3 s for it, then answers `409` (`DuplicateEntity`); a first request that created nothing (refused, failed) releases the key. Without the header nothing changes. The record is kept in the distributed cache, so it holds across backend instances sharing it. The kiosk sends one key per dispatch and keeps it when the operator retries.
* `slaDueAt` is set by the backend (creation time plus the priority's target from the `TicketSlaPolicy` system setting, default Critical 12 h, High 24 h, Medium 72 h, Low 168 h; a client value is ignored) and recomputed when `PUT` changes the priority. Machine-raised tickets get one as well.

#### Kiosk terminals (`/api/v1/terminal/*`, `/api/v1/pki/workstation-identity`)

No user session; only the BFF (`X-Heimdall-Service-Key`). The workstation is a client certificate or a client PC the BFF
authenticated itself (kiosk token).

* `POST /api/v1/pki/workstation-identity` `{ certificatePem }` or `{ clientPcId }` -> `{ valid, status, reason, clientPcId, hostname, mappedBy, stationKeys[] }` (`mappedBy: "clientPcId"` for the second form; `valid: false, status: "Unknown"` for an unknown id).
* `POST /api/v1/terminal/tickets` `{ certificatePem | clientPcId, stationId, errorCode?, category?, title?, description?, priority?, isLineStop?, operatorName? }`: raises a ticket for a bound station. Takes the optional `Idempotency-Key` header with the rules of `POST /api/v1/tickets`, the caller being the workstation: a retried dispatch with the same key answers `201` with the first request's ticket instead of raising a second one.
* `GET /api/v1/terminal/stations/{idOrCustomIdentifier}?clientPcId=` (or the PEM, URL-encoded, in `X-Heimdall-Workstation-Certificate`) -> `{ id, name, customIdentifier, status, operationalState, workstationId, workstationHostname, machineType, groupId, lineGroupId, lineName, telemetry, recentTickets: [{ id, ticketNumber, title, status, priority, isLineStop, alarmCode, assignedTo, createdAt, description, issueType, createdBy, externalOperatorName, qrScannedAt, startedAt, resolvedAt, latestComments: [{ author, content, createdAt }], isOpen }] }`. `machineType`, `groupId` (the legacy line text), `lineGroupId` and `lineName` (the station's line group) are null when the station has none. `telemetry` is the station's latest real telemetry, null without a snapshot: `{ state, lastDataAt, cycleTimeMs, spindleRpm, temperatureC, vibrationMmS, powerKw, totalPartsProduced, scrapParts, oee }`, every measurement null until a PLC reported it, `state` the verdict of the analytics station endpoints (`NO_DATA`, `OFFLINE`, `STALE`, `UNKNOWN`, or the PLC state `RUNNING` / `IDLE` / `WARNING` / `FAULTED` / `MAINTENANCE`, from the same arrivals, controller connections and freshness settings), `oee` as reported or A x P x Q. `recentTickets` holds at most 20 of the tickets the workstation's organisation may see (its own and organisation-less tickets; the station's organisation when the workstation has none; only organisation-less tickets when neither has one): the open ones first (line stops first, then newest first), then the newest closed ones (`Resolved`, `Closed`; `isOpen: false`), so an old open ticket never drops out because newer closed ones exist; `latestComments` are at most 3, newest first; `qrScannedAt` is null while no technician checked in. `403` for a station not bound to the workstation, `401` for an unknown workstation.

#### Kiosk terminal BFF routes (`/api/terminal/*`)

The kiosk page talks to these Nuxt routes; they authenticate the workstation themselves (workstation token, client certificate from the trusted proxy, or an operator session; `server/utils/terminalAuth.ts`). The token goes in the `X-Terminal-Token` header (`X-Workstation-Token` and `Authorization: Bearer` work too); a `?token=` query parameter is ignored outside explicit dev mode, since request lines end up in proxy access logs.

* `GET /api/terminal/machine/{idOrCustomIdentifier}` -> `{ machine, telemetry, recentTickets, workstation }`. `machine.machineType`, `groupId`, `lineGroupId` and `lineName` are the backend's (station view) or null, never a default; `machine.status` is null when unknown. `telemetry` is the station's latest real snapshot from the backend's kiosk station view, `{ state, lastDataAt, cycleTimeMs, spindleRpm, temperatureC, vibrationMmS, powerKw, totalPartsProduced, scrapParts, oee }` (`state`: the backend's freshness verdict `NO_DATA` / `OFFLINE` / `STALE` / `UNKNOWN` or the PLC-reported state; each value null until the station reported it). It is null when the backend has no snapshot or does not send one, and for operator sessions and dev kiosks, which have no station view and read the live stream (maintenance hub) instead. Nothing is generated. `recentTickets` is the read-only ticket view: every open ticket (line stops first, then newest), then the newest closed ones up to 5 in all, each `{ id, ticketNumber, title, status, priority, isLineStop, isOpen, createdAt, description, errorCode?, issueType?, reportedByUserName?, assignedTechnicianName?, qrScannedAt?, startedAt?, resolvedAt?, comments[] }`, for workstation kiosks straight from the station view (`qrScannedAt` null: nobody checked in; absent: the backend did not say), for operator sessions from the ticket list the backend returns to the operator.
* `POST /api/terminal/ticket` (`Content-Type: application/json` only, else `415`; at most 16 kB, else `413`, read only after the headers, session or certificate were checked; `403` for a request the browser marks as cross-site or same-site in `Sec-Fetch-Site`, or without that header from an `Origin` other than the web UI's) `{ stationId, stationKey?, errorCode?, category?, priority?, isLineStop?, title?, description?, operatorNote?, operatorName?, errorNumber?, catalogVersion?, errorVersion? }`: raises the kiosk's ticket in the backend (workstation kiosks through `POST /api/v1/terminal/tickets` with the service key, operator sessions through `POST /api/v1/tickets` as the operator; the dev token and dev bypass of dev builds through `POST /api/v1/tickets` without credentials, i.e. as the backend's development administrator, so the BFF holds no ticket of its own). The ticket description is `description` (the fault preset's text) followed by `Operator note: <operatorNote>` when the operator typed one. `isLineStop` is taken as sent; a request without it is a line stop when `priority` is `Critical`. The page sends the station's id as `stationId` and the id or custom identifier it was opened with as `stationKey`: a workstation kiosk passes its station check on either and the backend gets the key that passed; for an operator session a non-GUID station is resolved through `GET /api/v1/machine/{key}` as the operator, and one the backend does not know is refused with `400` (no ticket without a station). An `Idempotency-Key` header (1 to 128 printable ASCII characters, else `400`; the kiosk sends one per dispatch and the same on its retries) is passed on to the backend's ticket creation. Without an answer from the backend the route says the ticket may have been created (`504` after a timeout, `502` otherwise); `502` with "was not created" only when the backend was never reached. The backend's `409` (`DuplicateEntity`) to a repeated `Idempotency-Key` whose first request is still being processed is `409` "This dispatch was already sent and may have created a ticket. Check Active Dispatches before dispatching again.", not a refusal. The "may have been created" answers carry `data.mayHaveBeenCreated: true`: the kiosk then refreshes its Active Dispatches at once and keeps the key for a retry.

#### `POST /api/v1/tickets/machine-raised`

A machine (edge agent, PLC gateway, fleet simulator) raises a ticket for a fault condition; the assignee comes from the delegation rules. No user session: requires a device signature (the `X-Heimdall-Device-*` headers, see *Agent request signature* in section 1.11), `X-Heimdall-Agent-Key` (`HEIMDALL_AGENT_KEY`) or `X-Heimdall-Service-Key` (`HEIMDALL_BFF_SERVICE_KEY`); the header that is sent decides which credential is checked, and a request with any signature header is judged by the signature alone. `401` for a wrong or missing credential, `503` outside Development / Test when neither secret is configured. A signed call's device is the certificate's (a `X-Heimdall-Machine-Identifier` naming another one does not change it). With the agent key the caller names its device in `X-Heimdall-Machine-Identifier` (`400` without it; `401` when that device has connected with its device certificate, and for every agent-key call in `MQTT_DEVICE_AUTHENTICATION=CertificateOnly`). Either way the station (`machineId`) must be bound to that device through a station controller (`403` otherwise, nothing is created); with the BFF service key the BFF has checked that the session may see the station. Development / Test without any key header accept the call like the BFF. Error fields: `alarmCode` (legacy free-form code, kept as sent; a number is read as the numeric code) and, optional, `errorNumber`, `errorName`, `catalogVersion` (catalog revision the PLC program was built against), `errorVersion`; the server resolves them to a versioned error definition (docs/plc/ERROR_REPORTING.md), an unknown code opens the ticket as `Unresolved`. Response `201` `MachineRaisedTicketReceiptDto`: `ticketId`, `ticketNumber` (the allocated `TKT-...` number) and the error resolution (`errorResolution`, `errorDefinitionId`, `errorDefinitionVersion`, `errorCatalogRevision`); the assignee, group and delegation recipe stay with the ticket (`GET /api/v1/tickets/{id}` with a session). Every ticket (this endpoint, `POST /api/v1/tickets`, kiosk terminal tickets, Lua) stores `reportedErrorNumber` / `reportedErrorName` / `reportedCatalogRevision` / `reportedErrorVersion` as sent and the server-owned `errorDefinitionId`, `errorDefinitionVersion`, `errorCatalogRevision`, `errorResolution`; `GET /api/v1/tickets/{id}` adds the resolved version snapshot as `errorDefinition`.

**Simultaneous ticket writes.** A ticket row carries PostgreSQL's `xmin` as its concurrency token, because its `changeHistory` is one JSON text that every write reads, extends and writes back. When two requests change the same ticket at once, the later write is refused with `409` (`ConcurrencyConflict`, 2011) and nothing of it is saved; the caller reloads the ticket and repeats the action. It used to succeed and drop the other request's history entry. Any backend endpoint whose write loses such a race answers the same way.

**Global tickets** (no organisation; machine-raised on an organisation-less station, or created by a platform administrator) are visible to every tenant but read-only for them (review r9 A-5): every ticket write (update, status, pending, reserve, QR pick-up, escalate / de-escalate, auto-close, retract, force-close, delete, comments, attachments, task links) answers `403` for a tenant caller; platform administrators change them.

#### `PATCH /api/v1/tickets/{id}/status` and `PUT /api/v1/tickets/{id}`

`PATCH .../status` changes the status; the body is the new status as a JSON string (e.g. `"InProgress"`), one of `Open`, `InProgress`, `Pending`, `Resolved`, `Closed` (any case; stored and announced in that spelling; anything else `400`). The change is written to the ticket's `changeHistory` with the caller as `changedBy`. A change to `Resolved` is refused with `400` `ClosingNoteRequired` (2013): a person resolves with a closing note (`POST .../resolve`, below). Closing directly (e.g. a duplicate) stays a status change without a note. `PUT` replaces the editable fields of the ticket (`UpdateTicketRequest`: `title`, `description`, `priority`, `pendingReason`, `pendingDetails`, `isLineStop`, `lineStopDurationMinutes`, `responsibleDepartment`, `originatorType`, `issueType`, `externalOperatorId`, `externalOperatorName`, `tags`, `assignedTo`, `machineId`, `clientPcId`, `equipmentId` / `assetId`; an `id`, when sent, must match the route), e.g. priority or technician assignment:

```json
{
  "id": "<ticket id>",
  "title": "Axis X Servo Motor Thermal Warning",
  "priority": "High",
  "assignedTo": "Gábor Varga"
}
```

`PUT` does not change the status (use `PATCH .../status`, `/pending`, `/reserve`, `/qr-pickup` or the closing endpoints), the escalation (`/escalate`, `/deescalate`), the reservation, the timing and KPI fields (`startedAt`, `qrScannedAt`, `reactionTimeMinutes`, `resolvedAt`), the telemetry snapshot or the history: such properties in the body are ignored, so a client may PUT the ticket it read. A changed `lineStopDurationMinutes` is recorded in `changeHistory` with the caller; a changed `assignedTo` must name a member of the ticket's organisation (`400` otherwise) and is recorded too (`field: "assignedTo"`, note `Handed over`, or `Unassigned` when cleared): this is the hand-over of a ticket to another person.

**Closure gate**: a change to `Closed` answers `409` `TicketClosureBlocked` while a linked task that blocks closure is not done (section 1.16); the body names the open tasks (`openTasks: [{ linkId, provider, key, title, status, statusCategory, url }]`). Other transitions are not affected.

#### `POST /api/v1/tickets/{id}/resolve` and `PATCH /api/v1/tickets/{id}/closing-note`

`MaintenanceOperations`. `POST .../resolve` resolves the ticket with a structured closing note:

```json
{
  "issue": "Spindle bearing overheated",
  "immediateAction": "Replaced the bearing, restarted the line",
  "rootCause": null,
  "longTermAction": null,
  "freeText": "Bearing ran dry. Replaced it with the spare from the cabinet."
}
```

`issue` and `immediateAction` are required (`400` `ClosingNoteRequired`, 2013, when either is missing or blank; nothing changes); `rootCause`, `longTermAction` and `freeText` (the technician's own note, kept as written) are optional. Each field at most 4,000 characters, `freeText` 10,000 (`400` `InvalidInput`). The note is stored with `closingNoteSource: "Manual"` and the caller as `closingNoteRecordedBy`; the status change is recorded in `changeHistory` (note `Resolved with closing note`) and announced (`StatusChanged`, `TicketUpdated`). Answers `200` with the ticket. A Resolved ticket keeps its status and gets the new note; a note from an earlier resolution (before a reopen) is replaced and the history keeps its issue. `409` `TicketAlreadyClosed` on a `Closed` ticket (reopen it first), `403` for a tenant caller on a global ticket.

`PATCH .../closing-note` fills or amends the note on any status, `Closed` included (root cause and long-term action are often known later): the same five fields, each optional. A missing (null) field stays, an empty string clears it; `issue` and `immediateAction` cannot be cleared once set (`400`). Each changed field is a `changeHistory` entry (`field`: `closingNoteIssue`, `closingNoteImmediateAction`, `closingNoteRootCause`, `closingNoteLongTermAction`, `closingNoteFreeText`; old and new text; note `Closing note amended`). Answers `200` with the ticket (`TicketUpdated`); `409` `ClosingNoteRequired` when the ticket has no closing note yet. A legacy note (free text only) is completed this way.

Every ticket read carries the note as flat fields: `closingNoteIssue`, `closingNoteImmediateAction`, `closingNoteRootCause`, `closingNoteLongTermAction`, `closingNoteFreeText`, `closingNoteSource` (`Manual` / `Converted`, null without a note), `closingNoteConverterId` and `closingNoteReviewed` (converted notes only), `closingNoteRecordedBy`, `closingNoteRecordedAt`. Scripts and machines record free text only, on a ticket without a note: Lua `tickets.update_status(id, 'Resolved' | 'Closed', notes)` and `POST .../auto-close` with `resolutionNotes`. Legacy resolution notes (comments `Resolution Summary: …`) were copied into `closingNoteFreeText` by migration `TicketClosingNote`.

`GET /api/v1/tickets/closing-note-structurer` (any signed-in user of the ticketing module) -> `{ available, converterId }`: whether a converter from free text to the structured fields is configured (`IClosingNoteStructurer`, docs/architecture/SYSTEM_ARCHITECTURE.md 2.8.1). None is, so `available` is `false`; there is no conversion endpoint yet.

#### `DELETE /api/v1/tickets/{id}`

`PlantWideAccess` only (the right force-close needs; `403` for everyone else, review r9 A-4): hard-deletes the ticket
with its comments, history and attachments. Everyone else closes or retracts a ticket, which keeps the record.

#### `POST /api/v1/tickets/{id}/force-close`

`SystemAdministration` only. Closes the ticket despite open blocking tasks. Body `{ "reason": "Vendor task abandoned, agreed with plant manager" }` (5-1000 characters, else `400`); the reason and the open tasks are written to `changeHistory` and a comment. Answers the ticket with its comments.

#### `POST /api/v1/tickets/{id}/escalate`

Escalates an incident orthogonally without modifying its Kanban status.

* **Request Body**:

```json
{
  "reason": "Spindle harmonic resonance critical risk — OEM specialist notified",
  "escalatedBy": "Gábor Varga (Lead Tech)",
  "handoverState": "Notification",
  "target": "DedicatedEngineer"
}
```

#### `POST /api/v1/tickets/{id}/de-escalate` (or `/deescalate`)

Closes an escalation independently of the ticket lifecycle.

* **Request Body**:

```json
{
  "resolvedBy": "Senior Plant Manager",
  "resolutionNotes": "OEM specialist reviewed telemetry. Clearance granted."
}
```

#### `POST /api/v1/tickets/{id}/escalation/acknowledge`

`MaintenanceOperations` (whoever may work a ticket), no body. The caller acknowledges the ticket's current escalation level ("I have seen this"): the ticket stores `escalationAcknowledgedLevel`, `escalationAcknowledgedBy` (the caller) and `escalationAcknowledgedAt`, and `changeHistory` gets an entry (`field: "escalationAcknowledged"`, `newValue: "L<level>"`, note `Escalation L<level> acknowledged`). Answers `200` with the ticket and announces it (`TicketUpdated`). Idempotent: when the level is acknowledged already the answer is the unchanged ticket and the first acknowledgement stays. `409` `TicketAlreadyClosed` (2004) on a `Closed` ticket, `409` `TicketNotEscalated` (2012) without an active escalation (never escalated, or de-escalated), `404` for an unknown ticket or one of another organisation, `403` for a tenant caller on a global ticket.

A person picking up the work acknowledges too, as the caller: `PATCH .../status` into `InProgress` from another status (start, resume, take over), `POST .../reserve` and `POST .../qr-pickup` (as the signed-in caller, not the `technician` in the body); the history note then reads `Escalation L<level> acknowledged: work picked up`. Lua status changes (`tickets.update_status`), the matrix runner and the automatic paths never acknowledge.

Reaching a level (the matrix, a manual escalation, a rule, Lua) clears the acknowledgement, so a higher level is unacknowledged again. Acknowledging stops neither the SLA clock (`slaDueAt`) nor the matrix: the next level is raised when its threshold passes, as before. The matrix announces each level once, so there are no repeat notifications to silence. Every ticket read (`GET /api/v1/tickets`, pages, `GET .../{id}`, SignalR `TicketUpdated`) carries the three fields and the derived `escalationAcknowledged` (escalated and the current level acknowledged); `GET /api/v1/escalations/tickets/{id}` (`TicketEscalationState`) carries `acknowledged`, `acknowledgedLevel`, `acknowledgedBy`, `acknowledgedAt`.

#### `PATCH /api/v1/tickets/{id}/pending`

Transitions ticket into `Pending` status with typed sub-reasons (`Parts`, `ExternalOk`, `Action`).

* **Request Body**:

```json
{
  "pendingReason": "Parts",
  "pendingDetails": "Requisition PO #88219 ordered for replacement servo amplifier."
}
```

`409` `TicketAlreadyClosed` (2004) on a `Closed` ticket, nothing changed (as for `qr-pickup`, below).

#### `POST /api/v1/tickets/{id}/reserve`

Reserves a ticket for a technician before commencing physical work. The `technician` becomes the assignee, so it follows the assignee rule of create and update: an existing user (id, name or e-mail) who is a member of the ticket's organisation (any existing user for a ticket without one), else `400` (`InvalidInput`) and nothing changes; the current assignee is always accepted. A hand-over to another person is recorded in `changeHistory` (field `assignedTo`, note `Handed over`, the caller as author), as on `PUT`. `POST .../qr-pickup` applies the same rule to a non-empty `technician`. The BFF sends the signed-in user's name when the body names nobody.

* **Request Body**:

```json
{
  "technician": "Gábor Varga"
}
```

`409` `TicketAlreadyClosed` (2004) on a `Closed` ticket, nothing changed (as for `qr-pickup`, below).

#### `POST /api/v1/tickets/{id}/qr-pickup`

Directly picks up a ticket at the physical machine via action QR scan, timestamping reaction time. It follows the rule of `PATCH .../status` to `InProgress`: `startedAt` and `reactionTimeMinutes` are set only on the first start (a technician taking over a ticket already in progress does not restart the reaction-time KPI), `resolvedAt` of a `Resolved` ticket stays as it is, and a status change is recorded in `changeHistory` (note `Picked up by QR code`, the caller as author). `qrScannedAt` is the time of the latest scan.

* **Request Body**:

```json
{
  "technician": "Gábor Varga"
}
```

`409` `TicketAlreadyClosed` (2004) when the ticket is `Closed`: reserve, QR pick-up and pending do not act on a closed ticket (they used to reassign it or silently reopen it). Reopen it with `PATCH /api/v1/tickets/{id}/status` first. The station kiosk picks up through the BFF's `/api/tickets/{id}/qr-pickup`, which calls this endpoint; Lua has no reserve or pick-up function.

#### `POST /api/v1/tickets/{id}/auto-close`

Automatically transitions an active ticket to `Closed` when a machine PLC or watchdog condition clears. A repeat on a ticket that is already `Closed` (a retried command, a second PLC edge), or on a `Resolved` ticket still waiting for its blocking linked tasks, answers `200` with the ticket unchanged: no second history entry or comment. A `Resolved` ticket that closes keeps its `resolvedAt`. Like `retract`, the answer is the ticket with its `comments` (including the transition comment just written).

* **Request Body**:

```json
{
  "machineId": "STATION-OP10-01",
  "controllerId": "ctrl-101",
  "clearedReason": "Vibration harmonic envelope normalized (< 1.8 mm/s RMS)",
  "resolutionNotes": "Self-cleared by edge daemon watchdog rule."
}
```

Returns the updated ticket; the backend writes the `changeHistory` entry and the transition comment with the signed-in caller as author; `resolutionNotes` also become the ticket's closing note as free text when it has none; `controllerId` (else `machineId`) is recorded in the text only ("reported by ...", review r9 A-8). With open blocking linked tasks (closure gate) the ticket is moved to `Resolved` instead (history note "closure waits for linked tasks"); it closes when they are done. The BFF route `POST /api/tickets/{id}/auto-close` calls it first and caches the returned ticket; it closes the ticket in the BFF store (with its own history entry) only when the backend does not know the ticket or cannot be reached, and passes other refusals (401/403/400) on.

#### `POST /api/v1/tickets/{id}/retract`

Retracts a ticket directly from the workstation kiosk view (`409` `TicketClosureBlocked` while blocking linked tasks are open). The signed-in caller is the author of record; `retractedBy` (BFF default: the caller's name) is kept as "on behalf of". The BFF route behaves like auto-close: backend first, local fallback only for tickets the backend does not have.

* **Request Body**:

```json
{
  "retractedBy": "Kiosk Operator OP10",
  "reason": "False alarm; workpiece realignment cleared sensor fault"
}
```

#### `GET /api/v1/tickets/stoppage-stats`

Aggregates weekly line stoppage downtime, departmental stoppage minutes, and top worst downtime machines.

* **Response `200 OK`**:

```json
{
  "totalStoppageMinutesThisWeek": 720.0,
  "totalLineStopIncidents": 4,
  "departmentBreakdown": [
    { "department": "Motion & Drive", "stoppageMinutes": 360.0, "incidentCount": 2 },
    { "department": "Mechanical", "stoppageMinutes": 240.0, "incidentCount": 1 },
    { "department": "Robotics", "stoppageMinutes": 120.0, "incidentCount": 1 }
  ],
  "topWorstMachines": [
    { "machineName": "Line 05 – Powertrain Sub-Assembly", "totalStoppageMinutes": 360.0, "incidentCount": 1 }
  ]
}
```

#### `GET /api/v1/tickets/{id}/comments` and `POST /api/v1/tickets/{id}/comments`

`GET` lists the ticket's comments (`ticket_comments`, including the transition comments of auto-close and retract) oldest first: `[{ id, ticketId, author, content, createdAt }]`. `POST` (`MaintenanceOperations`) appends a note as the signed-in caller (the author is not client-chosen; content 1-10000 characters) and answers `201` with the comment. Both `404` when the ticket is unknown or outside the caller's organization.

* **Request Body**:

```json
{
  "content": "Lubrication replenished. Thermographic camera shows temperature drop to 54C."
}
```

#### `/api/v1/tickets/{id}/attachments`

Files attached to a ticket, stored in `stored_files` (content in PostgreSQL, SHA-256 checked when served). Visible to
whoever may read the ticket; writes need `MaintenanceOperations`.

* `GET` -> `StoredFileDto[]` `{ id, fileName, contentType, sizeBytes, sha256, createdBy, createdAt, url }`, newest first.
* `POST` (multipart/form-data, field `file`) -> `201` `StoredFileDto`. Allowed: `.png .jpg .jpeg .webp .gif .pdf .txt
  .log .csv .json`, checked by extension and content signature (`400` otherwise), at most 10 MB (`413`) and 20 files per
  ticket (`409`). The file name is reduced to its last path segment.
* `GET {attachmentId}`: the content, `Content-Disposition: attachment`, `X-Content-Type-Options: nosniff`.
* `DELETE {attachmentId}` -> `204`. Deleting the ticket deletes its attachments. A background sweep (`StoredFileOrphanSweeper`, 5 minutes after start then every 6 hours, all organizations) deletes files older than one hour whose owner is gone (ticket attachments of missing tickets, station models of missing inventory items).

#### `GET /api/v1/tickets/{id}/service-logs`

Machine service journal entries linked to the ticket (`machine_service_logs.linked_ticket_id`), newest first: `[{ id, machineId, timestamp, author, entryType, summary, details, linkedTicketId }]`. The whole journal of a machine: `GET /api/v1/Machine/{id}/service-logs?limit=100&before=` (id or custom identifier; `limit` 1-500; `before` pages backwards; `404` outside the caller's organization).

---

### 1.5 Asset Inventory (`/api/v1/inventory`)

#### `GET /api/v1/inventory`

Retrieves equipment components supporting search, filtering, and pagination.

* **Query Parameters**:
  * `tree` (`boolean`, default: `false`): If true, returns assets structured in parent-child hierarchy.
  * `type` (`string`, optional): `HardwareComponent`, `SoftwareAsset`, `Machine`.
* **Response `200 OK`**: Array of `InventoryItemDto`.

#### `GET /api/v1/inventory/parts`

Retrieves discrete serialized high-value capital assets (`isStockItem == false`). Each part is either installed on a machine (`InMachine`), stored in warehouse inventory (`InStorage`), or in repair depot (`UnderRepair`).

* **Query Parameters**:
  * `status` (`string`, optional): Filter by `InMachine`, `InStorage`, `UnderRepair`.
  * `technology` (`string`, optional): Filter by `Assembly`, `Test`, `SMT`, `Welding`, `Fastening`, `Dispensing`, `Robotics`.
  * `machineId` (`uuid`, optional): Filter parts installed on a specific station.
* **Response `200 OK`**:

```json
[
  {
    "id": "comp-101",
    "name": "Spindle Motor Assembly 15kW",
    "displayName": "Main CNC Spindle Motor",
    "serialNumber": "SN-SPINDLE-994",
    "isStockItem": false,
    "equipmentStatus": "InMachine",
    "storageLocation": "OP10 Main Spindle Mount",
    "technology": "Assembly",
    "machineId": "024ca7de-eb1c-5af6-aad8-826caca2d75e",
    "machine": {
      "id": "024ca7de-eb1c-5af6-aad8-826caca2d75e",
      "customIdentifier": "L01-OP10",
      "displayName": "Line 01 - Body Assembly Alpha - Station 10"
    }
  }
]
```

#### `GET /api/v1/inventory/registry`

One page of the parts registry: every inventory item except stations (`Machine`), filtered, sorted and counted in
SQL on the caller's tenant scope (`InventoryRegistryService`). The registry page uses it instead of
`inventory/parts` + `inventory/stock`.

* **Query Parameters**: `limit` (1-500, default 100), `cursor` (opaque `nextCursor` of the previous page: keyset of
  sort key and id, valid only with the same `sort` and `dir`), `sort` = `identifier` (default, `name`) | `name`
  (`displayName ?? name`) | `manufacturer` | `location` (`storageLocation`) | `stock` (units on hand, serialized = 1) |
  `price` (`costInHUF`), `dir` = `asc` | `desc`, `q` (case-insensitive substring of name, display name, serial
  number, storage location or manufacturer; ILIKE on the pg_trgm-indexed columns), `category` = `hardware` |
  `software`, `trackingType` = `serialized` | `bulk`, `stockAlert` = `optimal` | `low_stock` | `out_of_stock`,
  `condition` = `new` | `used` | `donor` | `obsolete` | `scrap`, `operationalState` = `working` | `in_service` |
  `broken`. Unknown values and foreign cursors are `400`.
* **Response `200 OK`** `InventoryRegistryPageDto`: `items` (`InventoryRegistryRowDto`: `id`, `name`, `displayName`,
  `itemType`, `isStockItem`, `stockQuantity`, `minStockThreshold`, `costInHUF`, `manufacturerName`,
  `storageLocation`, `serialNumber`, `condition`, `equipmentStatus`, `technology`, `machineId`, `machineLabel`,
  `organizationId`, `createdAt`, `updatedAt`), `nextCursor` (null on the last page), `total` (the whole filter),
  `rollups` `{ all, optimal, lowStock, outOfStock, serialized, bulk }` over the filter without the `trackingType` /
  `stockAlert` facets (the rollup buttons), `kpis` over the whole registry (counts per tracking type, operational
  state, condition and stock alert, `totalValuationHuf`). Not cached; item changes are announced on the hub
  (`InventoryUpdated` with `itemIds`).
* BFF: `GET /api/inventory/registry` (same query plus `currency`) answers `{ items, nextCursor, total, rollups, kpis,
  pagedBy }` with rows as the page's `InventoryPart` and KPIs in EUR / the currency; against a backend without the
  endpoint (404 / 405, or the 400 of `GET inventory/{id}` for "registry") it pages the merged parts and stock lists
  itself with an offset cursor (`pagedBy: "bff"`).

#### `GET /api/v1/inventory/stock`

Retrieves bulk consumable and quantity-tracked stock items (`isStockItem == true`).

* **Query Parameters**:
  * `technology` (`string`, optional): Technology domain filter.
  * `lowStockOnly` (`boolean`, default: `false`): If true, returns only items where `stockQuantity <= minStockThreshold`.
* **Response `200 OK`**:

```json
[
  {
    "id": "stock-101",
    "name": "STK-SCRW-M8",
    "displayName": "M8x25mm Assembly Bolts",
    "serialNumber": "LOT-2026-B01",
    "isStockItem": true,
    "stockQuantity": 9,
    "minStockThreshold": 3,
    "storageLocation": "Bin 42-B",
    "technology": "Fastening"
  }
]
```

#### `GET /api/v1/inventory/station-tree/{id}`

Returns the hierarchical component tree for a designated production station on demand, eliminating the need for full-table recursive queries.

* **Route Parameters**:
  * `id` (`uuid`): Unique identifier of the station.
* **Response `200 OK`**:

```json
{
  "stationId": "024ca7de-eb1c-5af6-aad8-826caca2d75e",
  "customIdentifier": "L01-OP10",
  "displayName": "Line 01 - Body Assembly Alpha - Station 10",
  "installedComponents": [
    {
      "id": "comp-101",
      "name": "Spindle Motor Assembly 15kW",
      "serialNumber": "SN-SPINDLE-994",
      "equipmentStatus": "InMachine",
      "storageLocation": "OP10 Main Spindle Mount",
      "technology": "Assembly",
      "subComponents": []
    }
  ],
  "controllers": [
    {
      "id": "cpc-001",
      "hostname": "CPC-001",
      "controlRole": "Primary"
    }
  ]
}
```

#### `POST /api/v1/inventory`

Creates a new physical or logical equipment component (`EndpointConfigManagement`). A tenant caller's item belongs to its organisation (a body `organizationId` is ignored; an unscoped platform caller may name one, or none for a global row); a tenant user without an organisation gets `403`.

* **Request Body** (`InventoryItemCreateDto`): only the intake fields below are read. Anything else (`children`, `parentId`, `machineId`, `clientPcId`, nested `manufacturer` / `supplier` / `responsibleTeams`, `metadata`, `externalId`, `equipmentStatus`, the subtype fields) is ignored: a new item is `InStorage` and not installed anywhere; installing it is a stock movement or a component assignment.

```json
{
  "itemType": "HardwareComponent",
  "name": "SRV-AX5106",
  "displayName": "Beckhoff AX5106 Single-Axis Servo Drive",
  "serialNumber": "SN-SRV-90142",
  "storageLocation": "Shelf B-12",
  "technology": "Welding",
  "isStockItem": false,
  "stockQuantity": null,
  "minStockThreshold": null,
  "costInHUF": 450000.00,
  "manufacturerId": "3a603620-1bbb-5f06-a92b-ce675965c311",
  "supplierId": null,
  "condition": "New",
  "templateId": "tmpl-servo-drive"
}
```

* `itemType`: `HardwareComponent`, `SoftwareAsset`, `SoftwareComponent` or `PcHardware` (`Machine` and anything else: `400`).
* `stockQuantity` / `minStockThreshold`: bulk items (`isStockItem: true`) only, ignored otherwise; negative values (and a negative `costInHUF`) are `400`. A bulk item's opening quantity is booked in the usage ledger as an `Adjust` movement.
* `manufacturerId` / `supplierId`: ids of existing manufacturers / suppliers (`400` when unknown). `condition`: one of `New`, `Used`, `Refurbished`, `Donor`, `Obsolete`, `Scrap` (default `New`; `400` otherwise).
* `templateId` (optional): the catalogue template the part is logged from, by key or `uuid`; it must be visible to the caller and be shared or of the item's organisation (`400` otherwise). Stored as `inventory_items.template_id` (restricted foreign key to `inventory_asset_templates`, plus a trigger that refuses a link to another organisation's template for every writer) and returned as `templateId` (the template's `uuid`) on every item. A tenant caller's item always belongs to its organisation (`organizationId` in the body is ignored for tenants).

#### Stock movements and usage ledger

* `POST /api/v1/inventory/{id}/use`, `/restock`, `/serialize`, `/lifecycle` (`ComponentManagement`): atomic stock movements booked in the usage ledger (details and body: `architecture/PARTS_INVENTORY_AND_PROVISIONING_ARCHITECTURE.md` section 4a). `409` when the stock is short. `serialize` takes `name` / `displayName` for the new unit (written with it); the unit keeps the bulk item's `templateId`, and without `name` a unit of a template-linked item is named with the template's next identifier, reserved inside the split's transaction (no number is used when the stock is short).
* `POST /api/v1/inventory/machine-import` (`ComponentManagement`): imports machines and their component parts into the caller's organisation (the tenant scope; a platform administrator's active organisation, `400` without one; a user without an organisation `403`, review r9 A-9; there is no `default` organisation), idempotent by external id (machines per organisation, parts per machine; stored in `inventory_items.external_id`). Body `MachineImportRequestDto` `{ dryRun, source, machines: [{ externalId, machineId?, name, customIdentifier?, machineType?, serialNumber?, plantId?, parts: [{ externalId, name, category: Hardware|Software, manufacturer?, modelNumber?, serialNumber?, version?, location?, quantity, children: [...] }] }] }` (at most 200 machines, 2000 parts per machine, one level of children). `machineId` targets an existing machine of the organisation instead of matching by `externalId` (machines created in Heimdall, e.g. the seeded ones, have none): it adopts `externalId` when it has none (later imports then find it by that id); `name` is optional then (the machine keeps its name); `404` (`MachineNotFound`) when the machine is not in the organisation, `409` (`DuplicateEntity`) when it already has a different external id or another machine has this one; a `machineId` may appear once per request. Parts become `HardwareComponent` / `SoftwareAsset` items installed in the machine (children point to their parent part, `quantity > 1` makes a stock item, `manufacturer` links an existing manufacturer of that name or is kept in the item metadata); each top-level part also gets a component slot (`machine_components`, slot id = its external id). Response `MachineImportResultDto` `{ dryRun, machinesCreated/Updated/Unchanged, partsCreated/Updated/Unchanged, machines: [{ externalId, action: Create|Update|Unchanged, machineId, matchedBy: MachineId|ExternalId|null, externalIdAdopted, name, parts: [{ externalId, parentExternalId, action, partId, category, name }] }] }`; with `dryRun: true` nothing is written and ids of items to be created are `null`. `400` (`InvalidInput`, every problem in `details`) for an invalid request or a part switching between Hardware and Software; nothing is written then. Items missing from a later import are not removed.
* `GET /api/v1/inventory/{id}/usage?limit=100`, `GET /api/v1/inventory/usage?from=&to=&limit=200`: ledger rows newest first (`InventoryUsageRecord`).
* Items carry `condition`, `createdAt`, `updatedAt`; `PUT /api/v1/inventory/{id}` also changes `minStockThreshold`, `manufacturer` / `manufacturerId`, `supplierId`, `condition`, `costInHUF`. A tenant caller names an existing manufacturer or supplier (id or name; an unknown name is `400`): manufacturers and suppliers are shared by every organisation, so only the platform scope adds one by name.
* Global (organisation-less) items are read-only for tenants (review r9 A-5): `PUT` / `DELETE /api/v1/inventory/{id}` and `use`, `restock`, `serialize`, `lifecycle` on such an item answer `403`; platform administrators change them.

---

### 1.6 Production Machines & Lines (`/api/v1/machine`)

#### Station writes and stations without an organisation

People a station names belong to its organisation (security review r10 A3-3): on `POST /api/v1/Machine`,
`POST /api/v1/Machine/{id}/sub-machines` (the parent's organisation) and `PUT /api/v1/Machine/{id}`, `spocUserId` and
`ownerUserId` must be existing users who are members of the station's organisation, and `preferredTechnicianId` is a
dedication: a member the caller may dedicate (dedication governance, as on `/api/v1/Delegation`). `400` (`InvalidInput`)
for an unknown user or a non-member, `403` (`AccessDenied`) for a governance violation; nothing is stored.

A station without an organisation (`organizationId: null`) is listed and read by every organisation but changed only in
the platform scope: for a tenant caller `PUT /api/v1/Machine/{id}`, `PUT .../status`, `POST .../decommission`,
`POST .../sub-machines` (the sub-station would take the parent's organisation), `DELETE .../sub-machines/{subId}`,
`PUT|DELETE /api/v1/machine/{id}/model`, `PUT .../model-3d`, `PUT .../component-telemetry/bindings` and
`POST /api/v1/Component/assign-part` on such a station answer `403` (`ApiError` `AccessDenied`) and change nothing.
A hierarchy change needs write access to both stations: `PUT /api/v1/Machine/{id}` with a `parentMachineId` of a
shared station, or detaching a sub-station from a shared parent, is `403` for a tenant too. Another organisation's
station is `404` as before.
A tenant places a station (`POST` / `PUT /api/v1/Machine`: `lineGroupId`, `subLineGroupId`, `projectGroupId`,
`businessUnitGroupId`) only in machine groups of the station's organisation or global ones; another organisation's or
an unknown group is `400` (security review r9 B-7). `POST /api/v1/Machine` by a caller without an active organisation
is `403` unless the caller holds plant-wide access, whose station then has no organisation (security review r9 B-12: it
used to be filed under the invented organisation `default`); `organization-types` likewise.

Controller bindings belong to both ends: `controllerIds` on `PUT /api/v1/Machine/{id}` (and `controlledMachineIds` on
`PUT /api/v1/ClientPc/{id}`) change only bindings whose other end the caller may change too. A tenant that adds or
removes a shared client PC (or shared station) there gets `403` and nothing changes; bindings left as they are, and
unknown or invisible ids, are not checked (ignored as before). Omitting `controllerIds` leaves the bindings untouched.

The floor-plan pin: `pinnedObjectHandle` on `PUT /api/v1/Machine/{id}` sets the pin (trimmed); an empty or blank
string unpins the station; omitting it (or `null`) leaves the pin as it is. `PUT /api/v1/ClientPc/{id}` treats a client
PC's pin the same way.

#### `POST /api/v1/Component/assign-part`

Puts an inventory part into a slot of a station (`ComponentManagement`): a new slot, or a swap on `existingComponentId`
(the previous part gets `previousPartDisposition`). The swap is recorded as the caller (part history
`swappedByUserId` / `swappedByUserName`, service journal author, usage ledger `performedBy`, all from the session);
`swappedByUserId` / `swappedByUserName` in the body are ignored. The part must be a spare part (not a station or a
client PC's reported hardware: `400`) of the station's organisation (`400` otherwise); a shared (organisation-less) part,
station or previous part is read-only for a tenant (`403`). Answers `ComponentPartAssignmentResult`; a refusal other
than `403` is `400` with `success: false` and the reason in `message`.

#### `PUT /api/v1/Machine/{id}/status`

`{ "status": "<value>" }`, any case, stored lower case. `active` and `maintenance` (maintenance on / off) need
`MaintenanceOperations`; `inactive`, and any status change of a retired (`decommissioned` / `dismantled`) station, need
`EndpointConfigManagement` (`403` `AccessDenied` otherwise). `decommissioned` and `dismantled` are refused (`400`
`InvalidInput`): a station is retired with `POST /api/v1/Machine/{id}/decommission` (`EndpointConfigManagement`, a
reason is required), because alert sweeps and predictive maintenance skip retired stations. Any other value is `400`.
A missing status is `400` (`MissingRequiredField`). Answers `{ id, status }`.

#### `GET /api/v1/machine/by-technology`

Retrieves machines and production stations grouped by engineering technology discipline: `Assembly`, `Test`, `SMT`, `Welding`, `Fastening`, `Dispensing`, and `Robotics`.

* **Response `200 OK`**:

```json
[
  {
    "technology": "Assembly",
    "stationCount": 133,
    "stations": [
      {
        "id": "024ca7de-eb1c-5af6-aad8-826caca2d75e",
        "name": "L01-OP10",
        "displayName": "Line 01 - Body Assembly Alpha - Station 10",
        "customIdentifier": "L01-OP10",
        "machineType": "Fitting",
        "groupId": "Line 01 - Body Assembly Alpha"
      }
    ]
  }
]
```

#### `GET /api/v1/machine/by-line`

Retrieves production lines with nested stations, controller associations, and health status indicators.

* **Response `200 OK`**:

```json
[
  {
    "line": "Line 01 - Body Assembly Alpha",
    "stationCount": 34,
    "stations": [
      {
        "id": "024ca7de-eb1c-5af6-aad8-826caca2d75e",
        "customIdentifier": "L01-OP10",
        "machineType": "Fitting",
        "technology": "Assembly",
        "isOnline": true
      }
    ]
  }
]
```

---

#### `/api/v1/machine/{id}/model` (station 3D model)

* `PUT` (multipart/form-data, field `file`; `EndpointConfigManagement`): stores or replaces the station's model (`.glb`
  binary glTF, `.gltf`, `.stl`; signature-checked, at most 50 MB) in `stored_files` and sets the station's
  `metadata.model3dUrl` to `/api/v1/machine/{id}/model`, which the station tree returns as `model3dUrl` (the inventory
  cache is invalidated). Answers `StoredFileDto`.
* `GET`: the model (`model/gltf-binary`, `model/gltf+json` or `model/stl`, `ETag` = SHA-256); `GET info`: its `StoredFileDto`.
* `DELETE` (`EndpointConfigManagement`): removes the file and `metadata.model3dUrl`. Deleting the station (`DELETE /api/v1/inventory/{id}`) deletes its stored model; models of stations removed otherwise go with the orphan sweep (ticket attachments above).
* `PUT /api/v1/machine/{id}/model-3d` `{ model3dUrl: string | null }` (`EndpointConfigManagement`): points the station at a model by URL without uploading; only same-origin paths (`/...`; no scheme, host, `//`, backslash, whitespace or control characters, at most 2048 characters, `400` otherwise); null clears it. Answers `{ model3dUrl }`.

#### `/api/v1/machine/{id}/component-telemetry` (per-component live values)

Station telemetry is station-level; bindings map station metrics (PLC-block metrics such as `temperature_c`, or routed
data points `dp.<symbol path>`) to components of the station's tree, whose CAD reference names the 3D node.

* `PUT bindings` (`EndpointConfigManagement`) `{ bindings: [{ componentId, metric, label?, unit? }] }` replaces every
  binding of the station (components must belong to it, metric `[A-Za-z0-9._~-]{1,64}`, at most 500); answers the stored
  list, as does `GET bindings`.
* `GET` -> `{ stationId, components: [{ componentId, componentName, functionalSlotIdentifier, cadHandle, deviceTag,
  values: [{ metric, label, unit, value, timestamp, source }] }] }`; `source` is `live` (the in-process telemetry
  buffer of this backend instance), `history` (the latest persisted minute) or null.

#### `/api/v1/MachineGroup`

Machine groups (business units, projects, lines, sub-lines, technology fleets, customer and manual groups). Reads are global; writes (`EndpointConfigManagement`) are scoped by the group's organization: platform administrators any group, an organization's groups its members, platform-managed groups (no organization) platform and engineering administrators.

* `GET` / `GET {id}`: `MachineGroupDto` (the group's columns, `groupType` as number plus `groupTypeName`, and `machineIds`: the explicit members from `machine_ids_json` and `machine_group_memberships`).
* `POST`, `PUT {id}`: `MachineGroupWriteDto` (`name`, `description`, `parentId`, `color`, `icon`, `leadEngineerId`, `leadEngineerName`, `groupType` as name or number, `interfaceContract`, `technologyKey`, `machineIds` or `machineIdsJson`, `machineTypes` or `machineTypesJson`, `organizationId`). `PUT` replaces the fields including `groupType`; members only when the body names them. Added members must be machines the caller can see (`400` with `unknownMachineIds`; members already in the group are not re-checked). New groups belong to the caller's active organization; only platform administrators pick another (or none with `""`) or move a group. `parentId` must name an existing group that is global or of the group's own organisation (`400` otherwise, security review r9 B-7).
* `POST {id}/members` `{ machineIds }`, `DELETE {id}/members/{machineId}`: add / remove explicit members (both stores; Lua `add_member` / `remove_member` use the same path).

### 1.7 Active Directory & OU Governance (`/api/v1/activedirectory`)

The browser calls the backend `ActiveDirectoryController` (`/api/v1/activedirectory/*`, `ItAdministration` policy, which honours the pseudo-IT-admin delegation) with the caller's session. Approval state lives in the backend table `ad_ou_governances`, the same table the import checks.

#### `GET /api/v1/activedirectory/ous`

Lists the (simulated; dev builds with dev features only, 404 from a release backend) Active Directory Organizational Units, read from the plant dataset `fixtures/enterprise_plant_dataset.json` (an empty list when the backend finds no dataset; the backend's `POST /api/v1/activedirectory/test-connection` then answers `status: "NoDataset"`), with their approval status and access level (`unapproved`, `read_only`, `read_write`). `organizationId` names whose approval applies: the caller's own organisation, or `null` for a global approval made by a platform administrator (tenants cannot change it; approving records their own) or for an unapproved OU. The security groups page (`/dashboard/security-groups`) marks global approvals *Global* and shows them read-only to callers without SystemAdministration (no approve / downgrade / revoke actions; `isGlobalOuApprovalReadOnly` in `app/utils/pki.ts`).

#### `POST /api/v1/activedirectory/ous/approve`

Approves, downgrades or revokes an OU. The backend records the caller as approver; there is no `approvedBy` field.

* **Request Body**:

```json
{
  "ouPath": "OU=Robotics,OU=VLAN10-Production,DC=factory,DC=corp",
  "accessLevel": "read_write",
  "notes": "Approved for full telemetry ingestion and edge configuration sync"
}
```

#### `POST /api/v1/activedirectory/preview-import`

Called by the browser on `/api/v1/activedirectory/preview-import` directly. Previews host names and tags for the selected OUs (simulated directory: dev builds only, like `ous`).

#### `POST /api/v1/activedirectory/import-hosts`

Called on `/api/v1/...` directly, like the preview. Imports candidate hosts into the fleet; hosts of OUs not approved for `read_write` are refused. A new host whose
`machineIdentifier` (trimmed) is already registered, in any organisation, or named twice in the request refuses the whole
import with `409` (`DuplicateEntity`); nothing is imported. The same for a new host whose `macAddress` is already registered.

Every host needs an `adOuPath` (`400`, `MissingRequiredField`, without one: the OU approval is what allows the import);
`hostname` must be a host name or an IP address and `ipAddress` an IP address, as on `POST /api/v1/ClientPc` (`400`).
A new host is a pre-registration (security review r10 A3-1): it has not reported (`lastOnline` stays `null`), and a
tenant's import carries the organisation's claim (`systemMetadata.OrganizationClaim`). The device's first message adopts
the PC without an organisation until a system administrator confirms the claim with
`PUT /api/v1/ClientPc/{id}/organization`, as for a registration by hand.

---

### 1.8 Dashboard Summary (`/api/v1/dashboard`)

#### `GET /api/v1/dashboard`

Returns high-level plant operational metrics (cached in L1 memory for 30 seconds).

* **Response `200 OK`**:

```json
{
  "totalUsers": 24,
  "activeClients": 18,
  "pendingAlerts": 2,
  "avgUptime": 99.85,
  "recentClients": [
    {
      "hostname": "ROBOT-CELL-01",
      "macAddress": "02:42:AC:12:00:03",
      "lastOnline": "2026-09-03T18:58:45Z",
      "isOnline": true
    }
  ],
  "securityEvents": [
    {
      "level": "Information",
      "source": "TwinCAT",
      "message": "Recipe sync completed for LINE-01-OP10",
      "timestamp": "2026-09-03T18:50:00Z"
    }
  ]
}
```

---

### 1.9 Predictive Maintenance & Telemetry Analytics (`/api/v1/analytics`)

Provides statistical Z-score anomaly detection, line and station-level OEE and Yield aggregations, and spatial floor plan telemetry feeds.

All analytics endpoints require authentication and are tenant-scoped through the EF Core organization filter
(`TenantScopeMiddleware`). Every value is computed from stored data; a value without a data source is `null`
and a collection without data is `[]` — no demo values are returned.

**Data sources:**

* Station production telemetry: PLC ADS blocks ingested over MQTT (`TelemetryIngestionService.ProcessPlcMemoryAsync`)
  whose `structured_value` carries recognised station fields (e.g. `fVibrationRms`, `nPartsProduced`, `nScrapParts`,
  `Availability`, `Performance`, `eState`). The block is attributed to the station bound to the sending IPC
  (`StationControllers`; with several bound stations the block's `StationId`/`MachineId` metadata selects one). The merged
  snapshot is kept in the distributed cache (`telemetry:station:{machineId}`, 24 h retention).
* Tickets: `MaintenanceTickets` (incident counts, MTTR, MTBF, SLA). The backend SLA rule is *open Critical ticket older than 12 h*.
* Trend series: the in-process Lua telemetry buffer fed by ingestion (last 200 samples per station metric).

#### `GET /api/v1/analytics/station-kpis`

One entry per visible machine. Production fields are `null` until the station's PLC reports them; ticket fields come from
open maintenance tickets bound to the machine.

* **Query Parameters**:
  * `lineId` (`string`, optional): Line machine-group id or line name.
  * `stationId` (`string`, optional): Machine id, floor-plan handle or custom identifier (exact match).
* **Response `200 OK`**:

```json
[
  {
    "stationId": "6f0c2f7e-3a52-4f1c-9d55-1f4e2b9a0c11",
    "handle": "3B4F",
    "name": "L01-OP030",
    "lineId": "a1d6c5f0-8a0e-4c1e-b0b3-9b3cf2d1e7aa",
    "lineName": "Line 1 - Pre-Assembly",
    "oee": 70.56,
    "availability": 90.0,
    "performance": 80.0,
    "quality": 98.0,
    "yield": 98.0,
    "partsPerHour": 142.0,
    "targetPartsPerHour": null,
    "cycleTimeSeconds": 25.4,
    "targetCycleTimeSeconds": null,
    "totalPartsProduced": 1000,
    "scrapParts": 20,
    "operationalStatus": "RUNNING",
    "activeTicketCount": 1,
    "criticalTicketCount": 0,
    "hasSlaBreach": false,
    "lastTelemetryAt": "2026-11-09T10:00:00+00:00"
  }
]
```

`operationalStatus` is the PLC-reported state (`RUNNING`, `IDLE`, `WARNING`, `FAULTED`, `MAINTENANCE`), `MAINTENANCE` for machines
whose status is `maintenance`, otherwise `UNKNOWN`. `yield` = (parts − scrap) / parts; `quality` falls back to `yield`;
`oee` falls back to A × P × Q when all three are known. Returns `[]` when the caller sees no machines.

Live updates for the same stations are pushed on `/hubs/maintenance` (see *Real-time events* below).

#### `GET /api/v1/analytics/kpis`

Line KPIs grouped by each machine's line group (lines without machines are omitted; `[]` without data).

* `incidentCount`: tickets on the line's machines in the last 30 days.
* `mttrMinutes`: mean `ResolvedAt − CreatedAt` of those tickets; `null` without resolved tickets.
* `mtbfHours`: observed mean gap between consecutive incidents per machine (machines with ≥ 2 incidents); `null` otherwise.
* `oee`, `availability`, `performance`, `quality`: mean over the line's stations reporting telemetry; `null` if none do.

```json
[
  {
    "lineId": "a1d6c5f0-8a0e-4c1e-b0b3-9b3cf2d1e7aa",
    "lineName": "Line 1 - Pre-Assembly",
    "oee": null,
    "availability": null,
    "performance": null,
    "quality": null,
    "mtbfHours": 24.0,
    "mttrMinutes": 45.0,
    "incidentCount": 3
  }
]
```

#### `GET /api/v1/analytics/trends`

Telemetry points for one station metric from the ingested history, with robust outliers, a linear regression against time,
moving averages and standard-deviation corridors. `points` is empty when nothing was ingested (or the machine is not visible to the caller).

* **Query Parameters**:
  * `machineId` (`string`): Machine id, custom identifier or name.
  * `metric` (`string`, default: `cycle_time`): a key from `availableMetrics` (`oee_pct`, `availability_pct`, `performance_pct`, `quality_pct`,
    `parts_per_hour`, `cycle_time_s`, `vibration_mms`, `temperature_c`, `power_kw`, `spindle_rpm`, `frequency_hz`) or an alias
    (`cycle_time`, `temperature`, `vibration`, `oee`, ...).
  * `range` (`string`, default: `8h`): `5m`, `15m`, `30m`, `1h`, `8h`, `24h`, `7d`, `all`.
  * `resolution` (`string`, default: `auto`): `auto` returns at most 500 points (per minute up to 8 h, 5-minute buckets for 24 h, hourly
    buckets for 7 days); `minute`, `5m`, `15m`, `1h`, `6h`, `1d` force a size (`minute` on 7 days is 10 080 points).
  * `recipeId` (`string`, optional): Accepted for compatibility. Recipe forecasting has no data source, so
    `recipeForecast` is `null` and `availableRecipes` is `[]`.
* `nominalValue` / `upperTolerance` / `lowerTolerance` are the catalog limits of the metric (configuration, not measurements).
* Source: the persisted per-minute history (`station_telemetry_minutes`, `source: "history"`), up to 7 days and the retention period. `aggregation` says what a point is: `minute` (the minute average, with `min` / `max`), `bucket` (mean, `min`, `max` and `count` of minutes of `resolutionSeconds` seconds, aligned to UTC) or `raw`. `measurementCount` counts the minutes the statistics were computed over; `availableMetrics[].sampleCount` and `bufferedSampleCount` count stored minutes. Without the history store (tests) the in-process Lua buffer is used (`source: "buffer"`, `aggregation: "raw"`).
* **Metrics offered**: measurements only. Cycle time is one metric, `cycle_time_s` in seconds, read from `cycle_time_s` or `cycle_time_ms` history; `cycle_time_ms` is still answered when asked for by key. Targets (`target_cycle_time_s`, `target_parts_per_hour`) are the `nominalValue` of their measurement and cumulative counters (`machine_hours`, `parts_produced`, `scrap_parts`) are ramps: both are answered by key but not listed in `availableMetrics`.
* **Zero as "no measurement"** (`zeroMeansNoMeasurement`, also per entry of `availableMetrics`): true for the cycle time, which a stopped station reports as 0. Those minutes (and a minute that touched 0 while stopping or starting) are left out of `points`, the statistics and the outliers; `excludedPointCount` counts them. Zero is a measured value for the OEE factors, throughput, power, speed, frequency, vibration and temperature. `gaps[]` (`from`, `to`, `minutes`, `reason`) lists the stretches without a measurement: `stopped`, or `noData` when nothing was stored for at least three resolutions; `gapCount` is the total (200 listed).
* **Regression** (`statisticalTrends`): least squares against time over the measurements. `slopePerHour` (unit `slopeUnit`, e.g. `s/h`), `linearRegressionIntercept` = the fitted value at `interceptAt` (the first point), `r2Score`, `windowHours`, `changeOverWindow`. `linearRegressionSlope` is the slope per point spacing, kept for clients that draw `intercept + slope * index`; it is exact only where no point is missing. `trendDirection`: `DriftingUp` / `DriftingDown` when the line changes by at least 5 % of the series' mean over the window and `r2Score` >= 0.1, else `Volatile` when `robustSigma` exceeds 12 % of the mean, else `Stable`. `movingAverages` and the corridors are aligned with `points`.
* **Outliers** (`outlierDetection.method: "hampel"`): each measurement is compared with the median of its 30 neighbours on each side (not further than an hour away at minute resolution) and flagged when it is more than 3.5 robust standard deviations (1.4826 x MAD, at least 0.5 % of the median) away: `Warning`, above 6 `Critical`. A level change moves the median with it and flags nothing. `zScore` on a point and in `detectedAnomalies[]` is that robust score, `expectedValue` the local median; a bucket is flagged when a minute inside it is. `detectedAnomalyCount` is the total (the 200 most extreme are listed).
* `GET /api/v1/analytics/fleet-stations` rows additionally carry `totalMachineHours` (the PLC's operating hours counter, metric `machine_hours`), `runtimeHoursInWindow` (how far it advanced in the window) and `runtimeMtbfHours` (that runtime per incident in the window).

#### `GET /api/v1/analytics/fleet-summary`

Fleet maintenance figures (`FleetSummaryDto`, `Dtos/AnalyticsDtos.cs`) for a look-back window (`windowDays`, query, optional). Figures without data are `null` and their sample size is reported next to them.

* `generatedAt`, `windowDays`, `totalMachines`.
* Controller connectivity: `controllerCount`, `controllersOnline`, `controllerOnlinePercentage` (agent connectivity, not production availability; `null` without controllers), `controllerOnlineWindowSeconds`.
* Incidents: `incidentCount`, `resolvedIncidentCount`, `averageMttrMinutes` (creation to resolution of resolved tickets).
* `averageMtbfHours` with `mtbfMachineCount`: mean gap between consecutive tickets per machine (repeat-incident interval, not runtime MTBF).
* `criticalSlaHours`: SLA target of Critical tickets (`TicketSlaPolicy`).
* SLA (tickets' `slaDueAt`): `slaTicketCount` (window tickets with a due date), `slaBreachedCount` (resolved after, or still open past, the due date), `slaCompliancePercentage` (`null` without such tickets), `slaWarnings` (open tickets `Breached` or `AtRisk` = less than 25 % of the window left, soonest due first, capped at 20: `ticketId`, `title`, `priority`, `machineId`, `machineName`, `slaDueAt`, `minutesRemaining`, `state`) and `slaWarningTotal`. `maintenanceBacklog.criticalBreached` and the stations' `hasSlaBreach` count open tickets past their due date (tickets stored before due dates existed: Critical and older than `criticalSlaHours`).
* `topFaultingMachines`: machine id, name, identifier, line, `incidentCount`, `openTicketCount`, `totalDowntimeMinutes`, `primaryAlarmCode`.
* `maintenanceBacklog`: `under24Hours`, `oneToThreeDays`, `overThreeDays`, `criticalBreached`.
* `stockDepletion` (worst first, capped) with `stockDepletionTotal`: part number, description, current stock, minimum threshold, criticality.

#### `GET /api/v1/analytics/fleet-stations`

Fleet analytics station list (`FleetStationsDto`): one row per tenant-visible machine. Query: `windowDays`, `includeDecommissioned` (default `false`).

* Envelope: `generatedAt`, `windowDays`, `windowStart`, stale-threshold settings (`telemetryStaleAfterSeconds`, `staleAfterMissedSamples`, `staleFloorSeconds`, `staleCeilingSeconds`), `controllerOnlineWindowSeconds`, `criticalSlaHours`, `stations`.
* Each station extends the station KPI overlay with grouping dimensions (organization, line, sub-line, project, business unit, machine type, cell type, lifecycle status), ticket figures for the window (`incidentCount`, `mttrMinutes`, `downtimeMinutes`, `lastIncidentAt`, `oldestOpenTicketAt`) and controller connectivity (`controllerCount`, `controllersOnline`, `controllerLastSeenAt`).
* `liveState`: `RUNNING | IDLE | WARNING | FAULTED | MAINTENANCE` (PLC state, telemetry fresh), `UNKNOWN` (fresh, no state), `STALE` (older than the station's own threshold: 3 missed samples of its learned interval, clamped 3 s to 5 min; see `staleAfterSeconds`, `sampleIntervalSeconds`, `telemetryAgeSeconds`), `OFFLINE` (every bound controller's agent sent its MQTT last will or stopped gracefully and no data arrived since), `NO_DATA` (never reported). Arrival times and learned intervals are shared between backend instances (`SharedStationFreshness`: stations with new blocks are published to Redis every 5 s as `freshness:station:{id}`, read without the L1 copy), so behind a load balancer every instance computes the same verdict, at most 5 s behind.

#### Real-time events (`/hubs/maintenance`)

Connections are placed in groups by the server from the caller's claims: organization members join `org:{OrgId}`,
platform administrators join `platform-admins`, callers without an organization join nothing. The hub has no
client-invokable methods. Every server-side event is sent to the owning organization's group plus `platform-admins`;
events for entities without an organization go to `platform-admins` only.

| Event | Arguments | Source |
| :--- | :--- | :--- |
| `TicketCreated` / `TicketUpdated` / `TicketDeleted` / `StatusChanged` | ticket / id | Ticket controller; Lua `tickets.update_status` and `tickets.escalate` send the same events through the same broadcaster (`ITicketChangeNotifier`) |
| `InventoryUpdated`, `TelemetryReceived` | IPC system info (`InventoryUpdated` only when the report changed inventory-relevant data; `TelemetryReceived` with every report) | MQTT system-info ingestion |
| `InventoryUpdated` | `source`, `hostname`, `macAddress`, `itemIds` (`Guid[]` or null) | Inventory controller: `InventoryCreated` (create, serialize), `InventoryChanged` (edit, stock movement, lifecycle), `InventoryDeleted` with the changed item ids and empty host fields; `InventoryImported` (machine import) and agent reports send no ids. Clients refetch their registry window when a loaded row, the row set or an unnamed change is involved, else only the counts. |
| `PlcMemoryReceived` | PLC block summary | MQTT ADS ingestion |
| `StationOscillationReceived` | `stationId`, `StationOscillationBroadcastDto` | ADS block with dynamics fields (vibration, rpm, power, temperature, cycle time, frequency): that block's values and its `source`; also an all-null sample for a source whose block lost its dynamics, carries no station field any more, or went stale |
| `StationTelemetryReceived` | `stationId`, `StationTelemetryBroadcastDto` | ADS block with production fields, or a source whose last production field is no data now (its PLC stopped reporting it, its block carries no station field any more, or it went stale) (merged snapshot values) |

Station payloads carry `stationId` (machine id), `handle` (floor-plan handle) and the values; a field without a value
is `null`, never a default. `StationTelemetryReceived` is the station's merged snapshot, so a `null` there is no data
now (never reported, or its PLC source stopped reporting it) and clients clear the value. `StationOscillationReceived`
is one block's values, so its `null`s also stand for other sources' quantities: clients clear a quantity on `null`
only for a sample of the `source` that last reported it (`source`: the PLC block's identity, opaque and stable: agent,
controller address and symbol). A sample with every quantity `null` says that source reports no dynamics any more.
A source goes stale when it has not reported for `Telemetry:Station:SourceStaleMissedReports` (3) of its report
intervals, at least that many PLC keep-alives (`Telemetry:PlcMemory:KeepAliveSeconds`), 60 s while its interval is not
known, at most 1 h (`Telemetry:Station:SourceStaleSeconds` sets one fixed window instead): a sweep every 5 s then
clears its fields in the snapshot (unless a fresh source reports them) and broadcasts the clear.
`timestamp` is Unix epoch milliseconds of the PLC sample.
Ingested station metrics are also fed to Lua `TelemetryChange` scripts (`ILuaAutomationService.EvaluateTelemetryChangeAsync`).

---

### 1.10 Copia Automation Git Webhook (`/api/v1/Copia/webhook`)

Receives automated Git commit notifications when PLC control logic or TwinCAT projects are pushed to Copia Automation repositories.

* **Headers**: `X-Copia-Signature: sha256=...`
* **Request Body**:

```json
{
  "event": "push",
  "repository": {
    "name": "PlantA_AssemblyLine_TwinCAT",
    "url": "https://copia.io/factory/planta-assembly"
  },
  "commit": {
    "sha": "41a5383f5d57acb6b65e6dfdf79ad6ae6ea8f49d",
    "message": "Update safety interlock logic for Robot Cell 01",
    "author": "controls.lead@factory.com",
    "timestamp": "2026-09-03T18:00:00Z"
  },
  "affectedAssets": [
    {
      "softwareAssetId": "b10a92f8-3c4d-5e6f-7a8b-9c0d1e2f3a4b",
      "controllerId": "e14b99f2-2b63-4c91-923a-59b43d2c1102"
    }
  ]
}
```

---

### 1.11 Search, PKI, Plugins and Logging

* `GET /api/v1/search?q=&kinds=&limit=`: global search (PostgreSQL `ILIKE` with `pg_trgm`) over `stations`, `controllers`, `tickets`, `users`, `inventory`. `q` needs at least 2 characters, `limit` is per kind (1-50, default 6). The user directory is visible to every signed-in user. `filters` (inventory kind): `manufacturer:Siemens|Festo,status:InStorage,itemType:HardwareComponent,condition:New` (manufacturer name or id; item types `HardwareComponent`, `PcHardware`, `SoftwareAsset`, `SoftwareComponent`; `|` = OR within a key, `,` = AND across keys; `400` for an unknown key); with filters the inventory kind also answers without `q` (filtered items by name). A station hit carries `groupId` (a machine group id, or a legacy free-text line name) and `groupName`, the name of the machine group `groupId` names (null for a legacy line name or an unknown id; group names are readable by every signed-in user, so this crosses no tenant boundary). Tickets match on the stored `ticketNumber`, title, assignee, tags, alarm code, description and station name; station names are resolved to station ids first (up to 500 per token, otherwise matched through the join), so with the GIN trigram indexes on those ticket columns (created by the baseline migration, `TrigramSearchIndexes`) a token is a BitmapOr of index scans: 0.9 ms instead of 255 ms measured at 100,000 tickets (29 MB of indexes).
* `/api/v1/certificatemanagement/*`: PKI. Trust store (`GET trust-store` (rows carry `organizationId`: the organisation an external CA is bound to, null for platform CAs; a tenant IT administrator gets the platform CAs and its own organisation's only, security review r9 D-4), `POST trust-store/import` (`{ pem, source, notes?, organizationId? }`: binds the imported AD / imported CAs to that organisation, `400` for an unknown one or for a CA already stored for another binding), `PUT trust-store/{id}/organization` `{ organizationId }` (`SystemAdministration`; null / empty = platform CA; `400` for a Heimdall CA or an unknown organisation, `404` for an unknown row; audited `TrustedCaOrganizationChanged`; certificates of a bound CA map only to its organisation's client PCs and members, security doc section 9), `trust-store/{id}/disable|enable`, `DELETE trust-store/{id}` (`204`; `409` for the active Heimdall CA), `GET trust-bundle`, `POST trust-bundle/push` (security doc section 9)), Heimdall CA (`root-ca/import`, `root-ca/self-signed`, `root-ca/subordinate/csr` and `/complete`), issuance (`POST issue` (kinds `user` and `computer`; `server` in any spelling or case, and the profile name `Heimdall-Server-Signing`, answer `400`: only the server issues its countersigning certificate; a tenant's `computer` certificate must name one of its own client PCs (host name, or an FQDN whose first label it is, and / or machine identifier; common name one of those) and no platform host name (`HEIMDALL_PLATFORM_HOSTNAMES`), else `400`; a tenant's `user` certificate names a member of its organisation: every `userPrincipalName` / `email` must be the e-mail of such a member (`400` otherwise, security review r9 D-3); `clientPcId` binds the certificate to that client PC and is accepted only for `computer` (`400` with `user`, for every caller) and, for a tenant, only for a PC of its own organisation (`404` for a shared, organisation-less one)), `POST generate` (same rules; `400`, no longer `500`, for a refused name)), `POST mqtt-device` `{ clientPcId, csrPem, validityDays? }` (the agent's MQTT device certificate, security review r10 C-1: issued as a `computer` certificate for the client PC's machine identifier and DNS host name from the request's public key only, same tenant rules as `issue` (`404` for a PC not the caller's, `400` for a PC without machine identifier or a bad request), and queued for the agent as `MqttClientCertificatePem` in a signed `SET_MASTER_POLICY`; answers `{ certificate, certificatePem (leaf and issuer), publicKeySha256, commandQueued }`, `commandQueued: false` without a signing key; compare `publicKeySha256` with the fingerprint the agent logs; audited `MqttDeviceCertificateIssued`; later certificates the agent renews itself over MQTT, section 2), `POST validate` (answers `trustOrganizationId`: the organisation the external CA of the chain is bound to), `POST {id}/revoke` `{ reason? }` (records `revokedAt`, `revocationReason` and `revokedBy`, the administrator; the first revocation's time and actor stay), OU rules and `sync-ou-certificates`. Anonymous: `GET crl?ca=&format=pem` (`application/pkix-crl`, or PEM), `POST ocsp` (`application/ocsp-request` -> `application/ocsp-response`) and `GET ocsp/{base64-request}`. Tenant IT administrators list, revoke and issue only for client PCs of their organization (certificates without a client PC stay visible).
  BFF (`/api/pki/*`, Nitro; `requirePolicy('ItAdministration')` before the backend call, and `SystemAdministration` as well for the writes to global trust, as in the backend: `POST ca/self-signed`, `ca/csr`, `ca/complete`, `root-ca/import`, `POST trust-store`, `trust-store/{id}/disable|enable`, `PUT trust-store/{id}/organization`, `DELETE trust-store/{id}`; input checked with the browser's rules in `app/utils/pki.ts`, records normalised to camelCase): `GET ca` (active Heimdall CA), `POST ca/self-signed {subject?}`, `POST ca/csr {subject?}` → `{id, subject, status, csrPem}`, `POST ca/complete {certificatePem, chainPem?}`, `GET|POST trust-store` (rows carry `organizationId`, null for a platform CA; `POST {pem, source: imported|ad, notes?, organizationId?}`), `POST trust-store/{id}/disable|enable`, `PUT trust-store/{id}/organization {organizationId}` (binds an external CA to an organisation, null / empty: a platform CA again; the backend's 400 / 404 pass through), `GET trust-bundle` (PEM text), `GET|POST certificates` (`POST {kind: user|computer, commonName?, userPrincipalName?, email?, hostname?, machineIdentifier?, clientPcId?, validityDays?, profileName?, csrPem?}`, answer `no-store`: the PKCS#12 key bundle is returned once), `POST certificates/{id}/revoke`, `POST validate`, `DELETE trust-store/{id}` (removes a trusted CA; `409` for the active Heimdall CA), `POST trust-bundle/push {organizationId?, allOrganizations?}` (`ItAdministration`, like the backend's `POST certificatemanagement/trust-bundle/push`, which it calls: a tenant IT administrator pushes to its own organisation's agents, only platform administrators may name another `organizationId` or `allOrganizations: true` (`403` otherwise); the backend reads its own trust bundle and queues a signed `SET_MASTER_POLICY` carrying only `TrustedCaCertificatesPem`; answers the backend's `{dispatchedCount, skippedCount, replacedCount, organizationId, bundleSha256}` plus a `message`; `503` without a signing key, `409` for an empty trust store). This is the manual re-push: every trust-store change (CA import, a new or completed Heimdall CA, disable, enable, delete) already queues the bundle for every organisation's agents automatically (`TrustBundleDistributor`). `GET trust-bundle` needs only a session (public CA data). Revocation is published: the BFF serves the backend's anonymous `GET /api/v1/certificatemanagement/crl`, `POST .../ocsp` and `GET .../ocsp/{base64-request}` unchanged (`server/api/v1/certificatemanagement/`; listed in `PUBLIC_API_ROUTES`). The page is `/dashboard/admin/pki` (Settings → Certificates & Trust).
* `POST /api/v1/pki/workstation-identity` (BFF only: `X-Heimdall-Service-Key` = `HEIMDALL_BFF_SERVICE_KEY`; 401 wrong key, 503 unset outside Development / Test): validates a computer certificate (PEM) and returns the mapped client PC and its bound stations (used by the kiosk terminal). Limited per kiosk (`RateLimiting:Reporters:KioskIdentity`, its certificate or client PC id), refused lookups per forwarded client address (`Reporters:KioskStationMiss`) and per forwarded address under the `workstation-identity` policy (`RateLimiting:WorkstationIdentity`, sized for many kiosks behind one NAT address); `429` with `Retry-After` past a limit.
* `POST /api/v1/terminal/tickets` (BFF only, same key): kiosk ticket `{ certificatePem? | clientPcId?, stationId, title?, description?, category?, errorCode?, priority?, isLineStop?, operatorName? }` for a station bound to the workstation; `201` with the ticket, `401` invalid certificate / unknown workstation, `403` station not bound.
* `POST /api/v1/plugin/inspect` `{ packageBase64 }` (`PluginManagement`): reads a package without registering it: `{ manifest, problems[], capabilities[], confinement: { level, declared, network: unrestricted|loopback|none, readOnlyPaths[], writablePaths[], mayStartProcesses, mayShowWindows, implies[] }, files[] }`, for review before the countersignature. The plugin endpoints need `PluginManagement` (the `EndpointConfigManagement` roles without the plant director).
* `POST /api/v1/plugin/signed`: (the manifest is validated first, `400` with the problems, among them a plugin id that is not a lower-case slug: `a-z`, `0-9`, `.`, `_`, `-`, starting with a letter or digit, not ending with `.`, at most 64 characters, no Windows device name; the response carries the same `confinement` summary) installs a plugin package carrying the calling user's signature; the backend verifies the signature, certificate chain and certificate-to-user mapping, then countersigns it and stores the bundle once. `403` when any check fails; `503` when signing or countersigning is unavailable (no signing key, the server certificate cannot be loaded); the previously registered version stays in place then.
* **Plugin ownership**: a plugin belongs to the organisation that registered it (a platform administrator's registration, and every plugin registered before the migration `PluginPackageOrganization`: platform, no organisation). Plugin ids are one namespace. A tenant caller lists and reads (`GET /api/v1/plugin`, `{id}`, `{id}/bundle`) its own and platform plugins only (another organisation's: `404`), registers new ids for its organisation, and replaces (`POST signed` with an existing id) or deletes (`DELETE /api/v1/plugin/{id}`) only its own: a platform plugin or another organisation's id answers `403` (`ApiError` `AccessDenied`), and so does a registration by a user without an organisation. A platform administrator's replacement keeps the owner. An organisation's plugin is pushed only to that organisation's client PCs, also by platform administrators (`404` otherwise); platform plugins go to any PC the caller may target.
* `POST /api/v1/plugin/{id}/push/agent/{clientPcId}` (`PluginManagement`): queues a signed `INSTALL_PLUGIN` command for the client PC and answers `{ message, commandId }`; `commandId` is the queued command's id as listed by `GET /api/v1/AgentCommand/{clientPcId}`, and the command records the caller as `createdBy`. `404` for an unknown plugin, an unknown client PC (or one of another organization; also a client PC without an organization unless the caller has `SystemAdministration`, as for `AgentCommand`) or one that never reported a machine identifier; `503` without signing key. `POST /api/v1/plugin/{id}/push/machine/{machineId}` does the same for every client PC of the machine and answers `{ message, commandIds: [] }` (one id per client PC that could be targeted; `404` when there is none).
* `GET /api/v1/AgentCommand/{clientPcId}?status=queued|delivered|completed|failed|all` (`EndpointConfigManagement`): the client PC's commands, newest first, `{ items: [{ id, type, status: queued|delivered|completed|failed, createdAt, createdBy, deliveredAt, completedAt, result, summary }] }`. `delivered` means the backend published the command on the device's `commands` topic (with the response to its next `system_info` report); a command whose publish failed stays `queued` for the following report. The agent then reports what it did on its `events` topic (source `AgentCommand`, contract `heimdall.command-result/1`: `type`, `nonce`, `outcome` `executed` / `failed` / `rejected`, `success`, `errorCode`, `message`, never the payload): the command becomes `completed` (`result`: the agent's message) or `failed` (`result`: its reason, e.g. a signature or clock rejection); the first outcome counts. `failed` with `result: "expired"` was never delivered. Commands of agents that do not report outcomes stay `delivered`; `completedAt` is not recorded. Payloads and signatures are never returned; `summary` is built on the server from the type and named non-secret payload fields, e.g. `Install plugin spindle-vibration-monitor 1.2.0` (plugin id and version from the pushed bundle's manifest), `Plugin heimdall.kiosk-browser: action navigate`, `Update the trust bundle`. `createdBy` is the user who queued the command (plugin pushes, trust bundle pushes, master policy pushes, configuration, file check, plugin control and diagnostic snapshot commands record it; null on older rows). The list reads only the first 8192 characters of each payload (cut in SQL). Once a command left the queue (delivered or dropped as expired), a payload longer than 4096 characters (a plugin bundle) is replaced in the database by a stub `{"$pruned":{"summary","length","sha256"}}`; the agent already received and verified the signed original, and the list keeps the same summary.
* **Agent request signature** (security review r10 C-1, `SECURITY_AND_COMPLIANCE.md` section 4 item 5): the agent HTTP endpoints (`crash-telemetry`, `recipe-changed`, `tickets/machine-raised`) accept a request signed with the key of the agent's MQTT device certificate instead of the shared agent key. Headers: `X-Heimdall-Device-Certificate` (the certificate, DER, base64), `X-Heimdall-Device-Timestamp` (Unix seconds, within 5 minutes of the server's clock), `X-Heimdall-Device-Nonce` (16 to 64 base64url characters, used once), `X-Heimdall-Device-Signature` (base64 RSA-PSS SHA-256 over the UTF-8 text `HEIMDALL-DEVICE-SIGNATURE-V1\n{METHOD}\n{path and query from /api/ on}\n{timestamp}\n{nonce}\n{lower-case hex SHA-256 of the body}`; `Heimdall.Contracts.Security.DeviceRequestSignature`). The certificate is checked like on the MQTT TLS listener (Heimdall CA, validity, registry, revocation, client PC and organisation). The device is the certificate's: a body or header naming another device answers `403`; any failure `401` (never a fallback to the shared key). Without a signature the agent key works under `MQTT_DEVICE_AUTHENTICATION`: refused (`401`) for a device pinned to its certificate and, in `CertificateOnly`, always.
* `POST /api/v1/DiagnosticSnapshot/crash-telemetry` (agent request signature or agent key `X-Heimdall-Agent-Key`; with a signature the report is stored for the certificate's device): stores an agent post-mortem crash report for the client PC whose machine identifier it names (host names are never matched), with a `Critical` `AgentCrash` agent event for that PC. A report without `machineIdentifier` answers `400` (`MissingRequiredField`; the agent sets it aside), one whose identifier no client PC has answers `404` (`ClientPcNotFound`) and nothing is stored: the agent keeps it and sends it again, so a crash before its first report is stored once that report registered the PC (for up to 7 days, then it sets the report aside). The agent never sends its host name as the identifier: a report written without an identity goes out with the agent's current one, or without any. `GET crash-reports` does not show tenant callers the rows earlier versions stored without a client PC and organisation. Answer `{ status: "Stored", id, receivedAtUtc }` only: the matched client PC and machine identifier are not echoed (the shared agent key would make it a lookup of other organisations' client PC ids). The agent reads only the status code.
* `POST /api/v1/DiagnosticSnapshot/recipe-changed` (agent request signature or agent key, as `crash-telemetry`): `{ machineIdentifier, fileName, changeType, checksumSha256, ... }`, a recipe file change the agent's recipe watcher saw; logged, answers `{ status: "Logged", changeType, checksum, recordedAtUtc }`.
* `GET /api/v1/admin/rate-limits` (`SystemAdministration`): `{ enabled, limits: { anonymous | auth | reports | workstation-identity | mqtt | crash-report | recipe-change | kiosk-ticket | machine-ticket | kiosk-station-miss | kiosk-identity: { permitLimit, windowSeconds } }, throttled: [{ scope, reporter, rejected, firstRejectedAt, lastRejectedAt }] }`. `scope` is the HTTP policy or the reporter category; `reporter` is the bucket (`user:<id>`, `agent:<machine identifier>`, `agent-ip:<address>`, `kiosk:...`, `ip:<address>` (also a client the BFF relayed with its service key without naming a kiosk, by the forwarded address), or the device / workstation / station / client address of a reporter limit; `kiosk-station-miss`: refused `terminal/stations/{key}` lookups of one client address). Entries stay for 15 minutes after the last rejection. Limited endpoints answer `429` with `Retry-After` (seconds) and `ApiError` `RateLimited` (3016); settings: `RateLimiting:*` in the configuration reference.
* `GET /api/v1/admin/mqtt-ingestion` (`SystemAdministration`): ingestion pipeline state (`rateLimited`: messages of devices over `RateLimiting:Reporters:Mqtt`, dropped before the queue) `{ connected, started, parallelism, devices, received, processed, failed, coalesced, dropped, overflowed, pending, pendingBytes, lastQueueDelayMs, maxQueueDelayMs }`; `overflowed` counts messages dropped because a device lane or the whole queue (`pendingBytes` payload bytes, bounded) was full. `deviceAuthentication` (null with an external broker): `{ mode (CertificateOrSharedKey | CertificateOnly), tlsListening, tlsPort, certificateSessions, sharedKeySessions, sharedKeyDevicesSinceStart, pinnedDevices, sharedKeyDevicesRecent (client PCs online in the last recentDays days that never connected with a device certificate), recentDays, refusedConnections, failedTlsHandshakes }`: the fleet's migration to device certificates. No BFF route or UI shows it yet.
* `GET /api/v1/DiagnosticSnapshot/crash-reports?clientPcId=&machineIdentifier=&limit=` (`EndpointConfigManagement`, newest first, limit 1-200, default 50): agent post-mortem crash reports. The BFF exposes it as `GET /api/diagnostics/crash-reports` (same query, caller's session); the client's details dialog (admin tab) lists the reports of that client PC.
* `POST /api/v1/SystemSettings/push-agent-master-policy` (`SystemAdministration`): body `{ policyJson, organizationId?, allOrganizations? }`. Queues a signed `SET_MASTER_POLICY` for the client PCs of `organizationId` (default: the caller's active organization; `400` when there is neither); every organization only with `allOrganizations: true`. Answers `{ message, dispatchedCount, skippedCount, organizationId }` (client PCs without machine identifier are skipped).
* `POST /api/v1/AgentCommand/{clientPcId}/update-config|file-check`: `404` for an unknown client PC or one of another organization, `403` for one without an organization unless the caller has `SystemAdministration`, `409` when it never reported a machine identifier, `503` without signing key. Commands are signed over their envelope (`architecture/SECURITY_AND_COMPLIANCE.md` section 4).
  `file-check` (`RemoteExecution`) takes the agent's path as a JSON string: checked for syntax only (no null bytes, control characters, URI scheme, traversal, DOS device names or executable extensions, at most 4096 characters; `400` otherwise) and queued as given, trimmed; the agent resolves it with its own platform's rules.
  `update-config` `{ config: { <AgentConfig property>: value, ... } }` (`EndpointConfigManagement`): `config` must be a JSON object (`400`). An endpoint manager changes operational settings only: `HeartbeatIntervalSeconds`, `HardwarePollIntervalSeconds`, `SessionHeartbeatSeconds`, `MaxSpoolDiskMb`, `MaxMemoryMb`, `MaxReportPayloadBytes`, `WatchdogEnabled`, `RecipeWatchDirectories`, `RecipeChecksumAlgorithm`, `PluginExecutionTimeoutSeconds`, `PluginRestartBackoffSeconds`, `PluginRestartBackoffMaxSeconds`, `PluginMaxConsecutiveFailures`, `DefaultExtensionTtlSeconds`, `ExtensionPayloadMaxBytes`, `Plugins`, `PlcDrivers` (any case), and `TrustedCaCertificatesPem` only with exactly the backend's current trust bundle (`GET certificatemanagement/trust-bundle`, the same certificates). Any other key (server key, trusted CAs, `BackendUrl`, authentication, MQTT / TLS, plugin policy switches and capabilities, directories, extension API, encryption and PII settings, unknown keys) needs `SystemAdministration`: `403` (`ApiError` `AccessDenied`) naming the keys. The agent's own refusal of weakening switches (`WeakensCommandSecurity`) still applies to everyone, and the agent rejects a whole update that names a key which is not a setting of its version (reported as the command's `failed` outcome, e.g. `SamplingIntervalSeconds is not a setting of this agent version; nothing was changed`).
* `GET/PUT/DELETE /api/v1/admin/logging[/levels]`: effective log levels, runtime overrides per category and output (`All`, `Console`, `File`), and the state of the bounded file logger.

### 1.12 Identity Settings, Security Groups & Automation

* `GET/PUT /api/v1/systemsettings/admin-role-delegation` (`SystemAdministration`): `{ heimdallAdminIsPseudoItAdmin, allowEngineeringAdminUserCreation }`. Both switches are off until an administrator saves them; a missing or malformed row reads as off here, in the effective read and in `DynamicSecurityGroupClaimsTransformer` (`AdminRoleDelegationSettings.Parse`).
* `GET /api/v1/systemsettings/admin-role-delegation/effective` (any signed-in user): the two switches plus `pseudoItAdminAppliesToCaller` (caller is `heimdall_admin`/`admin` and the switch is on) and `userCreationAppliesToCaller` (caller is `engineering_admin` and the switch is on).
* `GET/PUT /api/v1/systemsettings/mfa-policy` and `POST /api/v1/systemsettings/mfa-policy/evaluate` (`SystemAdministration`; `MfaPolicyController`): the MFA policy `{ enabled, defaultThreshold, rules: [{ id, targetType: role|group, targetName, forceMfa, timeoutThreshold: always|never|<n>h|<n>d|custom, customDays?, description? }] }` (system setting `Auth.MfaPolicy`, the default policy when unset) and the sandbox evaluation of `{ role, groups[], lastMfaAt? }` -> `{ mfaRequired, reason, matchedRuleTarget, appliedThreshold, expiresAt, isExpired }`. `GET /api/v1/systemsettings/mfa-policy/me?lastMfaAt=` (any signed-in user): the same result for the caller's session roles (never a request value); the account settings page shows it. Matching: a role rule's `targetName` matches a role by id or display name (`system_admin` = `SystemAdministrator`, `lead_engineer` = `LeadEngineer`: letters and digits compared case-insensitively, "administrator" = "admin"); of every rule that matches one of the caller's roles (or, in the sandbox, groups) the strictest threshold applies (`always` < `12h` < ... < `90d` < `never`), and only `forceMfa` rules count. Fail closed for `me`: a caller without a role or with a role that is not a Heimdall role gets the strictest of the default and every role rule. The session carries no directory groups, so group rules apply only in the sandbox. The web app has no other copy of the policy.
* `GET/POST /api/v1/automation-api-keys`, `DELETE /api/v1/automation-api-keys/{id}`, `POST /api/v1/automation-api-keys/verify` (`ItAdministration`): outside IT automation keys of the caller's active organization (platform administrators: all, and keys without organization). `POST` body `{ name, description?, systemType?, scopes?, organizationId?, expiresInDays? }` answers `201 { apiKey, rawKey }`; the raw key is never returned again. `DELETE` revokes (the key stays listed with `revokedAt`). `verify` takes `{ rawKey, requiredScope? }` and answers `{ valid, message, key? }`.
* `/api/v1/automation/security-groups/*`: authenticated only by an automation key (`X-Api-Key: hmd_auto_...` or `Authorization: Bearer hmd_auto_...`); `401` without a valid key, `403` without the scope. `GET mappings?identityProvider=&role=&organizationId=` (`security_groups:read`) answers `{ count, keyId, data }`; `POST evaluate` `{ groupIdentifiers[] }` (`security_groups:evaluate`) answers `{ inputCount, matchedMappings, resolvedRoles, targetOrganizations, resolvedOrganizationId }`. Writes (`security_groups:write`): `POST mappings` creates or updates (same identity provider, group and organization; `201` / `200` `{ created, keyId, mapping }`) with provenance `sourceTicketId` (alias `ticketId`), `sourceSystem` (default: the key's system type), `requestedBy`, `approvedBy`, `reason`; `PATCH mappings/{id}` (null fields unchanged) and `DELETE mappings/{id}`. A key bound to an organization only sees and writes that organization's mappings (`403` for another `organizationId`, `404` for another organization's id). Automation never maps to, changes or deletes a role that grants platform administration (`system_admin`, `heimdall_admin`, `admin`, `plant_director`); unknown roles are `400`. `POST sync` `{ userId | email, groupIdentifiers[] (at most 500), ticketId? }` (`security_groups:write`) enrols the user (`auth.user`; `404` when unknown) as `member` of every organization that an enabled mapping visible to the key assigns to one of the groups; additive (existing memberships keep their role, nothing is removed); organizations of mappings granting platform administration and unknown organizations are listed in `skipped`. Answer: `{ success, message, syncResult { userId, matchedGroups[], enrolledOrganizations [{ organizationId, organizationName, role, isNew }], skipped[] }, ticketReference, keyId }`. Every write is audited (`AUTOMATION_CREATE|UPDATE|DELETE|MEMBERSHIP_SYNC`, actor `automation-key:{id}`).
* `/api/v1/SecurityGroupMapping` (`ItAdministration`, session): `POST`/`PUT {id}` take `SecurityGroupMappingWriteDto` (the fields above, `sourceSystem` defaults to `Heimdall Web UI`, on `PUT` to the stored one; `requestedBy` / `approvedBy` in the body are ignored: `POST` records the caller (e-mail claim, else name or id) as both, `PUT` keeps the requester and records the caller as approver); mapping to, changing or deleting a platform-administration role needs `SystemAdministration`. An organisation (tenant IT administrator, or an organisation's automation key on `POST /api/v1/automation/security-groups/mappings`) manages only directory groups it already maps: a mapping of a group (same identity provider, case-insensitive) the organisation does not map yet, or a `PUT` that moves a mapping to such a group, answers `403` (`AccessDenied`). Directory groups cannot be attributed to an organisation (every organisation signs in through the same directory), so the first mapping of a group for an organisation is made by a platform administrator or a platform automation key (security review r10 A3-7: tenant A mapped tenant B's group and B's new sign-ins became members of A). Writes are audited (`CREATE|UPDATE|DELETE`).

### 1.13 Alert Rules (`/api/v1/alert-rules`, `/api/v1/alerts`)

Rules (`alert_rules`) belong to the caller's active organization; platform administrators may pick another organization or none (`organizationId: ""`, applies to every station). Reads are tenant-filtered; writes need `EndpointConfigManagement` (rules without organization: `SystemAdministration`).

* `GET/POST /api/v1/alert-rules`, `GET/PUT/DELETE /api/v1/alert-rules/{id}`: `{ name, description, isEnabled, conditionType, machineId?, metric, comparison, threshold, staleAfterSeconds, openTicketThreshold, ticketPriority, severity, cooldownSeconds (10-604800, default 300), organizationId }`. `conditionType`: `MetricThreshold` (needs `metric` = an ingestion metric key such as `oee_pct`, `temperature_c`, `vibration_mms`, plus `comparison` `GreaterThan|GreaterOrEqual|LessThan|LessOrEqual|Equal|NotEqual` and `threshold`; evaluated on every ingested station sample), `TelemetryStale` (`staleAfterSeconds`; stations that reported before and went silent) and `OpenTickets` (`openTicketThreshold`, optional `ticketPriority`); the last two run in the 30 s alert sweep. `severity`: `Info|Warning|Critical`.
* `GET /api/v1/alerts?machineId=&since=&unacknowledged=&limit=` (newest first, at most 500) and `POST /api/v1/alerts/{id}/acknowledge` (`MaintenanceOperations`; an alert of a station without an organisation is acknowledged only in the platform scope, `403` for a tenant, security review r9 D-6).
* `GET /api/v1/telemetry/user-metrics` (any signed-in user) and `PUT` (`EndpointConfigManagement`; `TelemetryUserMetricsController`): the active organisation's user-defined telemetry metrics, the names the alert rule editor offers besides the built-in ones: `[{ id?, key, name, description?, unit, category, dataType?, updateFrequencyMs?, sourceType, pathOrSymbol?, nominalValue?, upperTolerance?, lowerTolerance?, createdAt?, updatedAt? }]`. `PUT` replaces the list (at most 200; `key` 1-64 of `[a-z0-9_]`, unique; `name` (at most 128) and `unit` (at most 32) required; `category` required, at most 64; `id` optional, 1-64 of `[A-Za-z0-9_.:-]`; `dataType` optional, one of `Boolean`, `Int`, `Float`, `String`; `sourceType` 1-32 of `[A-Za-z0-9_]`; `description` and `pathOrSymbol` at most 512; no control characters in `name`, `unit`, `category`, `pathOrSymbol`; request body at most 1 MiB (`413` beyond); `400` otherwise and without an active organisation, which reads an empty list). `GET` answers an `ETag` for the stored version; a `PUT` with `If-Match` (that `ETag`) replaces the list only while it is still that version, else `412` `ConcurrencyConflict` (2011): reload and apply the change again. Without `If-Match` the replace is unconditional (last writer wins), so a read-change-replace client should send it. Stored in the system setting `Telemetry.UserMetrics:{organisationId}` (no table of its own). The BFF's `/api/telemetry/metrics` (GET; POST and DELETE need `EndpointConfigManagement`) and `/api/telemetry/catalog` merge them with the built-in metrics; a backend refusal is passed on. `/api/telemetry/metrics` carries the version end to end: its GET answers the backend's `ETag`, a POST or DELETE with `If-Match` (that `ETag`, as the web app sends it) is refused with `412` `ConcurrencyConflict` when the stored list is another version, and the BFF saves the changed list with `If-Match` of the version it read (a save in between is the backend's `412`, relayed); a successful change answers the new `ETag`.
* `GET /api/v1/telemetry/templates` (any signed-in user) and `PUT` (`EndpointConfigManagement`; `TelemetryTemplatesController`): the active organisation's saved telemetry templates (data point recipes, the web app's `TelemetryTemplate` objects), a JSON array. `PUT` replaces the list: at most 200 objects, each with a unique `recipeId` of 1-128 characters without control characters (the rest of the object is stored as sent), request body at most 2 MiB; `400` otherwise and without an active organisation, which reads an empty list. Stored in the system setting `Telemetry.Templates:{organisationId}`. An organisation that has not saved a list yet reads the former platform-wide setting `TelemetryTemplates` (SystemAdministration, until 2026-11-26), so templates saved before stay visible until its first save. The BFF's `/api/telemetry/templates` (GET; PUT and POST replace) passes the call on as the caller.
* A firing rule stores an `alert_events` row and sends SignalR `AlertRaised` (`AlertRaisedBroadcastDto`) to the station's organization group and platform administrators. One alert per rule and station per cooldown (in-memory check, plus the newest stored alert after a restart or from another instance). Rule changes apply on this instance at once and on others within 30 s (`AlertRuleCache`).

### 1.14 Lua Automation (`/api/v1/lua`)

The REST endpoints that manage and run scripts. The Lua side (every function a script can call, its arguments, results,
refusals, required rights and dry-run behaviour, the triggers and their context globals, the browser and agent
runtimes) is the **[Lua reference](LUA_REFERENCE.md)**.

* `POST /api/v1/lua/execute` (`EngineeringAdministration`) `{ code, context?, dryRun = true }`: the editor / KPI test run. A **dry run** by default: reads (`machines.get`, `tickets.list`, `telemetry.get_history` ...) see live data, writes are recorded and not applied (the recorded operations: [Lua reference 3.6](LUA_REFERENCE.md#36-dry-runs)). A write answers what the real one would when its target exists and the run's access allows it (the code runs with the caller's own rights, dry or real; a stored script's dry run admits its run-as user like a real run), and a ticket created in the run can be read back by id; other reads do not see recorded writes. The script sees the global `context_dry_run = true`. `dryRun: false` executes the writes for real. The web app's script editor (`/dashboard/scripts`) test-runs dry and lists `recordedWrites` (and `droppedWrites`); its **Run for real** button (EngineeringAdministration roles, with a confirmation) sends `dryRun: false`. `POST /api/v1/lua/scripts/{id}/run?dryRun=true` dry-runs a stored script (`useLuaExtensions().runScript(id, ctx, { dryRun: true })`).
* `POST /api/v1/lua/scripts/{id}/run?dryRun=` (`RemoteExecution`): runs a stored script, for real unless `dryRun=true` (a dry run leaves `lastExecutedAt` / `lastExecutionSuccess` unchanged).
* Result (`LuaExecutionResult`): `{ success, returnValue, output, error, duration, logs, dryRun, recordedWrites: [{ operation, target, arguments, wouldSucceed, reason }], droppedWrites }` (`reason`: why the real run's access would refuse a write, else null); at most 500 writes are recorded per run, `droppedWrites` counts the rest.
* UI-extension scripts are executed dry when the extension registry is (re)built; invoking an extension action runs for real.
* UI extensions may carry a browser script: `props = { client_script = [[ ... ]] }` on `ui.register_action`, `ui.register_badge` or `ui.register_banner` is returned in `properties.client_script`. The web app runs it in the viewer's browser (wasmoon, read-only API, [Lua reference 5](LUA_REFERENCE.md#5-browser-client-scripts)) instead of calling `invoke`; extensions without one keep using `POST /api/v1/lua/ui-extensions/{id}/invoke`.

**Run-as identity and access requests.** A script runs as its last editor (`runAsUserId` / `runAsUserName` on the script, server-owned; a schedule's runs as the schedule's last editor). Every real run (trigger, schedule, run now, manual, UI action) resolves that user when it starts: a deleted or suspended user, a role without `RemoteExecution`, or a user who left the script's organisation (a global script needs `PlantWideAccess`) makes the run fail with `Run refused: ...` in the result and the run history. Inside the run each write needs the right the REST API asks for the same write, in the row's organisation: `machine_groups.write` and `machines.write` (`EndpointConfigManagement`), `tickets.write` and `tasks.write` (`MaintenanceOperations`), `personnel_groups.write` (`DelegationManagement`); a refused write returns `false` / `nil` and adds an `[access] ...` line to the run's output (`tickets.create` fails the run). A scheduled run with targets sees and changes only those stations (and the members of the target machine groups), their tickets and the target groups. A script without a run-as user (saved before identities, or by a caller without an account) keeps the earlier behaviour: machine-group writes on platform-managed groups only. Trigger runs reuse a resolved identity for up to 15 s.

**System user for premade scripts.** Seeded scripts (`created_by` `demo-seed` from `scripts/seed_demo_data.py`; the product bundles no scripts) run as the built-in system user: `runAsUserId` `system:lua`, `runAsUserName` `System`, and `runAsIsSystem: true` on the script (and on `LuaScheduleDto` when a schedule falls back to the script's run-as user). It is not an account (no `auth.user` row: no sign-in, in no user list) and holds exactly `RemoteExecution`, `PlantWideAccess` and `MaintenanceOperations`, i.e. the rights `tickets.write` and `tasks.write` in every organisation and no machine, machine-group or personnel-group writes; a premade script that needs one of those gets it through an access request like any script. Seeders write it; at start the backend assigns it to premade rows that have no run-as user and were never saved since seeding (`updated_at = created_at`). The API never accepts a run-as user from a request body: saving a premade script as a signed-in user makes it run as that user from then on (`runAsIsSystem: false`); a caller without an account who changes its source leaves it without a run-as user. Scripts people wrote that have no run-as user keep the restricted behaviour.

* `GET /api/v1/lua/access-rights[?scriptId=<guid>]`: the rights and the policy each stands for (`[{ right, requiredPolicy, alreadyHeld }]`). With `scriptId`, `alreadyHeld` is true when that script's run-as user holds the right in the script's scope or a grant is in force, i.e. when filing a request for it would answer 409 for that reason (a pending request is not "held"). The script must be readable by the caller: 403 without `RemoteExecution`, 404 outside the caller's organisations. Without `scriptId` the flag is false.
* `POST /api/v1/lua/scripts/{id}/access-requests` (`EngineeringAdministration`) `{ right, reason (10-2000 chars) }` → `201` `LuaAccessRequestDto`. `409` when the script has no run-as user, the run-as user already holds the right, or a request / grant for it is open. Refusals of the access-request endpoints (`400`, `403`, `404`, `409`) are `ApiError` bodies whose `message` is the reason (`details` repeats it), e.g. `409` `{ code: 2005, codeName: "DuplicateEntity", message: "A request for personnel_groups.write on this script is already waiting for a decision: filed by Erin Engineer on 2026-11-16 19:02 UTC. It can be decided or cancelled, not filed again.", details: <the same> }`; who filed it and when are left out (`... is already waiting for a decision.`) when the caller's organisation scope does not show that request. Already held: `The script's run-as user '<name>' already holds <right> in the script's scope: no grant is needed.` / `The script already has <right>.`
* `GET /api/v1/lua/scripts/{id}/access-requests?status=` (`RemoteExecution`), `GET /api/v1/lua/access-requests?view=mine|approvals|all&status=` (signed in): `LuaAccessRequestDto[]` `{ id, scriptId, scriptName, organizationId, right, reason, status: Pending|Approved|Rejected|Revoked|Cancelled|Invalidated, requestedBy*, decidedBy*, decisionNote, expiresAt, closedBy*, closedNote, inForce, canDecide, cannotDecideReason }`. `approvals` lists the pending requests the caller may decide.
* `POST /api/v1/lua/access-requests/{id}/approve` `{ note?, expiresAt? }`, `/reject` `{ note? }`: a manager of the script's organisation (`OrganizationManagement` and a member) or a platform administrator (`SystemAdministration`; the only approvers for global scripts). `403` for the requester, for the user the script runs as, and (approve) for an approver who does not hold the right in that scope. `409` when the script's source changed since the request was filed (the request becomes `Invalidated`).
* `POST /api/v1/lua/access-requests/{id}/revoke` `{ note? }` (the same approvers, or the requester) and `/cancel` (the requester, while pending).
* A grant applies to writes in the script's own scope (its organisation; rows without an organisation for a global script), for the source it was approved for (SHA-256): saving the script with another source invalidates its pending requests and grants. Every step writes an audit log row (`LuaAccessRequestFiled`, `...Approved`, `...Rejected`, `LuaAccessGrantRevoked`, `...Cancelled`, `...Invalidated`) and sends SignalR `LuaAccessRequestChanged` (the DTO) to the script's organisation group and platform administrators. The BFF forwards all of it under `/api/v1/lua/...`.

**Scheduled scripts.** A script with the trigger `Scheduled` runs on its schedule (`lua_script_schedules`, one per script) through the hosted `LuaScheduleRunner`, in its owner's scope like trigger runs, with the schedule's time budget; every run is recorded in `lua_script_runs`. Reading requires `RemoteExecution`, changing a schedule `EngineeringAdministration`; a tenant sees its own and global scripts, and a global script's schedule is read-only for it (`403`). Unknown or invisible scripts answer `404`; validation errors `400` with `message`.

* `GET /api/v1/lua/schedules` (`RemoteExecution`): `LuaScheduleDto[]` of every visible script whose trigger is `Scheduled` or that has a schedule, soonest next run first.
* `POST /api/v1/lua/schedules/preview` (`RemoteExecution`) `{ kind: Cron|Interval, cronExpression?, intervalSeconds?, timeZone?, startsAt?, endsAt?, count = 5 (1-20) }` → `{ timeZone, nextRuns[] }` (UTC instants). `400` with the reason for an invalid expression (5 fields: minute hour day-of-month month day-of-week; macros `@hourly`, `@daily`, `@weekly`, `@monthly`, `@yearly`), an unknown time zone, an interval below `Lua:Scheduling:MinIntervalSeconds` or a window whose end is not after its start.
* `GET /api/v1/lua/scripts/{id}/schedule` (`RemoteExecution`): `LuaScheduleDto` `{ scriptId, scriptName, organizationId, scriptScheduled, scriptActive, configured, kind, cronExpression, intervalSeconds, timeZone, startsAt, endsAt, enabled, missedRunPolicy, timeoutSeconds, maxTimeoutSeconds, targetStationIds, targetMachineGroupIds, nextRunAt, lastRunAt, lastRunStatus, running, updatedAt, updatedBy }`; `configured: false` with the defaults when the script has no schedule.
* `PUT /api/v1/lua/scripts/{id}/schedule` (`EngineeringAdministration`) `{ kind, cronExpression?, intervalSeconds?, timeZone? (default: the zone of the script's organisation, else Lua:Scheduling:DefaultTimeZone), startsAt?, endsAt?, enabled = true, missedRunPolicy: Skip|RunOnce, timeoutSeconds? (1..MaxTimeoutSeconds), targetStationIds?, targetMachineGroupIds? (at most 100 each) }` → the saved `LuaScheduleDto`. The next run is computed from now (`400` when the schedule never runs again). `409` when a run changed the row at the same moment (retry).
* `DELETE /api/v1/lua/scripts/{id}/schedule` (`EngineeringAdministration`): `204`; the run history stays until retention.
* `POST /api/v1/lua/scripts/{id}/schedule/pause` and `/resume` (`EngineeringAdministration`): → `LuaScheduleDto`. Resuming continues from now; occurrences during a pause are not caught up.
* `POST /api/v1/lua/scripts/{id}/schedule/run-now` (`RemoteExecution`): runs the script now, for real, in its owner's scope (with the schedule's time budget and targets when it has one; works while paused), records the run and returns `LuaScriptRunDto`. `409` while a run of the script holds the schedule's lease.
* `GET /api/v1/lua/scripts/{id}/runs?page=1&pageSize=20` (`RemoteExecution`, `pageSize` up to 100): `{ items: LuaScriptRunDto[], total, page, pageSize }`, newest first. `LuaScriptRunDto`: `{ id, scriptId, scriptName, organizationId, trigger: Schedule|CatchUp|RunNow, scheduledFor, startedAt, finishedAt, status: Running|Succeeded|Failed|TimedOut|Skipped, durationMs, output (at most 8000 characters), error (4000), writesApplied, triggeredBy }`.
* SignalR (`/hubs/maintenance`): `LuaScriptRunFinished(LuaScriptRunDto)` after every recorded run, to the connections of the script owner's organisation whose user holds `RemoteExecution` (group `org-remote-execution:{id}`, joined at connect time, the audience of the REST runs) and platform administrators (global scripts: administrators only). Security review r10 C-3: it used to go to the whole `org:{id}` group, operators and technicians included.
* Semantics: cron expressions are evaluated in the schedule's IANA zone (Cronos; DST aware: a local time skipped in spring runs at the first instant after the gap, a repeated one in autumn runs once); intervals are absolute and aligned to `startsAt`, else to the Unix epoch (every 15 minutes = :00/:15/:30/:45 UTC). Only enabled schedules of active scripts whose trigger is `Scheduled` run. A due schedule is claimed by advancing `nextRunAt` and taking a lease in one update guarded by the row's `version`, so several backend instances never run an occurrence twice; the lease (budget + 60 s) also prevents overlapping runs and lapses when its instance dies. An occurrence noticed more than `MissedRunGraceSeconds` late follows `missedRunPolicy`: `Skip` records one `Skipped` run naming how many occurrences were missed, `RunOnce` runs once with trigger `CatchUp`. The script sees `context_trigger = "Scheduled"`, `context_run_trigger`, `context_run_id`, `context_scheduled_for` (ISO), `context_schedule_time_zone`, `context_target_station_ids` and `context_target_machine_group_ids`. History is pruned to `MaxRunsPerScript` per script and `RunRetentionDays`.

---

### 1.15 Skills Catalogue, Ticket Error Templates and Parts Catalogue

Both are organization-scoped tables: a tenant reads its own entries plus shared ones (`organizationId: null`) and
writes only its own; shared entries are written by platform administrators, who may also pass `organizationId` on
create. A caller without an active organization gets `403` on writes.

* `/api/v1/skills` (writes: `SkillsManagement`). `GET catalog` -> `SkillDefinitionDto[]` `{ id, code, name, description,
  category, issuer, validityMonths, createdAt, organizationId }` (`category` by name: `Certification`,
  `TechnologyKnowHow`, `MachineAuthorization`, `SafetyClearance`); `POST catalog` (code upper-cased, unique per
  organization, `409` otherwise), `PUT catalog/{id}` (name, description, category, issuer, validity), `DELETE
  catalog/{id}` (with its certifications). `GET user?userId=` and `GET user/{userId}` -> `PersonnelSkillDto[]` `{ id,
  userId, userName, skillId, skillCode, skillName, category, certifiedAt, expiresAt, certificateNumber, verifiedBy,
  isExpired, organizationId }`; `POST user` `{ userId, skillId, certificateNumber?, verifiedBy?, expiresAt? }` certifies or
  renews; `DELETE user/{id}`; `GET qualified?skillCodes=A,B` -> user ids holding all of them.
* `/api/v1/ticket-templates` (writes: `FunctionalSettingsManagement`). `GET ?category=&machineType=&search=` (alias `q`)
  -> `{ templates, total, categories, errorGroups }`; `GET {id}`; `POST`, `PUT {id}`, `DELETE {id}`; `POST
  import?organizationId=` takes up to 1000 templates and upserts them by id, then error code, then numeric code ->
  `{ created, updated (got a new version), rejected[], unchanged, catalogRevision }` (409 when the result would give two
  definitions one name or number). `TicketErrorTemplateDto`: `{ id (GUID), category (Prevention|Error|Improvement|ETC),
  errorGroup, errorCode (symbolic name, unique per organization, upper-cased), numericCode (optional, unique per
  organization), currentVersion, contentHash (read-only), shortDescription, detailedDescription, targetKanbanState,
  externalEscalationTarget, defaultTags[], sampleFbState { blockName, state, subState, errorCode }, sampleTelemetryKeys[],
  affectedMachineTypes[], assignedTechnologies[], assignedMachineGroups[], assignedMachineIds[], organizationId, updatedAt }`.
  `sampleFbState.errorCode`, when set, must be an IEC 61131-3 integer literal (`4012`, `-7`, `16#4330`, `2#1010_0001`;
  at most 40 characters), else `400` (review r10 D-5: the TwinCAT export writes it into PLC source).
  Versioned (docs/plc/ERROR_REPORTING.md): every content change records an immutable version and a new catalog revision.
  Writes of one catalog (create, update, delete, import) run one at a time (a PostgreSQL advisory lock per catalog), so
  simultaneous writes all succeed with consecutive revisions.
  `GET {id}/versions` (newest first; also for deleted definitions) and `GET {id}/versions/{version}` ->
  `{ definitionId, version, catalogRevision, errorCode, numericCode, category, errorGroup, shortDescription,
  detailedDescription, changeKind, isRetired, contentHash, validFrom, createdBy, organizationId }`; `GET
  catalog?organizationId=&limit=` -> `{ organizationId, revision, definitions, revisions[] { revision,
  changedDefinitions, source, createdBy, createdAt } }`; `GET resolve?code=&number=&name=&catalogVersion=&errorVersion=`
  -> `{ resolution (CatalogRevision|Current|History|Unresolved), definitionId, version, catalogRevision, definition }`.
* `/api/v1/parts-catalogue` (reads: authenticated; writes: `ComponentManagement`): the parts-inventory catalogues,
  organization-scoped like the ticket templates (own plus shared entries; shared ones written only by platform
  administrators; 403 without an active organization). Entries are addressed by their catalogue `id` (the former BFF
  string id, `[A-Za-z0-9][A-Za-z0-9._:-]*`), unique per organization; the caller's own entry wins over a shared one,
  a new id may not clash with a shared one (409), other tenants' ids are never consulted.
  * Suppliers: `GET suppliers`, `GET suppliers/{id}`, `POST suppliers` (id optional, generated `supp-xxxxxxxx`),
    `PUT suppliers/{id}` (replaces the fields), `DELETE suppliers/{id}`. `InventorySupplierDto`: `{ id, name, website,
    contactPerson, email, phoneNumber, leadTimeDays (default 7), address, notes, organizationId, createdAt, updatedAt }`.
  * Asset templates: `GET asset-templates`, `GET asset-templates/{id}`, `POST asset-templates` (id optional, generated
    `tmpl-<name slug>-xxxx`; parent must exist, no cycles), `PATCH asset-templates/{id}` (given fields only,
    `fixedFields` merged key by key, `extendsTemplateId: ""` removes the parent), `DELETE asset-templates/{id}` (409
    while another template extends it or inventory items were logged from it, counted across organisations).
    `InventoryAssetTemplateDto`: `{ id, uuid (row id, read-only; items carry it as templateId), name, topLevelCategory (Hardware|Software), extendsTemplateId, identifierPattern,
    sequentialCounter, description, icon, fixedFields {}, instanceSpecificFieldsSchema [], tags[], organizationId,
    createdAt, updatedAt }` (no `instances`).
    `POST asset-templates/{id}/next-identifier` (`ComponentManagement`) reserves the next instance number: one atomic
    `UPDATE ... SET sequential_counter = sequential_counter + 1 ... RETURNING` (no lost updates across requests or
    backend instances) and returns `{ identifier, counter }`, `identifier` being the pattern with `{number}` (4-digit
    zero padded, as the BFF numbered) and `{uuid}` filled in, `counter` the new `sequentialCounter`. An unused number
    leaves a gap. `{id}` is the key or the `uuid`. Works on shared templates too (their counter is shared by every organisation); 404 for an invisible template.
  * Spare-part policies: `GET spare-part-policies?machineId=&partId=`, `GET spare-part-policies/{id}`, `POST`
    (id optional, generated `sp-xxxxxxxx`), `PUT spare-part-policies/{id}` (replaces the fields), `DELETE`.
    `SparePartPolicyDto`: `{ id, machineId, machineName, partId, partName, customIdentifier, unitsPerMachine,
    fractionalRatio, minQuantity, minQuantityScalar, upperBoundQuantity, upperBoundCostEur, activeMachinesInProduction,
    unitPriceEur, alternatePartIds[], organizationId, updatedAt }` plus the computed `effectiveMinQuantity` (round(min ×
    scalar, 2)) and `requiredSparesCalculated` (ceil(active × ratio), at least ceil(effectiveMin), capped by
    `upperBoundQuantity` and floor(`upperBoundCostEur` / `unitPriceEur`), at least 1); when `partId` is a backend
    inventory item id visible to the caller also `onHandSpares` (in storage: `stockQuantity` of a stock item, else 1),
    `alternativeSparesAvailable`, `coverageStatus` (surplus | covered | shortage | critical) and
    `totalHoldingValuationEur` (null otherwise).
  * `POST import?organizationId=` `{ suppliers[], templates[], sparePartsPolicies[] }` (at most 1000 per section; the
    `templates` and `sparePartsPolicies` arrays of `fixtures/canonical_inventory_dataset.json` import as they are,
    computed fields ignored) upserts by id within the target organization (the caller's; platform administrators
    choose, none = shared) -> `{ suppliers { created, updated }, templates { ... }, sparePartsPolicies { ... },
    rejected[] }`; invalid entries, templates whose parent is neither imported nor visible, and ids of shared entries
    are rejected per entry.

### 1.16 Task Tracking: Linked Tasks, Task Board, Tracker Connections

Setup and behaviour: [Task Tracker Integration](../guide/TASK_TRACKER_INTEGRATION.md). Links follow the ticket's tenant visibility (`404` for tickets outside the caller's organization). Status categories: `ToDo`, `InProgress`, `Done`, `Unknown` (blocks like an open task). Errors are `ApiError` bodies (`400` invalid key / unknown task / wrong organization, `409` duplicate, `502` `TaskTrackerUnavailable` when a tracker refuses to create).

**Linked tasks** (`/api/v1/tickets/{ticketId}/task-links`; reads: any signed-in caller, writes: `MaintenanceOperations`)

| Method | Path | Body / answer |
| --- | --- | --- |
| `GET` | (none) | `{ ticketId, ticketStatus, canClose, closureBlockedReason, links: [TicketTaskLink] }` |
| `POST` | (none) | `{ keyOrUrl, connectionId?, provider?: "heimdall", blocksClosure?: true }` -> `201` link. Without `connectionId` the key is a board task (`TASK-000012` or id). The task is read once; if the tracker is unreachable the link is kept with `Unknown` and `lastSyncError`. |
| `POST` | `create` | `{ connectionId?, title?, description?, assignee?, dueAt?, priority?, severity?, projectKey?, issueType?, blocksClosure? }` -> `201` link: a board task, or a Jira issue (`connectionId` of a Jira connection; default project / issue type of the connection). A board task's priority defaults to the ticket's (Medium when not on the scale), its severity to Critical for a line-stop ticket, else Moderate. |
| `PATCH` | `{linkId}` | `{ blocksClosure }` -> link. `blocksClosure: false` on a link whose task is not done needs `DelegationManagement` (leads and managers; `403` otherwise, review r9 A-6), and so does `DELETE` of such a link: everyone else closes the ticket once the task is done, or asks for a force-close. |
| `DELETE` | `{linkId}` | `204` (the task itself stays) |
| `POST` | `refresh`, `{linkId}/refresh` | re-reads the task(s) now -> `{ ticketStatus, canClose, links, ... }`; may auto-close a Resolved ticket. |

`TicketTaskLink`: `{ id, ticketId, provider: heimdall|jira|generic, connectionId, connectionName, externalKey, externalId, url, title, status, statusCategory, assignee, blocksClosure, lastSyncedAt, lastSyncError, createdBy, createdAt }`.

Link writes are recorded in the ticket's `changeHistory` (caller, time, task key and tracker in `note`): `POST` and `POST create` add `{ field: "linkedTask", oldValue: null, newValue: "<key>" }`, `DELETE` adds `{ field: "linkedTask", oldValue: "<key>", newValue: null }`, a `PATCH` that changes `blocksClosure` adds `{ field: "linkedTaskBlocksClosure", oldValue/newValue: "blocking" | "not blocking" }` (an unchanged value adds nothing).

**Task board** (`/api/v1/tasks`; reads: any signed-in caller, tenant-scoped; writes: `MaintenanceOperations`). Guide: [Task Tracker Integration](../guide/TASK_TRACKER_INTEGRATION.md#blockers-people-mentions-comments-and-the-overview).

Every route answers `404 EntityNotFound` for a task (or comment) outside the caller's organization, exactly as for an unknown id. **Shared tasks** (`organizationId: null`, created by a platform administrator without an active organization) are read and commented on by every tenant but changed only in the platform scope (platform-wide roles without a tenant scope): a tenant's `PUT {id}`, `POST {id}/move`, `DELETE {id}`, `POST {id}/blockers` and `DELETE {id}/blockers/{blockerId}` on one answer `403 AccessDenied`, like other global rows. Errors are `ApiError` bodies `{ code, codeName, message, timestamp }`.

`TaskBoardTask` (answer of `GET`, `GET {id}`, `POST`, `PUT {id}`, `POST {id}/move`, `POST {id}/blockers`, `DELETE {id}/blockers/{blockerId}`):

```typescript
interface TaskBoardTask {
  id: string; taskKey: string | null; title: string; description: string | null;
  status: 'ToDo' | 'InProgress' | 'Done';
  priority: 'Low' | 'Medium' | 'High' | 'Critical'; severity: 'Minor' | 'Moderate' | 'Major' | 'Critical';
  assignee: string | null;          // display name: the user's name when assigneeUserId is set, else free text
  assigneeUserId: string | null;    // auth.user.id of a member of the task's organization, null for free text
  dueAt: string | null; sortOrder: number; organizationId: string | null;
  createdBy: string | null; createdAt: string; updatedAt: string; completedAt: string | null;
  linkedTickets: Array<{ ticketId: string; ticketNumber: string | null; title: string; status: string; blocksClosure: boolean }>;
  blockedBy: TaskRef[];             // tasks that must be Done first (Done ones included), ordered by key
  blocks: TaskRef[];                // tasks waiting for this one, ordered by key
  isBlocked: boolean;               // a blocker is not Done: moving to Done answers 409 TaskBlocked
  mentions: TaskMention[];          // resolved mentions of the description
  unresolvedMentions: UnresolvedMention[]; // tokens of the description that stay plain text
  commentCount: number;
}
interface TaskRef { id: string; key: string | null; title: string; status: 'ToDo' | 'InProgress' | 'Done'; assignee: string | null }
interface TaskMention { kind: MentionKind; id: string; label: string; url: string | null } // label: the target's name at save time; url only for kind task
interface UnresolvedMention { kind: string; id: string; label: string; token: string }   // kind: canonical when known, else as written; id / label as written
type MentionKind = 'user' | 'ticket' | 'machine' | 'part' | 'task' | 'client' | 'machine-group' | 'personnel-group'
```

| Method | Path | Body / query -> answer |
| --- | --- | --- |
| `GET` | (none) | `?status=ToDo\|InProgress\|Done&assignee=&assigneeUserId=&q=&priority=&severity=&linked=true\|false&ticketId=&blocked=true\|false&mentions=<kind>:<id>&sort=&dir=asc\|desc&limit=` -> `TaskBoardTask[]` (at most 1000). `assignee` matches the display text (case-insensitive), `assigneeUserId` the user id exactly. `blocked=true`: tasks with a blocker that is not Done; `false`: the others. `mentions`: tasks whose description or any comment mentions the target (kind aliases accepted, e.g. `station:<id>`; GUID ids in any case); a malformed value is `400`. `sort`: `manual` (default: column, then drag order), `priority`, `severity`, `status` (alias `state`), `due`, `created`, `key`, `title`; without `dir` priority / severity / created sort descending, the others ascending; undated tasks last; ties: priority -> severity -> due date, then creation time and id. Unknown values `400`. Relations are loaded for the whole page in four queries (no query per task). |
| `GET` | `{id}` | -> `TaskBoardTask` |
| `POST` | (none) | `{ title, description?, status?, priority? (Medium), severity? (Moderate), assignee?, assigneeUserId?, dueAt?, sortOrder? }` -> `201 TaskBoardTask` (key `TASK-000001` per organization). A signed-in user without an organisation is refused with `403` (`AccessDenied`) instead of creating a shared task. Assignee and mentions: see below. |
| `PUT` | `{id}` | same fields; null fields unchanged, `assignee: ""` or `assigneeUserId: ""` unassigns, `clearDueAt: true` removes the due date -> `TaskBoardTask`. A `description` rewrites its mentions. `status: "Done"` follows the move rule. |
| `POST` | `{id}/move` | `{ status, sortOrder? }` -> `TaskBoardTask`. A status change updates the linked tickets' links at once and auto-closes Resolved tickets whose last blocking task it was. **Done is refused while a blocker is not Done**: `409` `TaskBlocked` (below); moves to To do / In progress are always allowed. |
| `DELETE` | `{id}` | `204`; `409` (`InvalidInput`) while the task is linked to a ticket. Its dependencies (both directions), comments and mention rows go with it. |
| `POST` | `{id}/blockers` | `{ blocker: "<task id or key>" }` (or `{ blockerId: "<guid>" }`): the task now waits for `blocker` -> `200 TaskBoardTask` (the blocked task). Refusals: `400 InvalidInput` without a blocker, for the task itself, or beyond 100 blockers; `404 EntityNotFound` unknown or invisible blocker; `400 CrossOrganizationReference` the blocker belongs to another organization (also for platform administrators who see both); `409 DuplicateEntity` the pair exists; `409 TaskDependencyCycle` the blocker already waits for this task directly or through other tasks. |
| `DELETE` | `{id}/blockers/{blockerId}` | `blockerId`: id or key of the blocking task -> `200 TaskBoardTask`; `404` when that dependency does not exist. |
| `GET` | `{id}/comments` | -> `TaskComment[]`, oldest first. |
| `POST` | `{id}/comments` | `{ body }` (1-10000 characters after trimming, else `400`) -> `201 TaskComment`, author = the caller. Mentions in the body are resolved like the description's. |
| `PUT` | `{id}/comments/{commentId}` | `{ body }` -> `TaskComment` (`editedAt` set, mentions rewritten). Only the author or a comment moderator: else `403 AccessDenied`. |
| `DELETE` | `{id}/comments/{commentId}` | `204`; author or moderator only (`403`). |
| `GET` | `mention-targets` | `?q=<at least 2 characters>&kinds=<comma-separated kinds or aliases, default all>&limit=<per kind 1-20, default 5>` -> `MentionCandidate[]` (a shorter `q` answers `[]`; an unknown kind `400`). |
| `GET` | `overview` | `?scope=mine\|team\|organization&groupBy=assignee\|personnelGroup\|status&dueSoonDays=1-90&openTasks=0-100` -> `TaskBoardOverview` (below). Unknown `scope` / `groupBy` `400`; `mine` / `team` without a signed-in user id `400`. |

```typescript
interface TaskComment {
  id: string; taskId: string; authorUserId: string | null; authorName: string | null; body: string;
  createdAt: string; editedAt: string | null;
  mentions: TaskMention[]; unresolvedMentions: UnresolvedMention[];
  canEdit: boolean;                 // the caller may edit / delete it
}
interface MentionCandidate { kind: MentionKind; id: string; label: string; detail: string | null; url: string | null; score: number; token: string } // token: "@[label](kind:id)", ready to insert
interface TaskBlockedError {        // 409 of a move / edit to Done
  code: 2009; codeName: 'TaskBlocked'; message: string; timestamp: string;
  taskId: string; taskKey: string | null; openBlockers: TaskRef[];
}
```

`code` is serialized as the number of `ErrorCode` (`TaskBlocked` = 2009, `TaskDependencyCycle` = 2010, `CrossOrganizationReference` = 2008, `DuplicateEntity` = 2005); `codeName` is the name. Example refusal of `POST {id}/move { "status": "Done" }`:

```json
{ "code": 2009, "codeName": "TaskBlocked", "message": "TASK-000012 cannot be done while its blocker TASK-000011 (InProgress) is not done.",
  "timestamp": "2026-11-23T09:00:00+00:00", "taskId": "…", "taskKey": "TASK-000012",
  "openBlockers": [{ "id": "…", "key": "TASK-000011", "title": "Order spindle bearing", "status": "InProgress", "assignee": "Bob Builder" }] }
```

**Assignee as a person.** `assigneeUserId` (when given, it wins) must be the id of a member of the task's organization who is not suspended, else `400`; the task stores the user's name as `assignee`. A plain `assignee` value that equals the user id or the e-mail (case-insensitive) of such a member is stored as that user as well; any other text stays free text (`assigneeUserId: null`). A task without an organization (shared task) may name any user; only the platform scope edits one. Tasks created from a ticket (`POST /api/v1/tickets/{id}/task-links/create`) and by Lua (`tasks.create`, `tasks.update`, `tasks.assign`) resolve the same way.

**Mentions.** Grammar: `@[label](kind:id)`. `label`: 1-255 characters without `[`, `]` or a line break, display only; `kind`: one of `user`, `ticket`, `machine`, `part`, `task`, `client`, `machine-group`, `personnel-group` or an alias (`station`/`stations` = machine, `inventory`/`item` = part, `controller`/`client-pc` = client, `team` = personnel-group, `person` = user; case-insensitive); `id`: 1-128 characters without whitespace or brackets: a GUID for every kind except `user` (the `auth.user.id`). At most 50 tokens per text are read. On every save of a description or comment the server resolves each token in the caller's tenant scope and stores the resolved ones (`task_board_mentions`, one row per target and text) with the target's current name: tickets by number (else title), stations by display name, parts and clients by name / host name, tasks by key, groups by name, users by name. A target is resolved only when the caller can see it **and** it belongs to the task's organization or to none (users: a member of the task's organization; on a shared task only targets without an organization, users: anyone). Anything else (unknown kind, unknown id, invisible, other organization) stays plain text and is listed in `unresolvedMentions`; it is never an error and does not say whether the target exists. `url` is set only for `task` (`/dashboard/tasks?task=<id>`); the client builds links for the other kinds. Moderators of comments: the roles of `OrganizationManagement` by role (`system_admin`, `heimdall_admin`, `admin`, `plant_director`, `engineering_admin`, `plant_engineering_manager`, `senior_engineering_manager`, `group_leader`, `manager`) plus `shift_leader`. On a shared task a tenant's moderator edits or deletes only comments whose author is a member of the moderator's organization (not other tenants' people, not script comments without an author); `canEdit` says so per comment. In the platform scope moderators moderate every comment. Mention picker sources: stations, controllers, tickets, inventory and users come from the global search (`GET /api/v1/search`, its ranking and typo tolerance; users limited to members of the caller's organization, every user for platform administrators); tasks, machine groups and personnel groups are matched by name / key (substring). No notification is sent to a mentioned user or a new assignee (the backend has no per-user notification channel yet).

**Real-time.** Every saved change of a task (create, edit, move, delete, blockers, comments; through the REST API or Lua) is announced on the maintenance hub as `TaskBoardChanged({ taskId, taskKey, change: 'created' | 'updated' | 'deleted' | 'blockers' | 'comments', relatedTaskIds })` to `org:{organizationId}` and `platform-admins` (a task without an organization: administrators only). It carries ids only; an open board refetches `GET /api/v1/tasks/{id}` (or the list). `relatedTaskIds` names the other task of a dependency change, the former blockers / blocked tasks of a deleted task, whose `blockedBy` / `blocks` changed with it, and, when a task's status changes, the tasks it blocks (their `isBlocked` may have changed).

**Overview** (`GET /api/v1/tasks/overview`). Heimdall has no reporting line: superiors are a role and teams are personnel groups, which carry no leader. The rule implemented:

* `mine`: tasks whose `assigneeUserId` is the caller's id, plus free-text tasks whose `assignee` equals the caller's name or e-mail (case-insensitive).
* `team`: the same for the caller and every user who shares a personnel group with the caller (`personnel_group_members`, groups visible in the caller's tenant scope). A leader sees the crew of each group they are a member of; a member sees their colleagues.
* `organization` (default): every task the caller can list on the board (tenant scope; platform administrators: all).

No extra role is needed for any scope: each only shows tasks the caller could list with `GET /api/v1/tasks`. Grouping: `assignee` (default; key = user id, `name:<text>` for free text, `null` = "Unassigned"), `personnelGroup` (the assignee's visible personnel groups; a task counts in every group of its assignee; `null` keys "No personnel group" and "Unassigned"), `status` (always the three columns). At most 10000 tasks (newest first) are read; `truncated` says more existed.

```typescript
interface TaskBoardOverview {
  scope: 'mine' | 'team' | 'organization'; groupBy: 'assignee' | 'personnelGroup' | 'status';
  generatedAt: string; dueSoonDays: number;       // default 3
  people: Array<{ userId: string; name: string }>;  // mine / team: whose tasks are counted; [] for organization
  totals: Counts;                                   // every task of the scope once
  groups: Array<{ key: string | null; label: string; counts: Counts; openTasks: OverviewTask[]; openTasksTruncated: boolean }>;
  truncated: boolean;
}
interface Counts { total: number; toDo: number; inProgress: number; done: number; open: number; // open = not Done
  overdue: number;    // open, due date in the past
  dueSoon: number;    // open, due within dueSoonDays (not overdue)
  blocked: number;    // open with a blocker that is not Done
  unassigned: number } // open without assignee
interface OverviewTask { id: string; key: string | null; title: string; status: string; priority: string; severity: string;
  assignee: string | null; assigneeUserId: string | null; dueAt: string | null; isOverdue: boolean; isDueSoon: boolean; isBlocked: boolean }
```

Groups are ordered by open tasks (descending), then label; the `null`-key buckets last. `openTasks` (default 10 per group) lists the most pressing open tasks first: overdue, then priority, severity, due date.

Example: `GET /api/v1/tasks/overview?scope=team&groupBy=assignee`

```json
{ "scope": "team", "groupBy": "assignee", "generatedAt": "2026-11-23T09:00:00+00:00", "dueSoonDays": 3,
  "people": [{ "userId": "u-ada", "name": "Ada Lovelace" }, { "userId": "u-bob", "name": "Bob Builder" }],
  "totals": { "total": 3, "toDo": 2, "inProgress": 1, "done": 0, "open": 3, "overdue": 1, "dueSoon": 1, "blocked": 1, "unassigned": 0 },
  "groups": [{ "key": "u-ada", "label": "Ada Lovelace",
               "counts": { "total": 2, "toDo": 1, "inProgress": 1, "done": 0, "open": 2, "overdue": 1, "dueSoon": 0, "blocked": 0, "unassigned": 0 },
               "openTasks": [{ "id": "…", "key": "TASK-000003", "title": "Replace bearing", "status": "ToDo", "priority": "Medium", "severity": "Major",
                               "assignee": "Ada Lovelace", "assigneeUserId": "u-ada", "dueAt": "2026-11-22T00:00:00+00:00",
                               "isOverdue": true, "isDueSoon": false, "isBlocked": false }],
               "openTasksTruncated": false }],
  "truncated": false }
```

Example: `POST /api/v1/tasks/{id}/comments` `{ "body": "Bearing for @[Line 1 press](machine:0f1e…) is in @[Shift 1 crew](personnel-group:7a2c…)" }` -> `201 { "id": "…", "taskId": "…", "authorUserId": "u-ada", "authorName": "Ada Lovelace", "body": "…", "createdAt": "…", "editedAt": null, "mentions": [{ "kind": "machine", "id": "0f1e…", "label": "Line 1 press", "url": null }, …], "unresolvedMentions": [], "canEdit": true }`.

**Tracker connections** (`/api/v1/integrations/task-trackers`; reads: `MaintenanceOperations`, writes: `FunctionalSettingsManagement`)

* `GET`, `GET {id}` -> `{ id, organizationId, name, provider: jira|generic, enabled, baseUrl, deployment: cloud|datacenter, username, hasApiToken, hasWebhookSecret, defaultProjectKey, defaultIssueType, settingsJson, autoCloseTickets, pollIntervalSeconds, webhooksEnabled, webhookPath, lastPolledAt, nextPollAt, consecutiveFailures, lastError, lastWebhookAt, linkCount, createdAt, updatedAt }`. Tokens and secrets are never returned.
* `POST` `{ provider, name, baseUrl, deployment?, username?, apiToken?, defaultProjectKey?, defaultIssueType?, settingsJson?, enabled?, autoCloseTickets?, pollIntervalSeconds? (60-86400), webhooksEnabled? }` -> `201 { connection, webhookSecret }` (the secret is shown only here). Tenant callers without an organization get `403`.
* `PUT {id}` (same fields; `apiToken` null keeps, `""` removes; the provider cannot change), `DELETE {id}` (`409` while links use it), `POST {id}/webhook-secret` -> `{ connectionId, webhookPath, secret }` (rotates), `POST {id}/test?key=` -> `{ success, message, task? }`.
* Outbound addresses (review r9 A-3): `POST` / `PUT` answer `400` when `baseUrl` or a generic tracker's `statusUrlTemplate` points at a loopback, link-local (cloud metadata), private (`10/8`, `172.16/12`, `192.168/16`, `100.64/10`, `fc00::/7`), multicast or reserved address, or at a name resolving to one. Every tracker call checks again: the request's host before sending, and the address actually connected to (a name that resolves elsewhere later, DNS rebinding, is refused; redirects are not followed). Private networks are allowed only where the operator lists them in `TaskTrackers:AllowedPrivateNetworks` (on-premise Jira; `CONFIGURATION_REFERENCE.md`); loopback and link-local never. Since review r10 B-5 / B-6 a name the backend cannot resolve is refused too (`400` on save, a failed call later), IPv6 addresses carrying an IPv4 address (NAT64 `64:ff9b::/96`, 6to4 `2002::/16`, IPv4-compatible `::/96`) are judged by that IPv4 address, and Teredo, documentation, benchmarking, ORCHID, discard and IETF protocol-assignment ranges are refused; tracker calls ignore `HTTP(S)_PROXY` (an operator names a proxy in `TaskTrackers:Proxy`). The test answer carries the key, at most 64 printable characters of the tracker's status and its category, not the task's title, assignee or id.

**Webhook** `POST /api/v1/integrations/task-trackers/webhooks/{connectionId}` (anonymous; BFF: `POST /api/integrations/task-trackers/webhooks/{id}`, forwarded without session credentials). Authenticated by the connection secret: `X-Hub-Signature-256` / `X-Hub-Signature` `sha256=<hex HMAC-SHA256 of the body>`, or the secret in `X-Heimdall-Webhook-Token`, `X-Gitlab-Token` or `?secret=`. `401` for unknown / disabled connections, webhooks off or a wrong secret; `413` above 1 MB; `400` for non-JSON. Jira payloads (`webhookEvent`, `issue`) are read directly; generic payloads through the connection's `webhookKeyPath` / `webhookStatusPath`. Answer `{ success, tasks, updatedLinks }`.

The web app calls these routes on `/api/v1` directly (the former allow-listing BFF routes `/api/tasks/*`, `/api/tickets/{id}/task-links/*` and `/api/integrations/task-trackers/*` are gone; the policies are the backend actions' own). Only the tracker webhook relay `/api/integrations/task-trackers/webhooks/{id}` remains a BFF route.

### 1.17 Escalation Matrix and Ticket Escalations (`/api/v1/escalations`)

Model, runner and rights: [Escalation matrix](../guide/ESCALATION_MATRIX.md). Reads: any signed-in caller (tenant-scoped); matrix writes: `EscalationMatrixManagement`; ticket escalation: `MaintenanceOperations`. `?organizationId=` lets platform administrators address an organization's matrix (default: the platform default); tenants always address their own.

| Method | Path | Body / answer |
| --- | --- | --- |
| `GET` | `matrix` | `{ matrix: { organizationKey, version, ownVersion, inherited, inheritedFrom: platform\|built-in, updatedAt, updatedBy, changeNote, definition, runnerLastRunAt }, canEdit, validation: { errors, warnings } }` |
| `PUT` | `matrix` | `{ definition, expectedVersion (= ownVersion loaded), changeNote (required) }` -> the response above; `400 { message, errors: [{ path, message, rowKey, levelId }], warnings }`, `409` when another save came first, `403` for users without an organization. |
| `POST` | `matrix/validate` | definition -> `{ errors, warnings }` (structure plus existing groups / users). |
| `POST` | `matrix/preview` | `{ ticketId? \| priority, isLineStop, elapsedMinutes, stationId?; definition? (draft) }` -> `TicketEscalationState`. |
| `GET` | `matrix/versions`, `matrix/versions/{v}` | `[{ version, createdAt, createdBy, changeNote, restoredFromVersion, current }]`; one version with its `definition` (`0` = built-in). |
| `POST` | `matrix/versions/{v}/restore` | `{ expectedVersion, changeNote? }` -> saves version `v` as the next version. |
| `GET` | `directory` | `{ groups, users, roles: [{ id, name, detail }] }` for the target pickers. |
| `GET` | `overview?days=7` | `{ levels: [{ level, name, active }], active: [TicketEscalationState], kpis: { activeTotal, activeAutomatic, activeManual, nextLevelWithinHour, reachedInWindow, closedInWindow, meanMinutesToDeescalate }, timeline: [{ date, perLevel, automatic, manual }], runnerLastRunAt, matrixVersion }` |
| `GET` | `tickets/{id}` | `TicketEscalationState` (`404` outside the caller's organization). |
| `POST` | `tickets/{id}/escalate` | `{ level?, reason?, handover?: Notification\|HandOff\|ParallelWork, target?: { kind, value, label } }` -> `TicketEscalationState`; announces `TicketUpdated`. |
| `POST` | `tickets/{id}/deescalate` | `{ notes? }` -> `TicketEscalationState`. |

`TicketEscalationState`: `{ ticketId, ticketNumber, title, status, priority, isLineStop, stationName, createdAt, isEscalated, level, levelName, levelReachedAt, escalatedAt, escalatedBy, reason, target, handover, source: Matrix|Manual|Rule|Lua, rowKey, resolved, suspended, nextLevel, nextLevelName, nextDueAt, nextTarget, matrixVersion, ladder: [{ level, levelId, name, enabled, thresholdMinutes, dueAt, due, reached, reachedAt, current, targetKind, targetValue, targetLabel, handover, recipients: [{ id, name }] }], history: [{ id, action: Escalated|Deescalated|Closed, source, level, levelName, rowKey, thresholdMinutes, targetKind, targetLabel, recipients, handover, reason, actor, occurredAt }] }`. `POST /api/v1/tickets/{id}/escalate` also takes `level` (matrix level); the ticket entity carries `escalationLevel` and `escalationLevelReachedAt` (server-owned).

### 1.18 Organisation Settings and Time Zone (`/api/v1/organization`)

Each organisation has an IANA time zone, `UTC` until it chooses one (`organization_settings.time_zone`). It is the default wherever a zone is needed and none is given: Lua schedules saved without a zone, the calendar days of the escalation overview timeline and of the dashboard ticket trend. Responses that count per day name the zone they used.

* `GET /api/v1/organization` lists `timeZone` per organisation.
* `GET /api/v1/organization/time-zone`: the zone that applies to the caller (`{ organizationId, timeZone, isDefault, utcOffsetMinutes }`): the active organisation's, `UTC` without one.
* `GET /api/v1/organization/{id}/settings` (members of the organisation, holders of `PlantWideAccess`): `{ organizationId, timeZone, isDefault, utcOffsetMinutes, updatedAt, updatedBy }`.
* `PUT /api/v1/organization/{id}/settings` (`OrganizationManagement`; members for their organisations, `PlantWideAccess` for all) `{ timeZone }`: an IANA name (`Europe/Berlin`, `America/Chicago`, `UTC`); Windows names and offsets are `400`. The change is written to the audit log (`OrganizationTimeZoneChanged`).
* BFF: `GET /api/organizations` (`timeZone` per entry), `GET /api/organizations/{id}/settings`, `PATCH /api/organizations/{id}` (`{ name?, timeZone? }`), `POST /api/organizations` (`{ name, slug?, timeZone? }`). `GET /api/dashboard/summary` returns `tickets.timeZone` next to `tickets.trend`; `GET /api/v1/escalations/overview` returns `timeZone` and each timeline day's `start` / `end` (a day is 23 or 25 hours long across a daylight-saving change).

* BFF membership (security review r10 E3): `POST /api/organizations/{id}/members` (`{ userId | email, role? }`) adds an existing account directly for the organisation administrators only (platform administrators, `plant_director`); everyone else gets 403 "send an invitation instead", the same answer whether or not the account exists. `POST /api/organizations/{id}/invitations` (`{ email, role?, userRole? }`) also invites an address that has an account: 201 with `accountExists: true`, the invitation's `userRole` is then `user` and the account's role is never changed. `GET /api/invitations/{token}` (public) adds `accountExists`. `POST /api/invitations/{token}/accept` (signed in; the session's e-mail must be the invited address): 200 `{ success, organizationId, alreadyMember }`, the member row gets the invitation's member role and the invitation is used up; 401 signed out, 403 issued for another address, 404 unknown token, 410 used, withdrawn or expired.

## 2. MQTT Telemetry Ingestion

There is no gRPC service. Agents and the fleet simulator publish protobuf messages (`src/shared/Heimdall.Contracts/Protos`, messages only) to the MQTTnet broker embedded in the backend, using MQTT 5: on the TLS port `8883` with a device certificate (mutual TLS; the certificate's `urn:heimdall:machine:` URI is the device, no agent key), or, while `MQTT_DEVICE_AUTHENTICATION=CertificateOrSharedKey`, on port `1883` with user name `heimdall_agent:{machineIdentifier}` / agent key and the user property `x-agent-key` (refused for a device that has connected with its certificate). The broker binds the connection to that device's topics. Topics and payloads are the same on both ports. Certificate renewal: a certificate session publishes a PKCS#10 request (PEM) on `heimdall/devices/{id}/certificate_renewal`; the broker handles it (never forwarded; refused and disconnected for a shared-key session or another device's topic) and the renewed certificate comes back as `MqttClientCertificatePem` in a signed `SET_MASTER_POLICY` with the next command delivery; PUBACK `Success`, `QuotaExceeded` (one request per minute, one renewal per 12 hours), `NotAuthorized` (certificate revoked or expired since connect, device unpinned; session closed) or `PayloadFormatInvalid` (`EDGE_AGENT_AND_PROTOCOLS.md` 1.4). `MqttIngestionHostedService` subscribes at QoS 1 and passes messages to `TelemetryIngestionService`. Protocol details: `architecture/EDGE_AGENT_AND_PROTOCOLS.md` section 1.4.

| Topic | Direction | Message |
| :--- | :--- | :--- |
| `heimdall/devices/{machine_identifier}/system_info` | agent to backend | `SystemInfoRequest` |
| `heimdall/devices/{id}/plc_memory` | agent to backend | `AdsPlcMemoryBlock` / `AdsPlcMemoryBatch` |
| `heimdall/devices/{id}/telemetry` | agent to backend | `TelemetryBatchRequest` |
| `heimdall/devices/{id}/events` | agent to backend | `AgentEventMessage` (source `AgentLifecycle` for lifecycle and last will, `AgentCommand` for command outcomes) |
| `heimdall/devices/{id}/commands` | backend to agent | `SystemInfoResponse` (queued `ServerCommand`s) |
| `heimdall/devices/{id}/recipes/request` / `recipes/response` | reserved | `RecipeSyncRequest` / `RecipeSyncResponse` are defined, but nothing publishes them and the backend does not subscribe |

PLC memory blocks pass `PlcMemoryChangeGate` (unchanged blocks dropped, keep-alive every 10 s; arrival is still recorded for freshness), then `StationTelemetryExtractor`; the station snapshot is cached and pushed over SignalR (see 1.9 and section 3).

**`SystemInfoRequest` and partial reports**: a report carries the inventory components the agent collected this cycle (a heartbeat has no `Hardware` / `Software` / `Drivers`) and `coverage.complete_families`, the component families it carries in full: `Hardware`, `Software`, `PhysicalDrives`, `Drivers`, `IndustrialOT`, `Plugins` (components `plugin:<id>`) and `Extensions` (every other component; the name rule is `Heimdall.Contracts.Inventory.ReportedInventoryFamilies.Of`). The backend (`ControllerRepository.UpsertReportedDeviceAsync`) replaces stored components by name and removes a stored component the report does not name only when its family is listed. A family is not listed when its slice was not collected, a component of it was left out for the size limit (`MaxReportPayloadBytes`) or its contributor failed. Reports without `coverage` (older agents, the fleet simulator) remove nothing. A component whose data holds only empty values (empty strings, nulls, empty arrays and objects) is ignored and does not count for its family. `client_pcs.system_metadata` is written per slice: the OS block (`OS Environment`, `OS & Driver Telemetry`, `Operating System & CMI` or `Software` component) replaces the stored agent-written keys only when the report has a non-empty one; the industrial-OT keys (`TwinCAT_ADS_State`, `AdsAmsNetId`, `OpcEndpoint`, `OpcConnected`, `PlcDrivers`) follow the `IndustrialOT` component and are removed when the report lists `IndustrialOT` as complete without one; server-managed keys (`RemoteAccess`, `AdsPlcMemory`, `AgentLifecycle`) are never taken from a report. The reported IP address (`IPAddress` of the OS block, else of another component) is stored only when it is a plain IPv4 dotted quad or an IPv6 literal without a zone (normal form, e.g. `fe80::1`); anything else (a host name, a shorthand such as `10.1`, a value with line breaks or URI syntax) is stored as null in `ipAddress` and `system_metadata.IPAddress` and logged once per device, since the web app builds `.rdp` files and `dwmrc://` links from it. A client PC's `lastOnline` is the receive time of its latest report on the backend's clock (it only moves forward); the report's `last_online` is the agent's clock and only orders the agent's own reports. `replayed` (optional) marks a report the agent sends from its offline spool after an outage: it changes nothing of an existing client PC but its last-seen time, its agent events are stored, and its CPU / memory / disk values go into the per-minute history (`GET /api/v1/ClientPc/{id}/metrics`) under the minute they were collected, dated with the device's clock offset (receive time minus agent time of its latest live report; a replay that would land after its arrival is not filed). Without the field, a report more than a second older (by the agent's clock) than the device's latest live report counts as replayed.

---

## 3. SignalR Maintenance Hub (`/hubs/maintenance`)

Group membership (`org:{id}`, `platform-admins`) is assigned by the server from the caller's claims. Station telemetry (`StationTelemetryReceived`, `StationOscillationReceived`) goes to `org-stations:{id}` / `platform-admins-stations`, which every connection joins on connect, and to `station:{stationId}`. Client-invokable methods: `SubscribeStations(Guid[] stationIds)` narrows the connection's station telemetry to those stations (it leaves the scope-wide station group; stations of another organization or unknown ones are skipped; at most 500; returns the subscribed ids) and `Unsubscribe(Guid[]? stationIds)` drops some or (null / empty) all subscriptions, after which the connection receives every station of its scope again. Clients that never subscribe keep receiving every station of their organization. All other events are unchanged. Browsers connect to the hub directly. The server-to-client events and their sources are listed under *Real-time events* in section 1.9 (ticket events, `TelemetryReceived`, `PlcMemoryReceived`, `StationTelemetryReceived`, `StationOscillationReceived`, `AlertRaised` (section 1.13)), `TaskBoardChanged` (section 1.16). Browsers connect with the httpOnly session cookie (no access token from script): same-origin `/hubs/maintenance`, whose HTTP legs (negotiate, SSE, long polling) the BFF forwards with the session bearer (`server/routes/hubs/[...path].ts`) and whose WebSocket the reverse proxy (or Vite in development) sends to the backend. The server-to-client events and their sources are listed under *Real-time events* in section 1.9 (ticket events, `TelemetryReceived`, `PlcMemoryReceived`, `StationTelemetryReceived`, `StationOscillationReceived`).

---

## 4. Shared Contract Models (DTOs)

### `DashboardDto`

```typescript
interface DashboardDto {
  stats: {
    totalUsers: number;
    activeClients: number;
    pendingAlerts: number;
    avgUptime: number;
  };
  recentClients: Array<{
    id: string;
    hostname: string;
    macAddress: string;
    lastOnline: string;
    isOnline: boolean;
  }>;
  securityEvents: Array<{
    id: string;
    level: 'Information' | 'Warning' | 'Error' | 'Critical';
    source: string;
    message: string;
    timestamp: string;
  }>;
}
```

### `MaintenanceTicketDto`

The backend returns its `MaintenanceTicket` entity (camelCase JSON, enums as numbers); the main fields:

```typescript
interface MaintenanceTicketDto {
  id: string;
  title: string;
  description?: string;
  status: 'Open' | 'InProgress' | 'Pending' | 'Resolved' | 'Closed';
  pendingReason: number;            // 0 None, 1 Parts, 2 ExternalOk, 3 Action, 4 SignOff, 5 Custom
  pendingDetails?: string;
  isEscalated: boolean;             // escalation is orthogonal to status
  escalationReason?: string;
  escalationHandoverState: number;  // 0 None, 1 Notification, 2 HandOff, 3 ParallelWork, 4 HandedOffToField
  priority: 'Low' | 'Medium' | 'High' | 'Critical';
  isLineStop: boolean;
  machineId?: string;               // station
  clientPcId?: string;
  equipmentId?: string;
  reservedBy?: string;
  assignedTo?: string;
  createdBy?: string;
  createdAt: string;
  startedAt?: string;
  resolvedAt?: string;
  comments: Array<{
    id: string;
    author: string;
    content: string;
    createdAt: string;
  }>;
}
```

---

## 5. OPC UA Server & Gateway Interface

Design, not implemented: an integrated OPC UA Server allowing industrial SCADA packages (Ignition, Kepware, Wonderware) to consume edge telemetry without custom REST wrappers.

* **Endpoint URL** (planned): `opc.tcp://0.0.0.0:4840/Heimdall`
* **Security Policies** (planned): `Basic256Sha256` (Sign & Encrypt), `Aes128_Sha256_RsaOaep`
* **Authentication** (planned): X.509 Certificate or User Credentials

What exists today: only the agent's `MinimalOpcServer` (dev features only, port 4840), which answers the binary HEL/ACK handshake without security policies or user authentication. The backend has no OPC UA server or gateway (an earlier in-memory `OpcUaGatewayService` with invented node values was never wired to a listener or controller and was removed).

### Address Space Node Layout

```text
Agent MinimalOpcServer (dev features, opc.tcp://0.0.0.0:4840, HEL/ACK handshake, simulated values)
├── ns=0;i=2256  Server_ServerArray = "Heimdall OPC UA Embedded Server"
├── ns=0;i=2259  Server_ServerStatus_State = "Running"
└── ns=2;s=Line01.DriveSpeed / .MotorCurrent / .QualityOk / .PartCount
```

### 2.5 Real-Time Maintenance Event Sequence

```mermaid
sequenceDiagram
    autonumber
    actor Client as Web Client (via the Nitro BFF)
    participant API as MaintenanceTicketController
    participant DB as Database
    participant Hub as MaintenanceHub (SignalR)
    actor Subscribers as Org group + platform-admins

    Client->>+API: PATCH /api/v1/tickets/{id}/status ("Resolved")
    API->>DB: UpdateStatusAsync(id, "Resolved")
    DB-->>API: Updated (ResolvedAt stamped)
    API->>API: Evict ticket and dashboard cache keys
    API->>+Hub: org group + platform-admins: StatusChanged(id, "Resolved"), TicketUpdated(ticket)
    Hub-->>-Subscribers: Real-Time Events: StatusChanged, TicketUpdated
    API-->>-Client: 204 NoContent
```

---

## 6. Edge Extension REST API & Plugin Packages

### 6.1 Edge Extension REST API (Local Daemon Interface)

Served by the agent's local listener, `http://127.0.0.1:5998` by default (`AGENT_URLS`; the local API of section 1 of
`architecture/EDGE_AGENT_AND_PROTOCOLS.md` shares it), for plugins and local integrations. Every route except
`GET /api/v1/agent/status` requires `X-Extension-Key: <token>` or `Authorization: Bearer <token>` of every caller,
loopback ones included (`401` otherwise): `ExtensionApiKey` in agent.json, else `HEIMDALL_EXTENSION_KEY`, else the key
the agent generates on its first start in `<state>/extension-api.key` (readable by the service account only). Plugins
with the `localapi` capability receive it as `HEIMDALL_EXTENSION_KEY`, with `HEIMDALL_AGENT_URL`. With
`RequireLoopbackForExtensions: true` in agent.json (default `false`; set in the recovery defaults the agent writes
when its configuration is unusable) other addresses get `403`. Like the local API, the listener answers only requests
addressed to an IP address, `localhost`, the machine's name or an `AGENT_URLS` / `AGENT_ALLOWED_HOSTS` host (`400`).
Errors are `ApiError` bodies; JSON is camelCase.

#### `GET /api/v1/agent/status`

Open (no key). What a plugin needs to decide whether to buffer or warn:

```json
{
  "hostname": "IPC-LINE01-OP20",
  "machineIdentifier": "4C4C4544-0042-3510-8051-B4C04F4D3132",
  "macAddress": "00:1B:21:3A:4F:10",
  "agentVersion": "0.1.0",
  "backendUrl": "http://heimdall.plant.example:5001",
  "authType": "NoAuth",
  "backendConnected": true,
  "lastReportTimeUtc": "2026-09-13T22:30:00+00:00",
  "activeExtensionsCount": 2,
  "activePluginsCount": 1,
  "environment": "Production"
}
```

`backendConnected` is the agent's MQTT connection state; `lastReportTimeUtc` the time a system report last reached the
broker, `null` until the first one since the agent started. `agentVersion` is `HEIMDALL_AGENT_VERSION`, else the
agent's assembly version.

#### `GET /api/status`

Open (no key). The agent's own state, as the local dashboard (`GET /`) and the kiosk tray show it; served by the local
API on the same listener (`LocalApiEndpoints.MapStatusApi`). Secrets never appear in it.

```json
{
  "diagnostics": {
    "sanity": { "counters": { "reports_checked": 1440, "reports_rejected": 0 }, "lastIssues": [] },
    "contributorFailures": { "PlcInventory": 2 },
    "spool": { "corruptRecordsSkipped": 0, "evictedRecords": 0, "rejectedRecords": 0 },
    "configuration": { "origin": "Primary", "issues": [] },
    "recoveries": [
      { "id": "9f1c...", "component": "spool", "file": "/var/lib/heimdall-agent/spool/0001.rec", "defect": "truncated",
        "recoveredFrom": "skipped", "severity": "Warning", "...": "..." }
    ],
    "lifecycle": {
      "sessionId": "c0b5d1e2...", "previousRun": { "classification": "os_shutdown", "reason": "...", "...": "..." },
      "startupBackoffSeconds": 0, "pendingEvents": 0, "eventsDelivered": 3
    },
    "recipeEvents": { "pending": 0, "delivered": 12, "dropped": 0, "setAside": 0 },
    "unobservedTaskExceptions": 0
  },
  "hostname": "IPC-LINE01-OP20",
  "machineIdentifier": "4C4C4544-0042-3510-8051-B4C04F4D3132",
  "macAddress": "00:1B:21:3A:4F:10",
  "osVersion": "Windows 10 IoT Enterprise LTSC 21H2",
  "hardware": { "cpu": "Intel Core i7-8700T", "ram": "16 GB" },
  "disk": { "totalFreeGB": 182.4, "osDriveFreeGB": 61.2, "drives": { "C:\\": 61.2 }, "physicalDrives": [] },
  "backendUrl": "http://heimdall.plant.example:5001",
  "devFeaturesEnabled": false,
  "debugFeaturesEnabled": false,
  "buildFlavor": "release",
  "ads": null,
  "opc": {
    "serverPort": 0, "serverIsListening": false, "serverConnectionsHandled": 0,
    "endpointUrl": "opc.tcp://192.168.10.20:4840", "isConnected": true, "isSimulated": false, "nodes": {}
  },
  "plcDrivers": [
    { "name": "line1", "kind": "OpcUa", "endpoint": "opc.tcp://192.168.10.20:4840", "state": "Connected", "connected": true,
      "lastReadAt": "2026-11-18T08:00:05+00:00", "readCount": 8640, "errorCount": 0, "reconnectCount": 1,
      "pointsConfigured": 6, "pointsGood": 6, "pubSub": null, "...": "..." }
  ],
  "mqtt": { "isConnected": true, "brokerHost": "heimdall.plant.example", "brokerPort": 8883 },
  "spooler": { "pendingRecords": 0, "totalSizeBytes": 0 },
  "extensionsCount": 2,
  "pluginsCount": 1,
  "plugins": [ { "pluginId": "laser-head", "version": "1.2.0", "kind": "Process", "state": "Running", "health": "Healthy", "enabled": true, "restarts": 0 } ],
  "triggers": { "totalEvaluations": 5120, "totalReports": 96, "lastReason": "None" }
}
```

* `diagnostics`: the agent's resilience counters since it started.
  * `sanity`: `counters` per sanity rule of the system report (`reports_checked`, `reports_rejected`,
    `oversized_report`, ...), `lastIssues` the issues of the last checked report (`TelemetrySanityFilter`).
  * `contributorFailures`: failures per system report contributor (a contributor that threw is left out of the report).
  * `spool`: telemetry spool records skipped as damaged, evicted beyond the spool bounds, or refused when stored.
  * `configuration`: where the active agent.json came from (`origin`: `Primary`, `Backup` (agent.json.bak restored)
    or `Defaults` (recovery defaults)) and the problems found while loading it (`issues`).
  * `recoveries`: the latest state files the agent recovered (at most 100; `RecoveryNotice`: `component`, `file`,
    `defect`, `recoveredFrom`, `severity` and when).
  * `lifecycle`: this run's `sessionId`, how the previous run ended (`previousRun`, `PreviousRunAssessment`; `null`
    until assessed), the start-up back-off after crash loops, and lifecycle events waiting for and delivered to the broker.
  * `recipeEvents`: the recipe change event outbox (`RecipeEventOutbox`): events `pending` delivery, `delivered`,
    `dropped` (beyond the outbox bounds, or not storable) and `setAside` (damaged on disk, or refused by the backend).
  * `unobservedTaskExceptions`: background task failures nothing awaited.
* `hostname`, `machineIdentifier`, `macAddress`, `osVersion`, `hardware` (`cpu`, `ram`), `disk`: from the agent's current
  system information. `backendUrl` is the configured backend.
* `devFeaturesEnabled`, `debugFeaturesEnabled`, `buildFlavor` (`dev` or `release`): see the agent's dev features.
* `ads`: the simulated TwinCAT ADS server (`amsNetId`, `amsPort`, `port`, `state`, `requestsHandled`, `symbols` with
  debug features); `null` unless a dev build runs with dev features.
* `opc`: `serverPort`, `serverIsListening` and `serverConnectionsHandled` of the dev OPC UA simulation (zeros in release
  builds); `endpointUrl` of the first OPC UA driver, `isConnected` when every OPC UA driver is connected (false without
  one), `isSimulated` (always false), `nodes` the live node values (dev builds with debug features only, else `{}`).
* `plcDrivers`: health of every configured PLC driver (`PlcDriverHealth`: `name`, `kind`, `endpoint`, `state`,
  `connected`, `lastConnectedAt`, `lastReadAt`, `lastPublishedAt`, `readCount`, `errorCount`, `reconnectCount`,
  `publishCount`, `lastError`, `lastErrorAt`, `detail`, `pointsConfigured`, `pointsGood`, and `pubSub` counters for
  OPC UA PubSub drivers).
* `mqtt`: the broker connection; `spooler`: telemetry records waiting for the broker and their size.
* `extensionsCount`: active extension components; `pluginsCount`: installed plugins; `plugins`: each running plugin's
  `pluginId`, `version`, `kind`, `state`, `health`, `enabled` and `restarts` (`null` without a plugin host).
* `triggers`: the report trigger engine's evaluations, the reports it triggered and the reason of the last evaluation.

#### `POST /api/v1/extensions/components`, `GET /api/v1/extensions/components`, `DELETE /api/v1/extensions/components/{name}`

Registers (or replaces, by name) a custom component the agent reports in its next system report as an inventory
component (`ExtensionComponentContributor`); `GET` lists the active ones, `DELETE` removes one (`204`, `404` unknown).

* **Request Body** (`CustomComponentSubmission`):

```json
{
  "componentName": "laser-head-01",
  "technology": "Python",
  "componentType": "sensor",
  "parentComponentName": "OP20-Weld",
  "data": { "wavelengthNm": 1064, "maxPowerKw": 4.5 },
  "ttlSeconds": 3600,
  "immediateSync": false
}
```

  `componentName` is required (made a safe token); `technology` (default `CustomPlugin`) and `componentType` (default
  `sensor`) likewise. `data` (an object) or `dataJson` (its JSON text) is the payload, at most
  `ExtensionPayloadMaxBytes` (`400` beyond). `parentComponentName` or `parentComponentId` attaches it below that
  component of the station tree, `machineId` names the station. The component expires after `ttlSeconds` (default
  3600; `DefaultExtensionTtlSeconds` when `null`) unless registered again; `immediateSync: true` sends a report at once.

* **Response `200 OK`**: `{ "message": "Component 'laser-head-01' registered successfully." }`; `400` with the reason.

#### `POST /api/v1/extensions/telemetry`

Queues numeric metrics for the backend. The agent forwards them every few seconds while its broker connection is up, on the device's MQTT `telemetry` topic, as double points with `canonical_key` `Extension:<source>:<key>`; the backend attributes a point to the station named in a `.`-separated segment of the key, otherwise to the controller's only station, as metric `dp.<key>` (lower case), batches of at most 200 points.

* **Request Body** (at most `ExtensionPayloadMaxBytes`, default 1 MiB; `413` beyond):

```json
{
  "source": "laser-head",
  "metrics": [
    { "key": "OP20.optic_temperature", "value": 34.2, "unit": "C", "timestamp": "2026-09-13T22:30:05Z" },
    { "key": "OP20.focal_offset", "value": 0.04 }
  ]
}
```

  Every metric needs a `key` (1-200 characters) and a finite `value` (`400` otherwise); `timestamp` defaults to the time of the request.

* **Response `202 Accepted`**: `{"queued": 2, "status": "Queued for forwarding to the backend"}`. The queue holds at most 10,000 points (4 MiB): when it is full the oldest points are dropped (counted, and logged by the agent), never the new ones.

#### `POST /api/v1/extensions/events`

Queues an operational alarm or event for the backend, forwarded on the device's MQTT `events` topic as an agent event with source `Extension.<source>` (stored with the client PC's agent events).

* **Request Body** (at most `ExtensionPayloadMaxBytes`):

```json
{
  "source": "laser-head",
  "level": "Warning",
  "message": "Protective glass contamination index exceeded 85%",
  "payload": { "index": 85 },
  "timestamp": "2026-09-13T22:30:05Z"
}
```

  `message` is required (at most 4000 characters), `level` is `Info`, `Warning`, `High` or `Critical` (`400` otherwise).

* **Response `202 Accepted`**: `{"queued": 1, "status": "Queued for forwarding to the backend"}`. At most 1,000 events (4 MiB) wait; beyond that the oldest are dropped.

#### `POST /api/v1/agent/sync`

Sends a full system report at once (outside the trigger engine) and answers its result,
`{ "success": true, "message": "..." }`. Extension telemetry and events are forwarded continuously and are not
flushed by it.

#### `GET /api/v1/plugins`, `GET /api/v1/agent/plugins`

The installed plugins (key required).

### 6.2 Plugin packages (`/api/v1/plugin`)

Plugins are registered, listed, pushed and deleted through the backend's `/api/v1/plugin` endpoints (section 1.11,
policy `PluginManagement`). The backend never downloads a package and never signs one on its own: an engineer signs the
package hash with their user certificate (`scripts/sign-plugin.sh` or `Sign-HeimdallPlugin.ps1`) and registers it with
`POST /api/v1/plugin/signed { packageBase64, signature }`; the backend checks the signature, the certificate chain and
the certificate-to-user mapping, countersigns with its server certificate and stores the bundle. A push
(`POST /api/v1/plugin/{id}/push/agent/{clientPcId}` or `.../push/machine/{machineId}`) queues a signed
`INSTALL_PLUGIN` with that bundle, and the agent verifies both signatures again before it installs it
(`architecture/SECURITY_AND_COMPLIANCE.md` section 11, `architecture/AGENT_PLUGINS.md`). An unsigned
`POST /api/v1/plugin` exists only in dev builds.

Registered packages are persisted in `plugin_packages` (one row per plugin id, re-registering replaces it): the full
bundle sent with `INSTALL_PLUGIN` (manifest, files, user signature, server countersignature) as JSON plus its SHA-256.
They survive backend restarts and are shared by every backend instance; a row whose JSON no longer matches the hash is
refused (not listed for push, logged as an error).

### 6.3 Lua plugins and the plugin status contract

A plugin whose manifest says `"runtimeType": "Lua"` (case-insensitive; entrypoint a `.lua` file of the package, optional
`"lua": { "tickIntervalMs", "callBudgetMs", "memoryMb" }`) runs inside the agent in its Lua sandbox; its script reaches
the agent's native functions through the Lua API, not through HTTP. The full Lua API (every function, its capability,
results and failures) is **[`LUA_AGENT_API.md`](LUA_AGENT_API.md)**, the agent chapter of the [Lua reference](LUA_REFERENCE.md); the model is `architecture/AGENT_PLUGINS.md`
section 7. Registration (`POST /api/v1/plugin/signed`, `/inspect`) validates these fields with the manifest rules and
describes a Lua plugin's access in the `confinement` summary.

`PluginStatusReport` (local API `GET /api/plugins`, `GET /api/plugins/{id}`, inventory component `plugin:<id>`, the
`PLUGIN_CONTROL` result) has a field **`runtime`**: `process`, `lua` or `builtin`. For a Lua plugin `extra` is
`{ runtime: "lua", confinement: { level, mechanism: "lua-sandbox", applied: true, unconfinedByPolicy: false,
notEnforced }, lua: { calls, errors, budgetOverruns, ticks, telemetrySamples, droppedSamples, droppedLogLines,
deniedCalls, lastError, lastErrorUtc, lastTickUtc, lastRunUtc, lastCallMs } }`. A Lua service plugin's actions
(`POST /api/plugins/{id}/actions/{action}`, `PLUGIN_CONTROL action`) are answered by its `on_action(name, args)`; the
return value is the result's `data`.

---

## 7. Enterprise Notifications & Unified Audit Logging API

The notification subsystem provides real-time in-app alerts, browser notifications, optimistic state rollback records.

### 7.1 Notifications

In-app notifications arrive over SignalR (section 3 of `docs/architecture/FRONTEND_AND_PWA.md`). The former BFF `/api/notifications` routes were removed: nothing called them, and their single in-memory list let any user read broadcast entries, mark other users' notifications read and post notifications to any user id.
