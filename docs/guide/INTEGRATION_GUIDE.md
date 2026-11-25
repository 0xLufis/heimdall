# Integration Guide

How other systems talk to Heimdall: REST clients, identity-governance tooling, devices that publish
telemetry without the Heimdall agent, webhooks, certificate status checks and BI tools. Endpoint details
are in the [API Reference](../api/API_REFERENCE.md); the security model is in
[Security & Compliance](../architecture/SECURITY_AND_COMPLIANCE.md).

## 1. Choose the right door

| You are | Use | Authenticate with |
| --- | --- | --- |
| A script or service acting for a person (reports, bulk edits) | backend REST `/api/v1/*` | a Better-Auth session token of a dedicated user, `Authorization: Bearer <token>`, plus `X-Organization-Id` |
| Identity governance / ticketing automation (security-group mappings, membership sync) | `/api/v1/automation/security-groups/*` | an automation API key (`X-Api-Key: hmd_auto_…`) with scopes |
| A device or gateway publishing machine data | MQTT 5 on the backend broker | the agent key (`HEIMDALL_AGENT_KEY`) |
| A task tracker (Jira, GitHub, GitLab, Azure DevOps) reporting status changes | `POST /api/integrations/task-trackers/webhooks/{connection}` | the connection's webhook secret (HMAC signature or token); see [Task Tracker Integration](TASK_TRACKER_INTEGRATION.md) |
| A Git / version-control system (Copia) | `POST /api/v1/Copia/webhook` | HMAC-SHA256 in `X-Copia-Signature-256` with `COPIA_WEBHOOK_SECRET` |
| Anything validating a Heimdall-issued certificate | CRL / OCSP | none (public CA data) |
| BI tools (Grafana, Excel / PowerQuery) | report export endpoints | a session token ([BI Integration](../architecture/BI_INTEGRATION_AND_EXPORTS.md)) |
| A report that needs plant logic Heimdall already runs as a Lua script | `POST /api/v1/lua/scripts/{id}/run?dryRun=true` (the script's `returnValue`; dry, so it never writes) | a session token of a user with `RemoteExecution` |

Logic that runs **inside** Heimdall (rules on station telemetry, scheduled checks, UI extensions, edge-agent
plugins) is written in Lua instead: [Lua Reference](../api/LUA_REFERENCE.md), whose section 1 compares the two with
the same report done both ways. REST stays the interface for external systems and custom reporting.

Everything a user sees is tenant-scoped: requests act within the caller's active organisation; platform
administrators see all organisations. Use a dedicated user with the least role that covers the job, and
remember the rank rule (a user can only grant roles below its own).

## 2. REST with a user session

1. Create a dedicated user and give it the narrowest role (Administrator Guide §1).
2. Obtain a session token through Better-Auth (`/api/auth/sign-in/*` on the web origin) and send it as
   `Authorization: Bearer <token>` to the backend, with `X-Organization-Id` for the organisation to act in.
3. Respect the policies: writes answer 403 when the role lacks the policy (e.g. ComponentManagement for
   inventory writes, MaintenanceOperations for ticket transitions).

Useful entry points: `GET /api/v1/search?q=&kinds=&filters=` (stations, controllers, tickets, users,
inventory), `GET /api/v1/tickets` / `POST /api/v1/tickets/{id}/comments`, `POST /api/v1/inventory/{id}/use`
(atomic stock take, 409 when short), `POST /api/v1/inventory/machine-import` (idempotent by external id,
`dryRun: true` first), `GET /api/v1/analytics/station-kpis`.

## 3. Automation API keys (identity governance)

An IT administrator creates a key under *Security Groups → API Keys*, bound to an organisation, with
explicit scopes and an expiry; the raw key is shown once.

| Scope | Allows |
| --- | --- |
| `security_groups:read` | `GET /api/v1/automation/security-groups/mappings` |
| `security_groups:write` | create / update / delete mappings; `POST …/sync` (add organisation memberships) |
| `security_groups:evaluate` | `POST …/evaluate` (which roles / organisations a set of groups yields) |
| `tickets:create` | reserved: defined, but no endpoint accepts it yet |

Send `X-Api-Key: hmd_auto_…` (or `Authorization: Bearer hmd_auto_…`). Record provenance on writes
(`sourceTicketId`, `sourceSystem`, `requestedBy`, `approvedBy`, `reason`); every change is audited. Keys
cannot map a group to a platform-administration role and act only in their organisation. A revoked or
expired key answers 401.

## 4. Publishing machine data over MQTT

Third-party gateways can publish like the Heimdall agent does:

- **Connection**: MQTT 5 to the backend broker (`1883`, or TLS), user name `heimdall_agent:{machine_identifier}`,
  password = the agent key; also set the MQTT 5 user property `x-agent-key` on each publish. The broker binds the
  connection to that machine identifier: it may publish only to its own `heimdall/devices/{machine_identifier}/…`
  topics (`system_info`, `plc_memory`, `telemetry`, `events`, also as last will) and subscribe only to its own
  `commands`; anything else is refused. Packets above 4 MiB close the connection (`MQTT_MAX_PACKET_SIZE`).
- **Topic**: `heimdall/devices/{machine_identifier}/plc_memory` with a stable machine identifier per device.
- **Identity**: the machine identifier inside a payload must equal the topic's; a mismatch is quarantined.
- **Payload**: protobuf `AdsPlcMemoryBlock` (`src/shared/Heimdall.Contracts/Protos/telemetry.proto`): put the
  values into `structured_value` as one field per value, named after station fields (`SpindleRpm`,
  `TemperatureC`, `PowerKw`, `PartsProduced`, `CycleTimeSeconds`, `MachineState`, ...), `quality`, a
  source `timestamp`, and metadata `StationId` when the device serves several stations.
- **Registration**: publish a `SystemInfoRequest` on `…/system_info` first (hostname, MAC, machine
  identifier), so the device appears as a controller that an engineer binds to its station.
- **Behaviour**: unchanged blocks are dropped by the backend and only forwarded as a keep-alive every 10 s;
  publish at the rate you need, the backend coalesces a backlog per symbol.

Devices that already speak OPC UA, OPC UA PubSub, Modbus TCP or ADS need no custom publisher: point a
Heimdall agent at them ([Edge Agent Guide](EDGE_AGENT_GUIDE.md) §5).

## 5. Live events (SignalR)

Browsers and dashboards can follow `/hubs/maintenance` (session cookie or `access_token`): ticket events,
`StationTelemetryReceived` / `StationOscillationReceived`, `AlertRaised`, `AgentLifecycleChanged`,
`InventoryUpdated`. Call `SubscribeStations([...ids])` to receive only those stations' telemetry and
`Unsubscribe()` to go back to the organisation feed; re-subscribe after reconnecting.

## 6. Certificate status

Heimdall-issued certificates carry CRL and OCSP locations when `HEIMDALL_PKI_PUBLIC_URL` is set.
`GET /api/v1/certificatemanagement/crl?format=pem` returns the current CRL of the active Heimdall CA;
`POST /api/v1/certificatemanagement/ocsp` (or `GET …/ocsp/{base64 request}`) answers OCSP requests.
Both are public and also reachable on the web origin. The trust bundle for clients that must trust Heimdall
is `GET /api/v1/certificatemanagement/trust-bundle`.

## 7. Copia webhook

Configure Copia to call `POST /api/v1/Copia/webhook`; it sends the event type in `X-Copia-Event` and an
HMAC-SHA256 of the body in `X-Copia-Signature-256`, keyed with `COPIA_WEBHOOK_SECRET`. Without the secret the endpoint answers 503 outside development; with it, a missing
or wrong signature is rejected.
