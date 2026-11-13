# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.0.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

### Added
- **Remote-desktop gateway** (`HEIMDALL_REMOTE_DESKTOP_GATEWAY`, off by default): noVNC through an authenticated BFF WebSocket relay (`/api/remote-desktop/{controllerId}`) to the controller's registered endpoint only (resolved as the caller, RemoteExecution, optional `HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS`, 4 relays per user / 64 total, logged), so controller VNC ports stay off workstation networks.
- Per-user telemetry bubble presets on the plant map (`auth.user_preference`, Drizzle `0009_user_preference`); ticket service-log card; live alert feed from `AlertRaised`; per-station SignalR subscriptions for single-station views (re-applied after reconnect); controllers refresh last seen / disk / CPU / RAM from `TelemetryReceived`; station 3D model link editor.
- **Alert rules in the backend**: stored rules (metric threshold, telemetry stale, open tickets) evaluated on ingestion and by a 30 s sweep; persisted alerts with cooldown / dedup, SignalR `AlertRaised`, `api/v1/alert-rules`, `api/v1/alerts` (+ acknowledge).
- **Station telemetry history** in PostgreSQL (`station_telemetry_minutes`, per-minute aggregates written in 15 s batches, `Telemetry:HistoryRetentionDays`, default 30); trends read it (`source: "history"`). PLC operating-hours counters (`machine_hours`) give `totalMachineHours` and runtime-based MTBF on fleet stations.
- **Ticket SLA due dates** (`slaDueAt`, `TicketSlaPolicy` setting, default 12 / 24 / 72 / 168 h, backfilled); fleet summary `slaCompliancePercentage` / `slaWarnings`; `GET/POST tickets/{id}/comments`, `GET tickets/{id}/service-logs`, `GET Machine/{id}/service-logs`.
- **Inventory ledger**: atomic `use` / `restock` (one conditional `UPDATE … RETURNING`; 80 concurrent takes on 50 units give exactly 50), `inventory_usage_records`, `serialize` and `lifecycle` endpoints, lifecycle `condition`, `createdAt` / `updatedAt`; `PUT` takes minimum stock, manufacturer, supplier, condition and cost.
- **Automation API keys** in the backend (`automation_api_keys`, SHA-256 hashed, scoped, organisation-bound, revocable; `api/v1/automation-api-keys`) and an `AutomationApiKey` scheme for `api/v1/automation/security-groups/{mappings,evaluate}`; mapping provenance (`sourceTicketId`, `sourceSystem`, `requestedBy`, `approvedBy`, `reason`).
- `GET api/v1/systemsettings/admin-role-delegation/effective` for every signed-in user; kiosk tickets through the BFF (`POST api/v1/terminal/tickets`, bound stations only); inventory filters on global search (`filters=manufacturer:…,status:…,itemType:…,condition:…`); machine-group member endpoints; SignalR `SubscribeStations` / `Unsubscribe`.
- Live agent lifecycle in the UI (`AgentLifecycleChanged`): controllers show Online / Stopped / Offline at once; agent crash reports panel in the client details admin tab (`GET /api/diagnostics/crash-reports`).
- Machine groups: tree of any depth (only three levels rendered), editable group type, member machines and owning organisation, machine types from the fleet, delete confirmation (`ConfirmActionDialog`).
- Right-click menus for the secondary lists (machine groups, security-group mappings, API keys, alert rules, ticket templates, telemetry recipes, spare-part policies, delegation rules, technicians, clusters).
- `/dashboard/users?q=` deep link (a `user:` search opens the filtered directory); Machine Alarm card on ticket detail.
- `agent_crash_reports` (migration `20261113003331_AgentCrashReports`): agent crash telemetry is stored, attributed to its client PC with a Critical `AgentCrash` event, and listed at `GET /api/v1/DiagnosticSnapshot/crash-reports` (EndpointConfigManagement, tenant-filtered).
- SignalR `AgentLifecycleChanged` (`AgentLifecycleBroadcastDto`) for every ingested agent lifecycle report (organisation + platform admins).
- Supervised agent restart: after 3 memory checks above `MaxMemoryMb` despite full GCs the supervisor records a planned `service_restart` and exits with code 75; `install-service.ps1` sets `sc failureflag 1`.
- Fleet simulator: on start it auto-closes machine-raised tickets a previous run left open on its stations (`SIM_CLEANUP_TICKETS=0` disables; tickets raised by people are untouched).
- **Parallel MQTT ingestion** (`Services/Mqtt/MqttIngestionDispatcher.cs`): the receive handler only queues; each device (machine identifier) has its own FIFO, and up to `Mqtt:IngestionParallelism` devices are processed at once (default core count clamped 2..8, `1` = sequential). A queued PLC block is replaced by a newer block of the same symbol (`Mqtt:CoalescePlcMemory`), per-device queues are bounded (`Mqtt:IngestionLaneCapacity`, 256; drops the oldest PLC block, never system info or events), and a worker yields a device after 16 messages so a chatty controller cannot starve the rest. Counters and queue delay: `GET /api/v1/admin/mqtt-ingestion`; a warning is logged while the delay exceeds 5 s.
- Telemetry batches (`telemetry` channel) are decoded (`TelemetryBatchDecoder`: gzip / deflate / zlib / brotli, protobuf `TelemetryDataBatch` or a JSON array of points, 16 MiB cap) instead of being acknowledged as "1 processed"; undecodable payloads are quarantined. Points are counted, not stored yet.
- **Kiosk: read-only tickets and QR codes.** Tapping a station ticket on the kiosk (full view and overlay) shows it read-only: status, priority, line stop, alarm, assignee, technician check-in time, description, latest notes. "Show QR code" on a ticket encodes a technician check-in (recorded as the ticket's QR pickup) or opens the ticket on a phone; the header's "Show QR" gives the station code (report from a phone, open the station). Inline panels, no modal overlays.
- **README gallery refresh** with `just gallery [mode] [names]` (`tools/capture-gallery.cjs`): 17 screenshots, among them the 3D digital twin, and five clips (kiosk, kiosk overlay, plant map, live telemetry, search and context menu) captured from the dev stack; the clips through Chrome's screencast and ffmpeg.
- **Station-centric Live Telemetry hub** (`/dashboard/telemetry`): fleet summary tiles, station directory grouped by line, live dynamics with trends, OEE/production KPIs, tickets/SLA flags, bound controllers and deep links (`?station=`, `?controllerId=`). Dev-only simulator control panel.
- **Station process simulation** in the fleet simulator (enterprise + Nordvik demo datasets) with runtime scenarios (fault, drift, line stop, maintenance, demo story); recipes `just sim-demo`, `just sim-scenario`, `just test-simulator`. Cross-language contract fixture between the simulator and the backend extractor.
- **Per-component links**: `GET/PUT/DELETE /api/v1/ClientPc/{id}/remote-access[/vnc]` (VNC endpoint stored per controller) and station `model3dUrl` resolution in the station tree. Dev/demo seeds link every controller to the dev gateway and every station to the sample model.
- `just dev-setup` checks for the ASP.NET Core runtime; `just pgadmin reset`.
- **Server-side global search**: `GET /api/v1/search?q=&kinds=&limit=` (stations, controllers, tickets, users, inventory) through the tenant-scoped `AppDbContext`, proxied as `/api/search`; the browser ranking remains the fallback. Search-engine evaluation (PostgreSQL kept over OpenSearch / Meilisearch / Typesense, with measurements) in `docs/TODO/search.TODO.md`. Optional `pg_trgm` indexes: migration `20261111103000_SearchTrigramIndexes`.
- **Fleet analytics on real data**: `GET /api/v1/Analytics/fleet-stations`, station list grouped by line / sub-line / project / business unit / machine type / organization / live state with per-group roll-ups, sticky group headers in a scrolling viewport, column / filter / sort choices persisted per browser, explicit "no data" states instead of constants.
- **Global right-click menu**: `v-ctx` directive with one delegated listener; entity-aware actions on tickets, inventory, machines, controllers, telemetry, analytics, users and search results. Deep links (`/dashboard/machines?id|tree|decommission`, `/dashboard/tickets?query|stationId|handle`, `/dashboard/map?stationId`, `/dashboard/clients?selected`) are honoured.
- **Agent daemon hardening**: atomic, checksummed persistence with backups and a recovery journal for config, machine identity, master seed and spool; validated config updates; client-side telemetry sanity filter; crash records; lifecycle (power) reports on the events topic (previous-run classification, OS shutdown evidence, MQTT last will) ingested by `AgentLifecycleIngestor` into `agent_events` and `system_metadata.AgentLifecycle`.
- **PLC memory change gate**: unchanged PLC blocks are no longer reprocessed or rebroadcast (keep-alive every 10 s; `Telemetry:PlcMemory:KeepAliveSeconds`, `PersistIntervalSeconds`).
- **Simulated plant activity**: the fleet simulator drives every station and controller, raises tickets from simulated faults through the backend API and works them to closure, and consumes spare parts. Seed datasets hold reference data only (machine-group hierarchy, crews, component slots) with validators for referential integrity. `just sim-reset`, `just sim-rate`.
- Single role catalogue (`app/utils/roles.ts`) mirroring `SecurityConstants.cs` and the backend policies, with a drift test.
- **Organisation management** by Heimdall admins, middle managers and up, or holders of the grantable `organizations.manage` permission (`OrganizationManagement` policy; BFF routes for organisations, members and invitations). Drizzle migration `0007` adds the Better-Auth plugin columns that were missing.
- **Lua KPI authoring**: "New KPI" wizard (OEE, availability, scrap rate, MTBF, cycle-time deviation), inline API reference checked against the backend Lua APIs, test runs against a chosen station.
- **PKI trust store** for AD-issued and Heimdall-issued certificates; Heimdall CA self-signed or subordinate to an enterprise / AD CA (CSR flow); user and computer certificate mapping (migration `PkiTrustStore`).
- **Double-signed plugins**: the installing user signs the package, the server countersigns with its computer certificate, agents verify both (`scripts/sign-plugin.sh`, `scripts/Sign-HeimdallPlugin.ps1`).
- **Kiosk overlay**: compact always-on-top terminal layout (`?overlay=1`) and `infra/windows/tray/Start-HeimdallTerminal.ps1` (chromeless Edge / Chrome app window); computer-certificate authentication behind a TLS-terminating proxy in production.
- **Per-station freshness**: stale after 3 missed samples of the station's own interval (arrival-based, including unchanged blocks); OFFLINE when a controller's agent sent its MQTT last will.
- **Bounded logging**: backend file logs with size / age rotation and a non-blocking spool, runtime verbosity via `/api/v1/admin/logging`; dev logs in `<repo>/.logs` through `tools/logpipe.py`.

### Security
- **Kiosk tokens are station-bound**: `HEIMDALL_TERMINAL_TOKENS` entries are `<token>@<clientPcId>:<station>|<station>` (unbound entries ignored), so a token kiosk no longer opens any station or reads its organisation's tickets. Kiosk tickets and `workstation-identity` send `X-Heimdall-Service-Key`.
- Automation API keys and security-group mappings live only in the backend; the BFF forwards only the presented key and dropped its in-memory key store with the published demo keys. `POST /api/infra/alerts/evaluate` needs EndpointConfigManagement, ticket template writes FunctionalSettingsManagement (both needed only a session).
- **BFF tickets are tenant-scoped**: reads go to the backend as the caller (`server/utils/ticketAccess.ts`), so `GET /api/tickets` returns what the backend's tenant filter returns plus the caller's BFF-only tickets; single reads and every write re-read the ticket as the caller (404 for another tenant's ticket, also by number). The cache is split by `organizationId` (`TicketScope` mirrors `TenantScopeMiddleware`; unknown organisation fails closed) and answers alone only while the backend is unreachable. PATCH can no longer set `id` or `organizationId`. Before, one in-memory list served every session and tenant.
- Parts inventory, skills and ticket templates are kept per organisation (`server/utils/organizationPartitions.ts`); every tenant read and wrote one shared instance. The unused `/api/notifications` API (one global list, any target user) is removed; the Teams out-of-office toggle matches ids exactly (a display-name substring match toggled other people); `POST /api/tickets/settings` applies known keys only.
- **Agent commands are signed over an envelope** (type, target machine identifier, issue / expiry time, nonce, payload); agents check target, validity window and signature and reject replays through a persisted nonce ledger (`state/command-nonces.json`). Payload-only signatures are still emitted until `HEIMDALL_LEGACY_COMMAND_SIGNATURES=false`; new agents accept them only with `AllowLegacyCommandSignatures`.
- `push-agent-master-policy` targets one organisation (given or the caller's; all only with `allOrganizations: true`); it queued to every client PC of every tenant. `AgentCommand` refuses client PCs of other organisations (404) and PCs without a machine identifier (409).
- `POST /api/v1/pki/workstation-identity` requires the BFF service key (`HEIMDALL_BFF_SERVICE_KEY`, `X-Heimdall-Service-Key`); it was anonymous and revealed station bindings for any valid certificate. The backend accepts the `__Secure-better-auth.session_token` cookie (HTTPS hub 401).
- Automation keys and tenant IT administrators can no longer map directory groups to platform-administration roles; mapping writes are audited; database-backed automation keys never fall back to the Development administrator.
- **BFF `/api` is deny-by-default** (`server/middleware/03.apiAuth.ts`): every route needs a session unless listed in `PUBLIC_API_ROUTES` (auth, health / ready, kiosk terminal, API-key automation, dev-gated mocks); about 80 routes had no check of their own. Policies on BFF-only writes (SystemAdministration for the MFA policy and audit log, SkillsManagement, ComponentManagement for BFF inventory writes, EndpointConfigManagement for telemetry metric and Copia controller routes, FunctionalSettingsManagement for ticket settings, ItAdministration for `POST /api/activedirectory/reconcile`, which was anonymous).
- `requireSelf`: `/api/user/copia-key` and Copia sync act on the session user only (any `userId` could read, set or use another user's Copia key).
- MFA: 5 wrong codes per account and 20 per client address in 15 min, then 429 with Retry-After; disabling MFA requires a current code. `requirePolicy('ItAdministration')` honours the pseudo-IT-admin delegation (fails closed).
- The BFF reads the `__Secure-better-auth.session_token` cookie: behind HTTPS every backend call had gone out anonymous. Remaining raw-header forwarding (telemetry config / templates / dispatch, inventory filter / tree, Copia, `/hubs/*`, kiosk ticket push) replaced by `backendAuthHeaders`. SignalR authenticates with the httpOnly cookie instead of reading `document.cookie`.
- **Agent local API locked down** (`src/agent/App.Agent.Daemon/LocalApi/`): binds `http://127.0.0.1:5998` unless `AGENT_URLS` is set; `GET /api/config` and the diagnostic dump redact `ExtensionApiKey` and every secret-named property; `POST /api/config`, `/api/trigger-report`, `/api/ads/toggle` and `GET /api/diagnostics/dump` require `X-Heimdall-Local-Key` (`HEIMDALL_LOCAL_API_KEY`, else a generated `<state dir>/local-api.key`, 0600 / admin-only ACL). Dashboard, tray, Windows test VM, host tooling and Compose (5998 on host loopback) updated.
- **Every queued agent command is signed by the backend** (`ICommandSigner`, `HEIMDALL_MASTER_PRIVATE_KEY`): `FILE_CHECK` and the diagnostic-snapshot trigger were unsigned, `UPDATE_CONFIG` / `SET_MASTER_POLICY` stored caller-supplied signatures. Queuing answers 503 without a key outside Development / Test; the `PluginService` DI registration now applies that rule (it never received the environment).
- **Fail closed outside Development / Test**: the embedded broker refuses every client without `HEIMDALL_AGENT_KEY` (`AgentKeyPolicy`); the Copia webhook answers 503 without `COPIA_WEBHOOK_SECRET` and requires the signature header when a secret is set (a missing header skipped verification); dev features (incl. the agent ADS toggle) stay off in Production even with `HEIMDALL_ENABLE_DEV`; `StartupSecurityPosture` logs missing secrets. `DiagnosticSnapshot/crash-telemetry` and `recipe-changed` require `X-Heimdall-Agent-Key`.
- **Tenant-scoped caches**: ticket lists and dashboard metrics were cached under global keys; tenant-filtered caches use tenant-scoped keys, and invalidation uses namespace generations in Redis (`NamespacedKeyAsync` / `InvalidateNamespaceAsync`) instead of `RemoveByPatternAsync`, which never reached Redis.
- `DelegationController` personnel groups take the organisation from the caller's `OrgId` claim only.
- **Spool encryption at rest**: `SpoolEncryptionMode` `AES_256_GCM` / `DPAPI` encrypt spool records (`<state dir>/spool.key`, DPAPI-wrapped on Windows, 0600 on Linux); legacy plaintext records still drain; an encryption failure drops the record instead of writing clear text.
- **MFA enrollments persisted** in `auth.mfa_enrollment` / `auth.mfa_backup_code` (Drizzle `0008`): TOTP secrets AES-256-GCM encrypted (HKDF from `HEIMDALL_ENCRYPTION_KEY`, bound to the user, fails closed outside dev/test), backup codes stored as keyed digests and shown only at setup / regeneration, a TOTP code is accepted once, pending setups expire after 15 min, MFA events audited.
- **SSO simulation issues real signed Better-Auth sessions** (server-only plugin endpoint, httpOnly signed cookie), so `/api/auth/admin/*` and sign-out work for it; bare `sso_` tokens are no longer resolved; available only with `HEIMDALL_ENABLE_DEV=true` and never under `NODE_ENV=production`.
- **Rank rule**: roles are granted only strictly below the granter's rank and only lower-ranked users are administered (`system_admin` / `heimdall_admin` may act at their own rank); an engineering admin can no longer grant `it_admin` or act on peers. The users page offers only grantable roles.
- **Identity Studio writes pass the admin-endpoint rules** (`studioWriteGuard.ts`): user / role / session writes need a user-admin role plus the rank rule, organisation writes a Heimdall admin, seeding / tools / unknown writes `system_admin`; `it_admin` can no longer write roles there.
- `allowEngineeringAdminUserCreation` is enforced on `/api/auth/admin/*` for `engineering_admin`; Admin Role Delegation defaults to off in UI and BFF (one value from `GET /api/system/admin-role-delegation`).
- `/api/activedirectory/*` (ous, ous/approve, preview-import, import-hosts) require a signed-in user and proxy to the backend with the caller's session (they were unauthenticated); OU approval no longer provisions the approver as `it_admin`.
- `docker-compose.prod.yml` requires `HEIMDALL_AGENT_KEY`, `HEIMDALL_ENCRYPTION_KEY` and `HEIMDALL_MASTER_PRIVATE_KEY` (no placeholder agent key; the backend got neither of the other two).
- **Technician rules could mint administrators**: `TechnicianController.CreateRule` created an unknown `TechnicianId` as a user with the client-supplied `AssignedByRole` (e.g. `system_admin`) for any holder of `MaintenanceOperations`. Placeholder accounts are always technicians now; the BFF (`POST /api/technicians/rules`) also checks dedication governance against the session role and strips client `callerRole` / `callerUser*` / `assignedBy*`, and `createRule` (`technicianRulesStore.ts`) takes the caller separately (an empty role no longer grants full authority).
- **MFA bound to the session user**: `/api/user/mfa/{challenge,verify,setup,disable,backup-codes}` and `GET /api/user/mfa` act on the session account (401 without one, 403 for a `userId` naming someone else; `server/utils/mfaCaller.ts`). `verifyMfaChallenge` refuses unenrolled users instead of accepting any 6-character code, and the `123456` bypass is gone in every environment. Enrollments still live in Nitro memory.
- **BFF ticket routes require a signed-in user** (`server/middleware/03.ticketAuth.ts` for `/api/tickets/**`); the kiosk keeps its `/api/terminal/*` routes.
- `GET /api/terminal/machine/:id` no longer forwards raw client headers (cookies, `X-Organization-Id`, workstation token) to the backend; it sends `backendAuthHeaders` for operator sessions only.
- `useAuthSession.ts` admin and capability flags come from the policy role sets in `app/utils/roles.ts` instead of substring regexes; a user without a role reads as `user`, not `admin`.
- `SignIn.vue` no longer logs the e-mail, password length or sign-in response.

### Changed
- **Operator action (BFF)**: rewrite `HEIMDALL_TERMINAL_TOKENS` entries to the bound form; set `HEIMDALL_BFF_SERVICE_KEY` for the frontend too; apply Drizzle `0009`.
- The BFF uses the backend for kiosk tickets (no BFF duplicate), ticket comments, SLA due dates / compliance (shown as unknown instead of 100 % without data), inventory use / serialize / lifecycle and audits (usage ledger), alert rules (the browser no longer evaluates rules or auto-creates tickets), admin role delegation (`/effective`) and inventory search filters (`filters=`). "Push Policy" queues `SET_MASTER_POLICY` for the active organisation (all only on explicit choice by a system administrator); it used to save the template only. Trends read `source` / `resolutionSeconds`.
- One backend ticket mapper (`app/utils/backendTicketFields.ts`) for the BFF and SignalR; delegation clusters offer the fleet's machine types (`useFleetMachineTypes`); `componentsAndDelegationsStore` renamed `skillsStore`; one `cn()` and one relative-time helper. `docs/ENGINEERING_GUIDELINES.md` §2.1 "Frontend naming and layout". vue-tsc 158 → 1 unique error.
- **Operator action (domain work)**: apply the EF migrations AutomationApiKeys, SecurityGroupMappingProvenance, CommandEnvelopeSignatures, TicketSlaDueDates, InventoryLedgerAndLifecycle, AlertRules, StationTelemetryHistory; set `HEIMDALL_BFF_SERVICE_KEY` (backend and frontend; kiosks in production); set `HEIMDALL_LEGACY_COMMAND_SIGNATURES=false` once every agent is updated.
- Station arrival times are shared between backend instances through Redis (every 5 s per changed station); station telemetry SignalR events go to `org-stations:{org}` / `station:{id}` groups (clients that never subscribe still get every station).
- `system_info` reports invalidate the inventory cache and send `InventoryUpdated` only when inventory data changed; the machine group API takes and returns DTOs (`groupType` by name or number, `machineIds`). Removed unused agent settings `MaxNetworkEgressBytesPerSec`, `DeadbandTolerancePercentage`, `DeltaEvaluationAlgorithm` (old `agent.json` files still load).
- Ticket auto-close and retract go to the backend first and cache its ticket (no duplicate history); `retractedBy` defaults to the session user. Agent commands carry no client signature; the signing 503 is explained in the UI.
- `StationDetailWorkbench` is a modal dialog (`aria-modal`, focus trap, Escape, focus restore) and loads each station once.
- Nuxt DevTools is opt-in (`HEIMDALL_NUXT_DEVTOOLS=true`). `SIGNALR_HUB_URL` in the prod / staging compose files is the same-origin `/hubs/maintenance` (was an internal hostname the browser cannot reach).
- Removed the unmounted TagContextSearch stack (and its sample data / indexer) and the dead `machineGroupsStore.ts`.
- **Operator action**: set `HEIMDALL_MASTER_PRIVATE_KEY`, `HEIMDALL_AGENT_KEY`, `HEIMDALL_ENCRYPTION_KEY` (backend and frontend) and, for Copia, `COPIA_WEBHOOK_SECRET`; apply the EF migration `AgentCrashReports` and Drizzle `0008`; on existing Windows agents run `sc.exe failureflag HeimdallAgent 1`; back up `state/local-api.key` and `state/spool.key` and exclude them from write filters. Old Redis cache entries are orphaned until their TTL (key format changed).
- Ticket auto-close and retract write the change-history entry and transition comment in the backend (`TicketAuditTrail`), so direct backend calls are recorded; on retract the authenticated caller is the author ("on behalf of" the given name).
- `useAuthSession` admin and tier flags derive from exact role sets in `app/utils/roles.ts` instead of substring regexes; the plant director's dedication tier is `manager`.
- Unwired agent `MultiRecipeRuntimeMerger`, `DeadbandEvaluator` and `PriorityBandwidthThrottler` removed (no producer, no backend consumer); design kept in `EDGE_AGENT_AND_PROTOCOLS.md`. `AgentCommandConfigUpdateDto.Signature` / `PushMasterPolicyDto.Signature` removed.
- MFA recovery codes cannot be viewed again; "Manage recovery codes" shows the remaining count and regenerates.
- **Signing keys**: outside Development / Test, `PluginService` no longer signs plugin packages or commands with a key generated at start; without `HEIMDALL_MASTER_PRIVATE_KEY` the plugin register / push endpoints answer 503. Set the variable in production and staging.
- The backend no longer subscribes to `heimdall/devices/+/recipes/request` (no publisher, no handler).

### Fixed
- vue-tsc is clean (Better-Auth Studio event adapter maps Heimdall `mfa.*` types); the Security Groups page no longer invents seed mappings when the backend is unreachable.
- SignalR ticket pushes showed a different ticket number than the list and kept the numeric `pendingReason`; infrastructure-alert tickets never reached the store (a lazy `require` threw and was swallowed); duplicate `#tags` on new tickets; `/dashboard/tickets/monitor` asked for a missing layout; template Date fields rendered as text boxes; inventory amounts labelled GBP without conversion; crashes on empty lists and zero-touch events.
- Admin role delegation read as enabled when never saved; machine group `PUT` ignored group type, interface contract and technology key; concurrent stock takes lost updates; every `system_info` report rewrote all hardware rows (JSON compared by reference); auto-close / retract responses lacked the transition comment; config updates delivered as signed commands were verified twice.
- `useAuthSession` never read the Better-Auth session or active organisation (wrong Ref access); the client-details admin tab never showed (`role === 'admin'`); `authClient.admin.setRole` rejected Heimdall roles.
- The BFF ticket mapper dropped alarm code, controller source and probes and passed `changeHistory` / `telemetrySnapshot` through as strings; list refreshes wiped cached comments.
- LogPartModal never rendered template spec fields; the audit log read inventory fields that do not exist; the Security Groups Jira snippet ran `{{issue.*}}` as Vue expressions; kiosk tickets sent an originator type the backend does not know; the FILE_CHECK command body was malformed. vue-tsc: 349 → 158 unique errors (`server/` and `nuxt.config.ts` clean).
- OU approval writes the backend's `ad_ou_governances`, which the AD import checks (it wrote a Nitro-memory map); revoking an OU no longer approves it as `read_write`.
- Frontend unit tests no longer write to the dev database: `useDb()` is a per-file in-memory PGlite with all Drizzle migrations, and refuses real databases under Vitest unless `TEST_DATABASE_URL` is set.
- Telemetry ingestion invalidated unscoped inventory keys that never matched the tenant-scoped entries (stale inventory until TTL); write-only per-ticket cache entries removed.
- **Tickets created through the BFF reach the backend**: `POST /api/tickets` creates in the backend first and caches the returned GUID ticket (4xx passed through, 502 when the backend is unreachable, nothing stored). `toBackendTicketPayload` (`ticketsStore.ts`) sends no `tkt-<timestamp>` id, numeric `PendingReason` / `EscalationHandoverState`, GUID-only `machineId` / `clientPcId`, and no fabricated `telemetrySnapshot`. `ensureTicketInStore` is gone, so ticket actions answer 404 for unknown ids instead of inventing `STATION-01` placeholders; backend enums are read back as names and the PATCH sync no longer resets `pendingReason`.
- Station freshness and the PLC change gate use the MQTT receive time, so an ingestion backlog no longer makes old data look fresh.
- `ClientPc.LastOnline` moved backwards when an agent drained its spool; it now only moves forward.
- The station snapshot read-merge-write is serialised per station, so two controllers bound to one station no longer overwrite each other's fields under parallel ingestion.
- Backend CPU under the enterprise simulator: telemetry ingestion queried `lua_scripts` once per metric of every station block (~370 queries/s, nearly all finding nothing). Active script ids are cached per trigger (writes through the service take effect at once, 10 s TTL for edits made elsewhere). Measured on the dev stack: EF queries 435/s → 70/s, allocations 53 → 16 MB/s, CPU ~75 % → ~21 % of a core at ~29 MQTT msg/s.
- SignalR aborted every receiving connection when a ticket broadcast carried a cyclic entity graph (`Machine → LineGroup → Parent → Children`); the hub's JSON protocol now ignores cycles like the MVC serializer.
- Inventory views refetched their whole dataset on every `InventoryUpdated` (one per agent heartbeat, several per second); refreshes are coalesced to one leading and one trailing refresh per 3 s.
- `just tui`: quitting with "stop services" froze the TUI while `just stop` ran inside the curses screen; the TUI now exits first. Actions started from it no longer inherit its terminal as stdin.
- The backend's `dotnet watch` exits when a watched directory disappears (a branch switch), leaving the backend and the embedded MQTT broker down; `just start backend` now restarts it.
- Live telemetry cards never showed data (listened for fields the backend does not send; sparkline canvas ref was never bound); unreported values are no longer rendered as `0`.
- Fleet simulator still used gRPC although ingestion is MQTT-only, so no simulated data reached the backend.
- Remote view always connected to one hard-coded host/port and the 3D twin always loaded the sample model, regardless of the selected controller/station. Controller detail card, station diagnostics tab and station schematic showed invented values / one hard-coded sample cell; they now show the component's own data or an explicit empty state.
- Agent heartbeats wiped operator-managed keys in `system_metadata`; unpinning a controller detached it from its stations without removing the pin.
- Machine cards were not clickable as a whole; context menu was broken in the line/technology views; decommissioned stations never appeared under their filter.
- Global search: stale-result races, per-keystroke refetching, ranking, generic result links, hijacked Ctrl+V/Ctrl+X, HTML-rendered entity names (see `docs/TODO/search.TODO.md`).
- Fresh dev database: PostgreSQL crash-looped on the TLS key ownership (`infra/database/pg-entrypoint.sh`); the init script duplicated EF tables; Drizzle auth migrations failed on a fresh database and lagged `schema.ts` (`0005` fixed, `0006` added); `just dev-setup` now applies the Drizzle migrations.
- Simulated SSO overwrote existing users' roles and created sessions without an active organization, hiding all machines from the admin.
- SignalR console flood (`PlcMemoryReceived`), search bar crash (`_ctx.setTimeout is not a function`), ticket monitor hydration mismatch.
- Machine groups: sub-groups were created as roots, deleting a group with sub-groups failed, parent cycles were accepted, the Technologies view was empty.
- The BFF showed hard-coded sample tickets next to real ones.
- Nuxt dev server ran out of heap after hours: vue-i18n's DevTools setup retained every SSR-rendered app; better-auth store listeners leaked per render.
- Kiosk terminal answered 401 for SSO-simulation sessions; the on-screen keypad is gone.
- The Windows VM agent could not reach a backend running on the host (`backend` host alias).
- Captured dev-service starts (TUI, scripts) hung because the log pipe kept the caller's output open.
- `dotnet watch` restarts collided with the previous backend still holding its ports (the watcher killed `dotnet run` without a grace period and orphaned the app). Dev services now stop by their recorded process session (`tools/devproc.py`) instead of `pkill` patterns that could also hit unrelated processes; the backend waits briefly for its ports in Development.
- The machines page froze with the station panel open: every live hub message replaced the whole station-KPI map, so all station cards re-rendered about 60 times a second with 100 simulated stations. The telemetry store now updates per station and commits hub bursts at most every 250 ms; "last sample" times on the cards and in the station panel follow a 15 s clock instead of other stations' traffic.
- Flaky agent lifecycle test (asserted on the retry journal before it had drained) and remote-viewer tests (fixed 50 ms sleeps).
- BFF ticket routes called the backend without the user's session (status, escalate, reserve, QR pickup, retract, auto-close, update, create, lookups) and dropped every error, so outside development ticket changes made in the web UI never reached the backend; the list and stats routes forwarded raw client headers instead. They now use the caller's session (`backendAuthHeaders`), send `EscalationHandoverState` as the backend's enum number (string values failed every update and escalation with 400) and log sync failures.
- Packaged Linux agent: `HEIMDALL_SPOOL_DIR` was ignored and the spool, crash dumps and default state directory pointed at paths the systemd unit makes read-only (crash dumps even stopped the agent from starting). The spool now follows `HEIMDALL_SPOOL_DIR` with writable fallbacks; `agent.env.example` sets `HEIMDALL_STATE_DIR`.
- Leftover gRPC / telemetry-mTLS wording in the PKI settings page, the Windows tray notification, compose files and code comments; the agent no longer enables HTTP/2 cleartext, which only the gRPC client needed.
- Swagger "Authorize" token was never sent with requests. pgAdmin: reserved `.local` default e-mail, unwritable bind-mounted data directory, and `just pgadmin` joining a different compose network than the dev database.

### Security
- The backend accepted any `X-Api-Key` starting with `hmd_` as `system_admin`; only keys listed in `HEIMDALL_AUTOMATION_API_KEYS` are accepted now.
- Security-group BFF routes were anonymous (enrol any user into any organization as owner, mint automation keys); they now require `ItAdministration`. Demo automation keys exist only with dev features on.
- Anonymous reads of users and organizations closed; `/api/auth/admin/*` no longer lets an administrator grant themselves or others a higher role; organization creation limited to platform admins.
- Tenant-scoped results were cached under global keys in `ClientPcController` / `InventoryController`; removed members kept tenant access; the backend's session cache was never invalidated after role / organization changes.
- `PluginController` had no authorization; plugin uploads now require `EndpointConfigManagement` and a verified user signature.
- Lua scripts could change machine-group memberships of any organisation; they are limited to platform-managed groups.

### Changed
- The user directory is global for signed-in users; machine groups are readable by everyone and writable per owning organisation (migration `MachineGroupOrganization`).
- Global search lists stations, controllers, tickets and people before inventory.
- The KPI Builder was removed (Lua is the KPI tool); `/dashboard/inventory` reads and writes backend inventory data instead of a fixture.
- EF Core SQL logging defaults to Warning, also in Development; `just start frontend` exports the dev flags from `.env.dev`.
- **Documentation**: every diagram under `docs/` was checked against the code and redrawn where it was wrong (agent pipeline, ingestion, data model, PKI and signed commands, kiosk path, deployment, plant map pins, sequence-diagram generator); the surrounding prose now agrees, designed-but-unbuilt parts (deadband / throttling pipeline, real PLC drivers, OPC UA server, Power BI push) are labelled as such, and the TISAX table separates what the code enforces from what the deployment must provide. The thesis notes describe the current system.
- **Plant map pins**: stations are colour-coded pins instead of pills (critical: faulted or SLA breached; warning: warning state, SLA due within 2 h or critical ticket, OEE below 70 %; maintenance; idle; running; no data), with a legend; clicking a pin opens the station card. Pin states are sampled once every 500 ms in five staggered slots and refreshed at once on hub ticket, critical-alert and status events; the floor plan no longer animates (all 128 pins: ~7 % main-thread load, was ~40 %). The telemetry store commits operational-status changes immediately.
- **Canonical 5-State Industrial Ticketing & Orthogonal Escalation**:
  - Overhauled maintenance ticketing across frontend and backend to strictly 5 canonical statuses: `Open`, `InProgress`, `Pending`, `Resolved`, and `Closed`.
  - Decoupled escalation from status: tickets now feature orthogonal escalation flags (`isEscalated`, `escalationReason`, `escalatedAt`, `escalatedBy`, `escalationClosedAt`, `escalationClosedBy`), enabling escalation and de-escalation in any status.
  - Replaced legacy pending states with strongly typed `PendingReason` enum (`None`, `Parts`, `ExternalOk`, `Action`), matching backend and frontend contracts.
  - Updated `TicketKanbanBoard.vue`, `TicketList.vue`, `TicketDetailDrawer.vue`, `TicketMetricsOverview.vue`, `TicketResolvedLog.vue`, and `useMaintenance.ts` to support canonical workflow, inline pending reason selection, and independent escalation controls.
  - Aligned status colors to IEC 60073 industrial standards and removed obsolete Korean labels.
- **Global Search Rebranding (`heimdallSearch`)**:
  - Renamed `useOmniSearch` to `useHeimdallSearch`.
  - Renamed search components to `HeimdallSearchBar.vue` and `GlobalHeimdallSearchModal.vue`.
  - Updated all dashboard views and test suites to use the unified `HeimdallSearchBar`.
- **Settings Page Modularization**:
  - Refactored monolithic 1,849-line `settings.vue` into modular tab components under `frontend/web/app/components/settings/`:
    - `SettingsProfileTab.vue`: Profile identity, avatar, password management.
    - `SettingsRolesTab.vue`: Role assignment and capability badges.
    - `SettingsSecurityTab.vue`: SSO, TOTP MFA configuration, Copia personal access token and compliance.
    - `SettingsAppearanceTab.vue`: System color mode selection.
    - `SettingsPersonasTab.vue`: Development persona switcher.
  - Reduced main `settings.vue` controller to 88 lines.

### Removed
- `autoAssignTickets` and `/api/tickets/settings`; caller-less BFF routes `/api/analytics/kpis`, `/api/components/*`, `/api/delegations/*`, `/api/pki/validate-endpoint`, `/api/skills/user*`, `/api/inventory/tags`, `/api/inventory/spare-parts/report`, `/api/tickets/templates/export-tcdut`, `/api/integrations/copia/{commit-runtime,extract-config,notify-pending}` (with the BFF Copia demo pipeline) and `/api/v1/automation/security-groups/sync`.
- 17 unused components (DarkToggle, ForgotPassword, OTPForm ×3, DateRangePicker, InventoryAddModal / EditModal, SearchCard, StationComponentTreeModal, PartsInventoryList, DecommissionMachineModal, StationDetailModal, StationListTable, MachineGroupManagerModal, TicketTemplateCatalogModal, PreferredTechniciansModal), the composables `useInventory` / `useInventoryAssets`, the no-op `devTicketGenerator` plugin and the hard-coded `localhost:5001` backend fallbacks.
- `simulators/fleet/wmic_simulator.py` (reported over gRPC, which the backend no longer serves) and its generated gRPC stubs.
- **Legacy Code & Repository Hygiene**:
  - Removed deprecated root shell scripts (`run_dev.sh`, `run_simulators.sh`), migrating workflows to `justfile`.
  - Moved misplaced root architectural specs and roadmaps into `docs/architecture/` and `docs/guide/`.
  - Deleted unused backend repositories (`IClientPcRepository.cs`, `ClientPcRepository.cs`).
  - Purged fake and mock UI embeds: deleted `PowerBiTileEmbed.vue`, `GrafanaMassTelemetryEmbed.vue`, and mock server route `powerbi.get.ts`.
  - Deleted static seed mock tickets (`initialTickets.ts`), transitioning BFF to clean dynamic state.

### Added
- **Centralized Cache Key Factory & Backend Reliability**:
  - Implemented `CacheKeyFactory` in `App.Infrastructure.Caching` to centralize Redis/Memory cache key generation, eliminating hardcoded strings and resolving cache invalidation race conditions on ticket updates.
  - Added unit test suite `CacheKeyFactoryTests.cs` (215/215 backend tests passing).
- **Windows Edge Container Telemetry Fallbacks**:
  - Added non-WMI platform telemetry fallbacks (`/proc/meminfo`, `hostname`, `df -B1`) in `App.Agent.Daemon` to enable Windows containers to report CPU, memory, and disk health metrics to the central dashboard.

### Added
- **Unified Command Runner (`justfile`)**:
  - Implemented root `justfile` replacing shell script sprawl with clean, declarative `just` recipes:
    - Development lifecycle: `just dev`, `just tui`, `just status`, `just watch`, `just logs [service]`, `just clean`.
    - Granular service control: `just start-service <target>`, `just stop-service <target>`, `just restart-service <target>`.
    - Windows 10 LTSC Edge Agent container management: `just windows-*` (`start`, `stop`, `restart`, `status`, `logs`, `build`, `test`).
    - Database lifecycle & seeding: `just db-up`, `just db-down`, `just db-seed`, `just db-staging-seed`.
    - Staging stack management: `just staging-up`, `just staging-down`, `just staging-restart`, `just staging-status`, `just test-staging`.
    - Production stack management: `just prod-up`, `just prod-down`, `just prod-build`, `just prod-restart`, `just prod-status`, `just prod-logs`.
    - Automated test runner: `just test [subsystem]` (`backend`, `frontend`, `windows`, `seed`, `smoke`, `staging`, `all`).
- **Staging Environment (Isolated Database, Identical Seed Data, No Dev Features, Only Debug)**:
  - Configured staging mode with strict security guards:
    - Disabled all development bypasses, simulated AD OUs, Swagger OpenAPI endpoints, and dev login bypass: `ASPNETCORE_ENVIRONMENT=Staging`, `NODE_ENV=production`, `HEIMDALL_ENABLE_DEV=false`, `NUXT_PUBLIC_ENABLE_DEV_FEATURES=false`, `ENABLE_DEV_HTTP_SEED=false`.
    - Enabled diagnostic telemetry and state inspection only: `HEIMDALL_ENABLE_DEBUG=true`, `HEIMDALL_DEBUG=true`, `NUXT_PUBLIC_ENABLE_DEBUG_FEATURES=true`.
  - Configured dedicated staging database `heimdall_staging_db` seeded with the exact enterprise plant dataset (100 machines, 16 organizations, 56 client IPCs, 550 serialized spare parts, 23 bulk consumables, 107 Better-Auth users) via `seed_data/incremental_seed.sql`.
  - Created turnkey staging container definition `docker-compose.staging.yml`.
  - Authored automated staging verification test suite `tools/test_staging.py` (`just test-staging`) verifying 100% test pass rate across database referential integrity, dev gating 403 Forbidden enforcement, backend xUnit, and frontend Vitest suites.
- **Environment Configuration Templates**:
  - Created `.env.example`: Complete, documented template covering all configuration options, security entropy requirements, database connection strings, and telemetry ports.
  - Created `.env.dev`: Local development configuration with development defaults and dev feature flags enabled.
  - Created `.env.staging`: Staging environment configuration with `HEIMDALL_ENABLE_DEV=false`, `HEIMDALL_ENABLE_DEBUG=true`, and non-default cryptographic keys.
- **Production & Staging Operations Documentation**:
  - Authored comprehensive guide `docs/guide/PRODUCTION_AND_STAGING_GUIDE.md` detailing:
    - Step-by-step production deployment and management using `just`.
    - Linux Filesystem Hierarchy Standard (FHS) directory layout (`/opt/heimdall`, `/etc/heimdall`, `/var/lib/heimdall`, `/var/log/heimdall`).
    - Service user security, sandboxing, file permissions (`chmod 600` for secret files), and systemd service units.
    - Exhaustive configuration reference covering all environment variables, cryptographic keys (`HEIMDALL_ENCRYPTION_KEY`, `BETTER_AUTH_SECRET`, `JWT_SIGNING_KEY`, `HEIMDALL_AGENT_KEY`), database connection strings, and Nginx reverse proxy recommendations.
  - Updated `README.md` to feature `just` command runner instructions and environment template links.

### Fixed
- **Run TUI Crashes and Detachments on Hotkey Actions (`r` / `R`)**:
  - Fixed issue where pressing `r` (restart highlighted service) or `R` (restart all services) caused the interactive TUI dashboard (`tools/tui.py`) to crash or immediately detach.
  - Eliminated unconditional `pkill -f "tools/tui.py"` in `run_dev.sh stop_services all` that sent `SIGTERM` to the active TUI process.
  - Fixed unmapped service targets (such as `postgres`, `redis`, `grpc`, `windows_ads`) in `stop_services` falling into the `all|*` case.
  - Refactored `tools/tui.py` to invoke `just` recipes (`just restart-service <target>`, `just restart`, `just stop-service <target>`, `just start-service <target>`, `just windows-*`, `just test`), fully decoupling it from shell script side effects.
  - Wrapped modal drawing and resize handlers with safe `curses.error` bounds checking to eliminate unhandled rendering exceptions.
  - Added automated action suite `tests/test_tui_actions.py` systematically validating all key bindings (`r`, `R`, `s`, `w`, `t`, `p`, `l`, `c`, `?`, `q`, terminal resize) with 0 crashes and 0 detaches.
- **Samsung Andon Industrial Color Coding & 6-Stage Incident Workflow**:
  - Aligned the incident management lifecycle (`/dashboard/tickets`) across table (`TicketList.vue`), cards (`TicketKanbanBoard.vue`), drawer (`TicketDetailDrawer.vue`), and status workflows with Samsung Smart Factory Andon industrial standards:
    - **Red (`정지 / Line Stop / Alarm`)**: `Escalated` & critical line-stop alerts (`#DC2626` / `#EF4444`).
    - **Yellow/Amber (`경고 / Caution / Delay`)**: `Pending` incidents awaiting parts, approval, lab, SAP, or closure (`#F59E0B` / `#D97706`).
    - **Blue (`진행 / Active / Working`)**: `In_Progress` maintenance operations using Samsung Cobalt Blue (`#1428A0` / `#2563EB`).
    - **Cyan (`호출 / Call / Incoming`)**: `Open` incidents awaiting triage/dispatch (`#0EA5E9` / `#38BDF8`).
    - **Green (`정상 / Normal / Clear`)**: `Resolved` incidents with normal equipment clearance (`#10B981` / `#059669`).
    - **Slate (`종료 / Bypassed / Unresolved`)**: `Unresolved` and closed tickets (`#64748B` / `#475569`).
  - **Comprehensive Pending Reason & Authority Sub-Type System**:
    - Replaced rigid column structures with the 6 canonical stages: `Open`, `In Progress`, `Pending`, `Escalated`, `Resolved`, and `Unresolved`.
    - Added the ability to categorize `Pending` tickets into 6 granular sub-reasons: `Parts (Spare Parts)`, `Approval (Engineering/QA)`, `Lab (Testing/Analysis)`, `SAP/Traceability (ERP/MES)`, `External (OEM/Vendor)`, and `Closure (Higher Authority Sign-off)`.
    - Added sign-off role selection for Closure authorizations: `Controls Engineer`, `Group Leader`, `Maintenance Manager`, and `Plant Director`.
    - Implemented live pending sub-type filter ribbons with real-time incident counters in both Kanban columns and Table view.
    - Updated `TicketDetailDrawer.vue` with interactive 6-stage status selection, sub-reason picker, closure sign-off actions, and backward-compatible mapping for legacy granular statuses.
    - Enhanced `useMaintenance` and maintenance providers (`HeimdallSignalRMaintenanceProvider`, `RestFallbackMaintenanceProvider`, `OfflineQueueMaintenanceProvider`) to optimistically apply and persist pending reasons and authority roles.
- **Extended Tag & Stored Value Browser in FMFD OmniSearch**:
  - Integrated an interactive **Browse Tags & Stored Values** tab in `AutoTagSuggestionDropdown.vue` alongside the traditional results autocomplete.
  - Added live category filtering, stored value counts, dedicated stored values grid with live query matching, and one-click insertion of tag pills (`tag:value`) into active search bars.
  - Added global cross-category matching of stored values directly within the omni-search input bar.
- **Color-Mode Awareness & Dark/Light Theme System-Wide Modernization**:
  - System-wide modernization of all frontend components (`pages/`, `components/analytics`, `components/tickets`, `components/dashboard`, `components/controllers`, `components/layout`, `components/admin`, `components/ui`) to be fully color-mode aware.
  - Replaced hardcoded dark palette classes (`bg-zinc-900`, `bg-slate-900`, `text-zinc-100`, etc.) with adaptive Tailwind CSS semantic tokens (`bg-card`, `bg-background`, `text-foreground`, `text-muted-foreground`, `border-border`, `bg-muted`) ensuring WCAG AA contrast compliance across both dark and light modes.
- **Customizable Close Controls for Modal Dialogs & Sheets**:
  - Added `showClose` (default: `true`) and `hideClose` (default: `false`) props to `DialogContent.vue`, `DialogScrollContent.vue`, and `SheetContent.vue` with `data-slot="dialog-close"`.
  - Allowed custom dialogs to disable default absolute-positioned close buttons when custom header close buttons or shortcuts are present.

### Fixed
- **Modal 'X' Close Button Overlays & Duplicate Close Icons**:
  - Eliminated awkward and duplicate 'X' button overlays across all dialog and sheet components (`GlobalOmniSearchModal`, `PreferredTechniciansModal`, `RemoteQuickViewModal`, `StationComponentTreeModal`, `StationDetailModal`, `MachineGroupManagerModal`, `AssetTabbedEditor`, `ClientDetailsModal`, `MapPinningDialog`, `ControllerCommandModal`, `MachineQrModal`, `organizations.vue`, `CommandDialog.vue`, `TicketResolvedLog.vue`, `TicketDetailDrawer.vue`, `ImageAttachmentUploader.vue`, and telemetry `stream.vue`).
  - Added default right clearance padding (`pr-8 sm:pr-8` / `pr-10`) to `DialogHeader.vue` and `SheetHeader.vue` so that long title and description texts never visually collide with or run under the top-right close button.
  - Aligned custom header actions cleanly alongside dedicated close buttons and removed overlaps with helper hints like "Press ESC to exit".
- **CTRL + K Hotkey Flickering, Rapid Keydown & Spamming**:
  - Refactored `useGlobalSearchModal.ts` with a dedicated `triggerSearch()` method and a `300ms` state change debounce timeout.
  - Prevented modal toggling/flickering on key repeats or button spamming when `CTRL + K` is pressed while already open, instead refocusing the input and selecting all query text via `focusTriggerSignal`.
- **Page Re-paint & Reactive DOM Replacement Search Dismissals**:
  - Guarded click-outside and pointer-down-outside handlers in `GlobalOmniSearchModal.vue` and `OmniSearchBar.vue` against detached DOM nodes (`!document.body.contains(target)`).
  - Ensured background telemetry polling, SSE updates, and reactive component re-renders do not prematurely dismiss or break the active search popup.
- **Independent Standalone Packaging Infrastructure**:
  - **Self-Contained Edge Agent Packaging**:
    - Packaged `App.Agent.Daemon` as a single-file, self-contained executable for `linux-x64` and `win-x64` with zero external runtime prerequisites.
    - Integrated native Linux systemd service notification and watchdog integration (`Microsoft.Extensions.Hosting.Systemd` / `builder.Host.UseSystemd()`) alongside native Windows Services (`UseWindowsService()`).
    - Provided production systemd unit file `packaging/agent/heimdall-agent.service` with strict sandboxing and unprivileged service user execution.
    - Created automated service installer and uninstaller scripts for Linux (`install-service.sh`, `uninstall-service.sh`) and Windows PowerShell (`install-service.ps1`, `uninstall-service.ps1`).
    - Bundled template environment configuration (`packaging/agent/agent.env.example`) and JSON configuration (`packaging/agent/default-config.json`).
  - **Multi-Stage Production Containerization**:
    - Authored multi-stage production Dockerfiles with non-root security:
      - `agent/Dockerfile` (minimal ASP.NET 10 runtime, non-root user).
      - `backend/Dockerfile` (optimized .NET 10 Web API, non-root user).
      - `frontend/web/Dockerfile` (Bun multi-stage build, standalone Nitro server).
    - Created turnkey `docker-compose.prod.yml` enabling completely independent, single-command production deployment with PostgreSQL, Redis, MQTT broker, Backend API, Frontend Web UI, and optional Agent profile.
  - **Packaging Automation CLI**:
    - Created `scripts/package.sh` and cross-platform `scripts/package.py` automating the assembly of standalone distributions and compressed archives (`.tar.gz`, `.zip`) into `dist/`.
- **Repository-Wide Code Quality, XML Documentation & Architecture Modernization**:
  - Audited and resolved all dangling `TODO` and `FIXME` comments repository-wide.
  - Added XML documentation comments to backend controllers (`ActiveDirectoryController`, `CertificateManagementController`, `ClientPcController`, `DashboardController`).
  - Safeguarded `ActiveDirectoryController` to only fall back to built-in mock OUs when `EnableDevFeatures` is explicitly enabled.
  - Hardened `ConfigurationService` with thread-safe atomic config persistence (`.tmp` write followed by atomic `File.Move`).
  - Hardened `LocalTelemetrySpooler` with crash-resistant atomic spool writes.
  - Strengthened `ExtensionRegistry` with monotonic clock expiration tracking (`Stopwatch.GetTimestamp`) to prevent premature or stuck expirations caused by system clock adjustments.
  - Refactored `SetupApiNative` to document Windows Driver Kit constants and eliminate magic numbers.
- **General UI Standardizations & Design System Uniformity**:
  - Global button cursor styling: Added `cursor-pointer` to all button variants in `frontend/web/app/components/ui/button/index.ts` and registered global `cursor: pointer` on `button` and `[role="button"]` in `frontend/web/app/assets/css/tailwind.css` `@layer base`.
  - Harmonized colors and shapes in search modal, query dropdowns, file dropzones, and station tables/modals (`StationListTable.vue`, `StationDetailModal.vue`, `ControllerCommandModal.vue`) to standard semantic design tokens (`bg-card`, `bg-muted`, `border-border`, `text-primary`, `text-foreground`, `rounded-xl`/`rounded-2xl`).
  - Replaced browser `alert()` popups in `ControllerCommandModal.vue` with inline reactive error banners (`errorMessage = ref('')`).
  - Added explicit Escape key closure handler to `GlobalOmniSearchModal.vue`.
  - Enhanced accessibility: Added `role="button"`, `tabindex="0"`, and Enter/Space keyboard event listeners to file dropzones in `RootCertImportModal.vue`.
- **Diagnostics, CLI & Shell Completion Enhancements**:
  - Added `TotalSizeBytes` metric to `ITelemetrySpooler` and implemented live byte calculation across pending spool files in `LocalTelemetrySpooler.cs`.
  - Exposed `spooler.totalSizeBytes` in the edge daemon `/api/status` diagnostics endpoint in `Program.cs`.
  - Extended developer orchestrator `run_dev.sh` with `./run_dev.sh package [agent|backend|frontend|all]` delegating directly to `scripts/package.sh`.
  - Updated Bash and Zsh shell completion scripts (`tools/completions/heimdall_completion.bash` and `tools/completions/heimdall_completion.zsh`) to support the `package` command and its targets.

### Fixed
- **Compiler & Linter Warnings Elimination**:
  - Resolved `CS8601` possible null assignment warning in `PredictiveMaintenanceService.cs` (`Description = s.DisplayName ?? s.Name ?? "Stock Component"`), bringing the backend solution to 0 warnings.
  - Guarded `onMounted` with `getCurrentInstance()` in `useShortcuts.ts` to prevent Vue lifecycle warnings when composables are imported in headless or unit-test environments.
- **Search Pop-up Premature Disappearance & Blur Race Conditions**:
  - Fixed an issue where the global omni-search popup dialog prematurely closed and triggered route changes after typing only 1 or 2 characters:
    - Root cause: `OmniSearchBar.vue` emitted debounced `@search` events on keystrokes, which `GlobalOmniSearchModal.vue` handled by immediately calling `closeModal()` and navigating to `/dashboard/inventory`.
    - Fix: Decoupled intermediate debounced search query changes from explicit submission events (`@submit`), updating `GlobalOmniSearchModal.vue` to only close and navigate on user submit or item selection.
  - Fixed search suggestion dropdown suddenly disappearing during interactive clicks or clicks on dropdown elements:
    - Added `isInteractingWithDropdown` tracking, `e.composedPath()` inspection, and `@pointer-down-outside` event filtering with `data-omni-dropdown="true"`.
- **Frontend Syntax & Production Build Crashes**:
  - Extracted and implemented strict interface-implementation models across all backend, agent, and infrastructure layers:
    - `IAdsSimulationServer` and `IAdsMemoryReporter` for Beckhoff TwinCAT ADS runtime.
    - `IMinimalOpcServer` and `IMinimalOpcClient` for binary OPC UA TCP transport.
    - `IMqttAgentClient` and `ITelemetryTriggerEngine` for industrial telemetry reporting.
    - `ISecureIndustrialFileScanner` with configurable `FileSystemScannerOptions`.
    - `ITelemetryIngestionService` and `TelemetryIngestionService` supporting both gRPC and embedded MQTT telemetry pipelines.
    - `IOpcUaGatewayService`, `IPredictiveMaintenanceService`, `IReportExportService`, and `ICopiaIntegrationService`.
    - `IMachineGroupRepository` / `MachineGroupRepository` and `ITechnicianRepository` / `TechnicianRepository`.
  - Introduced strongly-typed domain enums in `App.Contracts.Enums`: `AgentCommandType`, `PlcMemoryAccessMode`, `TelemetryIngestionChannel`, `MachineGroupCategory`, `TechnicianRoleType`, and `DiagnosticSeverityLevel`.
  - Implemented runtime feature flags and dev/debug gating across backend API endpoints and frontend composables (`featureFlags.ts`, `useFeatureFlags.ts`).
  - Added dedicated unit tests: `AgentRefactoringAndFeatureFlagsTests.cs`, `BackendFeatureFlagsAndEndpointGuardsTests.cs`, `InventoryFilterAndDomainEndpointsTests.cs`, `MqttCommsTests.cs`, `FeatureFlagsAndDevGating.test.ts`, and `ComposablesReviewAndDevGating.test.ts`.
- **Development Orchestrator & Process Lifecycle Modernization (`run_dev.sh` & `dev_layout.kdl`)**:
  - Implemented `setsid` daemon detachment for all background services (Backend, Frontend, Agent, Simulator) ensuring persistence across subshell terminations.
  - Added `kill_pid_tree()` recursive child process termination and `free_port()` with `fuser -k` guaranteeing clean socket release on ports 5099, 5001, 3000, 5055, and 5998.
  - Resolved Zellij dual-execution port conflict: `start_dev --zellij` halts background daemons and allocates ports exclusively to interactive Zellij multiplexer panes.
  - Updated `dev_layout.kdl` to dynamically detect active Windows Edge Agent containers and stream container logs instead of colliding on port 5998.

### Fixed
- **Frontend Syntax & Production Build Crashes**:
  - Fixed missing `<script setup lang="ts">` tag in `GlobalOmniSearchModal.vue` causing Rolldown/Vite compilation failures (`RolldownError: Invalid end tag`).
  - Fixed multiline string literal with raw newline in `OuCertificateRuleModal.vue` causing `SyntaxError: Unterminated string constant`.
  - Updated `nuxt.config.ts` `server.allowedHosts: true` to resolve 403 Forbidden errors when accessing dev servers via LAN IP or Docker container bridges.
  - Modernized Vite server HMR configuration to eliminate `server.hmr.protocol/clientPort` deprecation warnings in Vite 8.
  - Formatted `ensureAdminUser.ts` database connection errors into a clean, single-line deferred initialization warning when PostgreSQL is offline at boot.
- **Run Script Subshell PID Capture & Zombie Processes**:
  - Replaced subshell launches `(cd ... && nohup ...)` with direct `--cwd` and `--project` flags, preventing orphaned grandchild processes from holding port 3000 across runs.
  - Fixed `pkill` patterns in `stop_services` and `clean_environment` to properly match `@nuxt/cli`, `bun run dev`, `node.*nuxt`, and `dotnet exec.*App.Backend.Api`.

### Tests
- **Backend .NET Test Suite**: Expanded to **208 passing tests** (up from 162/165) with xUnit, in-memory SQLite, and WebApplicationFactory integration tests.
- **Frontend Vitest Test Suite**: Expanded to **298 passing unit tests across 39 test files** (up from 275/37 suites).
- **Python Fleet Suite**: 9/9 unit tests passing (`test_mock_cmi_runner.py`, `test_simulated_pc_integration.py`).
- **Unified Pipeline**: Full `./run_dev.sh test all` verification passes cleanly with exit code 0.
- **Production Build**: Verified `bun run build` completes cleanly with Nitro production preset.

### Added (Previous)
- **Real OPC UA Server in Agent Daemon (`MinimalOpcServer.cs`)**:
  - New lightweight OPC UA TCP server listening on port 4840 with full binary HEL/ACK handshake per OPC UA transport spec.
  - Tracks `ConnectionsHandled` counter; exposes `IsListening` / `ServerPort` properties.
  - Wired into `Worker.cs` lifecycle (Start/Stop/Dispose) and DI singleton registration in `Program.cs`.
  - `/api/status` endpoint now reports `opc.serverIsListening`, `opc.serverPort`, `opc.serverConnectionsHandled`.
- **Real CPU/RAM Telemetry — No Synthetic Fallbacks (`SystemInfoService.cs`)**:
  - Added `LiveTelemetryData` class: `CpuLoad` (string with `%`), `CpuUsagePercent` (double), `RamUsage` (string with `%`), `RamUsagePercent` (double), `Status`, `Timestamp`.
  - `GetRealCpuUsage()`: Windows measures via `GetSystemTimes` delta between two 250 ms samples; Linux reads `/proc/stat` delta.
  - `GetRealRamUsage()`: Windows uses `GlobalMemoryStatusEx`; Linux reads `/proc/meminfo`.
  - `GetLiveTelemetry()` assembles `LiveTelemetryData` from real OS metrics and exposes them in the inventory report.
  - `GetSoftwareConfig()` now populates `IPAddress` from active network interfaces (first non-loopback IPv4).
  - `EnsureIndustrialSoftwareRegistryKeys()`: self-seeds Windows Uninstall registry on first scan with Beckhoff TwinCAT 3.1, TwinCAT ADS Router, OPC UA Server Runtime, .NET Runtime 10, VC++ Redistributable 2015-2022, and Heimdall Industrial Edge Agent — making the machine visible as a properly provisioned OT workstation.
- **`LiveTelemetryComponentContributor` (`ComponentContributors.cs`)**:
  - Produces a `"Live Telemetry"` inventory component carrying real `CpuLoad`, `CpuUsagePercent`, `RamUsage`, `RamUsagePercent`, `Status`, and `Timestamp` fields.
  - Backend `SystemInfoCollectorService` recognises component name `"Live Telemetry"` and maps values into `clientPc.ResourceAverages`.
- **Windows OEM Registry Seeding (`setup.ps1`)**:
  - 6 OT packages (TwinCAT 3.1, ADS Router, OPC UA Server Runtime, .NET 10, VC++, Heimdall Agent) seeded into `HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall` on first VM boot.

### Changed
- **`useControllers.ts`: removed all `Math.random()` synthetic telemetry** — `cpuUsagePercent` / `ramUsagePercent` now map directly from real `resourceAverages` only; `ipAddress` resolved from `systemMetadata.IPAddress`; no more DOCKERW hardcoded IP/OS defaults.
- **`useAuthSession.ts`: leaner pattern-matching role logic** — replaced hardcoded role enumerations with pattern-matching; `admin` and `it_admin` roles now granted `createUserRole` permission.
- **`SystemInfoReporter.cs`: fixed contributor merge** — always initialises all 6 base contributors (`Hardware`, `Software`, `PhysicalDrives`, `Drivers`, `Events`, `LiveTelemetry`) before merging DI-injected contributors; exposed `public Contributors` property for test introspection.
- **`MinimalOpcClient.cs`: added 1 500 ms timeout** on `stream.ReadAsync` in `TryConnectAsync` — prevents indefinite hang when OPC server is unresponsive.
- **`SystemInfoCollectorService.cs`: `IndustrialOT` component merging** — parses `IndustrialOT` inventory component and merges `AdsState`, `AdsAmsNetId`, `OpcEndpoint`, `OpcConnected` into `systemMetadata` JSON.

### Tests
- **+3 backend .NET tests** (total: 165):
  - `MinimalOpcServer_HelHandshake_ReturnsAckPacket` — HEL → ACK handshake on port 49994.
  - `LiveTelemetryComponentContributor_ProducesTelemetryComponentWithMetrics` — verifies component creation with real values.
  - `SystemInfoReporter_MergesAllBaseContributorsAndInjectedContributors` — verifies contributor merge with `NullLogger`.
- All **275 frontend Vitest tests** continue to pass.

### Added
- **Interactive Development Workspace TUI (`tools/tui.py` & `run_dev.sh`)**:
  - Live, reactive full-screen terminal user interface dashboard launched by default on `./run_dev.sh` (staying alive in foreground).
  - Real-time service topology matrix (Postgres, Redis, Backend REST, gRPC stream, Nuxt frontend, Linux agent, Fleet simulator, Windows container, TwinCAT ADS, OPC UA).
  - Split live log streamer with per-service buffers, colorized logging, auto-scrolling, and fullscreen log toggle (`[l]`).
  - Interactive hotkeys for service start/stop (`[s]`), service restart with hot-reload (`[r]`), restart all (`[R]`), toggle Windows agent (`[w]`), verification test execution (`[t]`), and safe detachment to background daemons (`[b]`).
  - Safe exit prompt (`[q]`) offering options to cleanly shut down all services or detach to background daemons.
- **Enhanced Development CLI & Windows Agent Orchestration (`run_dev.sh` & `tools/dev_manager.py`)**:
  - Full Windows 10 LTSC KVM Docker container orchestration directly in `run_dev.sh` (`./run_dev.sh windows start|stop|restart|status|logs|build|launch|test`).
  - Option to include Windows agent during startup via `./run_dev.sh start --windows` (`-w`).
  - Added port bindings `48898:48898` (TwinCAT ADS) and `4840:4840` (OPC UA) to `docker-compose.yml`.
  - Machine-readable `--json` output flag in `dev_manager.py` for automated health telemetry.
- **Deep Tab Completion System (`tools/completions/`)**:
  - Comprehensive completions for Bash and Zsh covering all commands, subcommands, service names, and flags.
  - Safe fallback for bare Bash environments lacking `_init_completion`.
  - One-shot installation via `./run_dev.sh install-completions` (or `./run_dev.sh completion install`).
- **Beckhoff TwinCAT ADS Simulation Server & Industrial Protocol Engine (`App.Agent.Daemon`)**:
  - In-memory Beckhoff TwinCAT ADS server (`AdsSimulationServer.cs`) listening on port 48898 with AMS Net ID `5.80.201.44.1.1:851`.
  - Implemented binary ADS frame decoding and response synthesis for commands `0x0001` (DeviceInfo), `0x0002` (Read), `0x0003` (Write), `0x0004` (ReadState), `0x0005` (WriteControl), and `0x0009` (ReadWrite).
  - Simulated live PLC variables (`MAIN.CycleCounter`, `MAIN.TemperatureDegC`, `MAIN.PressureBar`, `MAIN.PartsProduced`, and `MAIN.MachineRunning`) and TwinCAT 3 run/stop transitions.
  - Exposed TwinCAT ADS port `48898` in Windows Docker container (`infra/windows/Dockerfile`) and configured automated firewall and TwinCAT/EtherCAT registry provisioning in `setup.ps1`.
- **Zero-Dependency Binary OPC UA Client (`MinimalOpcClient.cs`)**:
  - Native binary OPC UA client communicating over `opc.tcp://127.0.0.1:4840` without external runtime dependencies.
  - Full binary HEL/ACK protocol negotiation, monitored node catalog (`ns=2;s=Line1.Speed`, `ns=2;s=Line1.Vibration`, `ns=2;s=Line1.Status`), and automated fallback simulation.
  - Port `4840` exposed in `infra/windows/Dockerfile` and configured in edge firewall rules.
- **Edge Reporting Trigger Engine & Bandwidth Optimization (`TelemetryTriggerEngine.cs`)**:
  - Configurable multi-condition trigger evaluation engine supporting `HeartbeatTrigger`, `ThresholdTrigger` (OS drive space, PLC temp limits), `StateChangeTrigger` (TwinCAT RUN/STOP changes), and `OnDemandTrigger`.
  - Selective telemetry slice filtering (`IncludeHardware`, `IncludeSoftware`, `IncludeDisk`, `IncludePlcTelemetry`, `IncludeEvents`), omitting static hardware/software inventories during high-frequency PLC updates to drastically reduce edge-to-cloud payload volume.
  - Contributor integration via `IndustrialOtComponentContributor.cs` seamlessly feeding hardware and live PLC slices into station inventory graphs.
- **Interactive Windows Edge Tray Runner & Modernized Agent Web View**:
  - PowerShell system tray runner (`HeimdallTrayRunner.ps1`) in `infra/windows/tray/` and OEM provisioning, supporting status checks, log viewing, daemon control, and quick web-view launch.
  - Overhauled Agent Web-View dashboard (`http://localhost:5998`) featuring an industrial dark theme, real-time status polling, live ADS RUN/STOP toggles, and manual telemetry dispatch triggers.
- **Dedicated Delegations & Machine Groups Management Hubs (`frontend/web`)**:
  - Standalone `/dashboard/delegations` page (`DelegationsManager.vue`) providing technician priority rules, absence coverage schedules, and escalation tiers.
  - Standalone `/dashboard/machine-groups` page (`MachineGroupManager.vue`) providing machine classification, production line assignments, and plant location grouping.
  - Modal wrappers `MachineGroupManagerModal.vue` and `PreferredTechniciansModal.vue` refactored to wrap managers cleanly with full backward compatibility.
- **4-Tier Grouped Navigation Sidebar (`menus.ts`)**:
  - Reorganized global sidebar into 4 logical enterprise domains: **Management** (Overview, Tickets, Delegations, Machines, Groups, Inventory, Clients, Map), **Data** (Analytics, Telemetry Hub, Live Stream, Templates, Dynamic Rules), **Maintenance** (System Status, Spooler Diagnostics, Audit Logs), and **Settings** (Access Control, Organizations, Security Groups, Governance, Help & Guide).
- **User-Defined Telemetry Metrics Registry & Cache Store**:
  - Custom telemetry metrics registry (`telemetryMetrics.ts`, `useTelemetryMetrics.ts`) with custom unit formulas, warning/critical thresholds, and cached datapoint retrieval via `/api/telemetry/metrics` and `telemetryCacheStore.ts`.
- **Automated Incident Alert Rules Engine**:
  - Configurable alert rule management (`AlertRulesManager.vue`, `useAlertRules.ts`) with condition evaluation, threshold triggers, and automatic maintenance ticket creation.
- **Zero-Dependency RFB/VNC Remote Desktop Canvas (`useRfbClient.ts`)**:
  - Web-native RFB protocol client rendering remote VNC frames directly onto HTML5 `<canvas>` elements with interactive keyboard and mouse control, integrated into `RemoteQuickViewModal.vue`.
- **3-State Column Sorting in Table Headers (`TableHead.vue`)**:
  - Added 3-state sorting cycle (Ascending -> Descending -> Restored default) for incident ticket lists and machine catalogs.
- **Cryptographically Signed Agent Plugins & Sandboxing (`App.Agent.Daemon` & `App.Backend.Api`)**:
  - Master RSA-2048 signing authority in `PluginService.cs` (`RSA-SHA256` with `Pkcs1` padding) and manifest verification in `PluginManager.cs`.
  - Fail-secure verification rejecting unsigned plugins in Production (`ErrorCode.PluginSignatureInvalid`) and sandboxing in Development (`sandboxes/{pluginId}`).
  - Sensitive environment variable scrubbing (`HEIMDALL_AGENT_KEY`, `HEIMDALL_MASTER_PRIVATE_KEY`, `HEIMDALL_ENCRYPTION_KEY`) and directory containment checking (`PathSanitizer.IsWithinRoot`).
- **Secured Edge Extension REST API & Component Hierarchy Integration**:
  - Minimal API endpoints in `ExtensionApiEndpoints.cs` (`/api/v1/agent/status`, `/api/v1/extensions/components`, `/api/v1/extensions/telemetry`, `/api/v1/extensions/events`, `/api/v1/agent/sync`) guarded by `ExtensionAuthFilter`.
  - Sensor attachment into the station inventory graph (`BaseInventoryItem.ParentId`) via `ExtensionComponentContributor.cs` and `SystemInfoCollectorService.cs`.
  - Station Component Tree modal (`StationComponentTreeModal.vue`) displaying trust badges (`[Signed]`, `[Dev Sandbox]`), technology pills, and JSON payload inspection.
- **Production-Grade Industrial Diagnostic Snapshot Engine**:
  - Full end-to-end `DiagnosticSnapshot` database entity with SHA-256 integrity hash verification (`PayloadHashSha256`), byte-precise measurement, and complete JSON diagnostic payload storage.
  - Audit logging and agent event recording for TISAX ISA 5.1 and NIS2 compliance.
  - Edge dispatch using `QueuedAgentCommand` with command name `TRIGGER_DIAGNOSTIC_SNAPSHOT`.
  - Frontend snapshot interface at `/dashboard/telemetry` with real async execution, SHA-256 hash badge, payload inspection modal, direct JSON file download, and historical snapshot drawer.
- **Statistical Process Control (SPC) KPI Goals & Grafana Mass Telemetry Workspace**:
  - Configurable SPC limits in `KpiGraphBuilder.vue` (Target Mean, Upper Control Limit UCL, Lower Control Limit LCL).
  - Radial compliance gauges, bullet charts, and trend overlays with automatic status evaluation (`Within Limits`, `UCL Exceeded`, `Below LCL`).
  - Dedicated Grafana mass telemetry embed at `/dashboard/analytics` (`GrafanaMassTelemetryEmbed.vue`) with kiosk mode, quick-copy Prometheus scrape (`/api/v1/ReportExport/grafana/metrics`), and OData stream endpoints.
- **Application Right-Click Context Menu (`GlobalContextMenu.vue` & `useGlobalContextMenu.ts`)**:
  - Application-wide context menu mounted at root with boundary-safe viewport clamping.
  - Deep domain navigation: "Go to Machine", "Go to Node / Controller", "Go to Owner Team / Person", "Go to Ticket / Report Incident", "Live Telemetry", "Inspect Component Tree".
  - Native browser context menu pass-through item and `Shift + Right-Click` bypass.
  - Integrated across CAD Map (`InteractiveMapCanvas.vue`), Controller Grid (`ControllerGrid.vue`), and Machinery Catalog (`machines.vue`).
- **Interactive Hero Metrics Filtering & Intuitive Header Resets**:
  - Hero cards on `/dashboard/tickets` (`TicketMetricsOverview.vue`) with accessible button semantics, click-to-filter, toggle-off, active colored rings, and dynamic filter chip bar.
  - Consistent page header click actions across dashboard pages (`tickets.vue`, `machines.vue`, `clients.vue`, `analytics.vue`, `map.vue`, `telemetry/stream.vue`) to reset filters/queries and refresh live state.
  - Summary badges on `machines.vue` and backlog age distribution cards on `FleetAnalyticsSummary.vue` made interactive.
- **Milestone 14 Roadmap Definition (`TODO.MD`)**:
  - Defined `SIM-GATE-001` through `SIM-GATE-003` for environment variable gating (`ENABLE_SIMULATION`, `NUXT_PUBLIC_ENABLE_SIMULATION`) across frontend buttons and backend/Nitro mock endpoints.
  - Established `PERF-001` through `PERF-004` performance and stability investigations with explicit timebox budgets (8h–16h), stability soak test durations (4h–24h), and latency SLA targets.
- **Predictive Maintenance & Fleet Analytics Engine (`backend/App.Backend.Api/Services/PredictiveMaintenanceService.cs`)**:
  - Statistical Z-score anomaly detector calculating rolling mean and standard deviation over sliding windows ($|z| > 2.5\sigma$ warning, $|z| > 3.0\sigma$ critical).
  - MTBF (Mean Time Between Failures) and MTTR (Mean Time to Repair) reliability modeling.
  - Remaining Useful Life (RUL) 0–100% health score index dynamic degradation calculations.
  - `AnalyticsController.cs` REST API with endpoints `/api/v1/Analytics/fleet-summary`, `/trends`, `/kpis`, and `/powerbi/config`.
  - Nuxt 4 Analytics Hub at `/dashboard/analytics` with 4 interactive tabs: `FleetAnalyticsSummary.vue`, `TelemetryTrendVisualizer.vue`, `KpiGraphBuilder.vue` (with local storage pinning), and `PowerBiTileEmbed.vue` (with simulated fallback and one-click Grafana/PowerQuery endpoints).
- **Live Telemetry & Enterprise Export Pipelines (`backend/App.Backend.Api/Services/`)**:
  - Live OPC UA node manager in `OpcUaGatewayService.cs` with dynamic tag subscription and node writing.
  - Copia Automation Git webhook integration in `CopiaIntegrationService.cs` with HMAC-SHA256 signature validation.
  - ClosedXML streaming mass `.xlsx` report generator in `ReportExportService.cs` and `ReportExportController.cs`.
  - Live SignalR gauge visualizer in `/dashboard/telemetry/index.vue`.
- **RBAC UI Permissions Hardening & Tooltip System**:
  - Created `<RbacButton>` and `<RbacTooltip>` with Radix-Vue pointer-events wrapper to prevent click-through while displaying informative hover tooltips when permissions are lacking.
  - Hardened navigation links in `AppSidebar.vue` and `SidebarNavLink.vue` (`hideIfUnauthorized` / `disableIfUnauthorized`).
  - Enforced RBAC across Controllers (`EXEC_COMMAND`, `RESTART_AGENT`), Machines (`UPDATE_MACHINE`), Governance settings (`SYSTEM_ADMIN`), Users & Security Groups, and Telemetry Configuration.
- **Remote Quick View & Industrial Palette Overhaul (`frontend/web/`)**:
  - `RemoteQuickViewModal.vue` providing embedded HTML5 VNC viewport and DameWare (`dwmrc://`) deep-link protocol launch.
  - Overhauled color palette in `tailwind.css` replacing neon accents with muted industrial tones (grey-greens, warm taupes, desaturated slates).
- **Code-to-Sequence-Diagram Generator CLI (`tools/generate_sequence_diagrams.py`)**: Automated Python CLI tool parsing C# controllers, services, gRPC contracts, and SignalR hubs to generate and validate Mermaid sequence diagrams with `--check` and `--update-docs` flags.
- **Master Sequence Diagram Gallery (`docs/architecture/SEQUENCE_DIAGRAMS.md`)**: Comprehensive visual reference gallery documenting 6 end-to-end flows: telemetry ingestion, incident ticketing lifecycle, Active Directory OU discovery, PKI mTLS enrollment, station component graph traversal, and agent command execution loops.
- **Canonical Plant Dataset Alignment**: Refactored `ticketsStore.ts` (extracted `initialTickets.ts`), `machineGroupsStore.ts`, `technicianRulesStore.ts`, `devTicketGenerator.ts`, and `organizations.get.ts` to dynamically source entities from `fixtures/enterprise_plant_dataset.json` with robust backwards-compatible fallbacks.
- **Telemetry Policy Engine Drag-and-Drop**: Visual rule priority reordering for Organizational Unit (OU) and Tag recipe assignments in `/dashboard/telemetry/configure` with `GripVertical` drag handles, real-time 1-based (`#1`, `#2`, ...) priority re-indexing, drop indicators, and automatic policy persistence.
- **Point-of-Click Drag Anchoring (`reorderList.ts`)**: `setDragImageAtClickPoint` utility with global `pointerdown` tracking to overcome Linux Chromium's `clientX = 0` dragstart bug, using offscreen DOM clone rendering to force Blink engines to honor exact click offsets. Applied across telemetry rule cards and Kanban incident ticket cards.
- **FMFD ("Find My Field Data") Search & Shortcuts**:
  - Rebranded OmniSearch to FMFD (Find My Field Data / internal Find My Fucking Data).
  - Exported `useFmfd` composable alias alongside `useOmniSearch`.
  - Added keyboard triggers: `Ctrl+Space` for IntelliSense tag suggestions, `/` global search focus, `Ctrl+P` modal quick open, `ArrowDown` to reopen recommendations, and `Tab` tag autocompletion.
- **CAD Map Auto-Scroll & Spatial Anchor Selection**: Clicking any entity on the interactive factory floor plan (`/dashboard/map`) automatically and smoothly scrolls the Spatial Anchors sidebar to center and highlight the matching controlling Client PC card.
- **Admin User Auto-Provisioning**: Nuxt server lifecycle plugin (`ensureAdminUser.ts`) and dev endpoint (`/api/dev/seed-admin`) automatically initializing default credentials (`admin@heimdall.dev` / `admin:AdminPassword123!`) on startup.
- **Windows Edge Agent Launch Utility**: Added `tools/launch_agent_win.py` helper script for launching the Windows edge agent daemon with environment configuration.
- **Frontend Unit Test Suite Expansion**: Added unit test suites `RuleReorderingAndDragDrop.test.ts`, `AllPagesAndRouting.test.ts`, and `SearchLookupBehavior.test.ts`, bringing total coverage to 30 test files and 223 passing unit tests.
- Multi-tenancy global query filters (`HasQueryFilter`) in `AppDbContext` for `ClientPc`, `BaseInventoryItem`, `MaintenanceTicket`, `AgentEvent`, and `AuditLog`.
- `AuditLog` entity for immutable tracking of user actions, role assignments, and configuration changes (TISAX ISA 5.1 / NIS2 compliance).
- `MalformedTelemetryRecord` dead-letter quarantine table storing unparseable or rejected telemetry events (Guideline 36).
- `LocalTelemetrySpooler` in `App.Agent.Daemon` providing offline telemetry buffering with FIFO quota eviction (Guidelines 21, 22, 23).
- Continuous Integration workflow `.github/workflows/ci.yml` running backend (.NET 9) and frontend (Nuxt/Bun) test suites.
- `.editorconfig` enforcing standard formatting rules across C# and TypeScript/Vue codebases.
- EF Core migration `SystemGovernanceAndPki` for governance, PKI, and audit entities.
- Dual-Licensing model: GNU Affero General Public License v3.0 (AGPL-3.0) for open source with Commercial Enterprise Licensing for proprietary enterprise deployments.
- Unit tests for multi-tenant query filters, fail-secure signature verification, and offline telemetry spooler.

### Changed
- **Dashboard File Naming & Route Consolidation**:
  - Purged redundant `index.vue` files across `pages/dashboard/` into descriptive Computer Science names (`overview.vue`, `analytics.vue`, `clients.vue`, `stream.vue`, `system-settings.vue`) while preserving 100% URL route parity via Nuxt file routes and aliases.
  - Decoupled `SystemInfoService` into modular contributors (`IComponentContributor`, `ExtensionComponentContributor`).
- **UI/UX Design System Unification**: Standardized color palette, header typography, card styling, and status badge color conventions across all dashboard pages (`system-settings.vue`, `security-groups.vue`, `tickets.vue`, `users.vue`, `machines.vue`, `inventory.vue`, `organizations.vue`, `help.vue`, `telemetry/configure.vue`, `telemetry/templates.vue`, etc.).
- **Incident Kanban Drag Mechanics**: Upgraded `TicketKanbanBoard.vue` drag-and-drop handling using `setDragImageAtClickPoint` to preserve exact cursor anchor positions during status transitions.
- **Repository SQL Tracking & Gitignore**: Configured `.gitignore` to ignore generated `*.sql` database dumps while strictly preserving EF Core and Drizzle schema migrations. Untracked `seed_data/incremental_seed.sql` from git history while preserving local disk copy.
- Switched backend runtime (`Program.cs`, `appsettings.json`) and frontend BFF (`server/utils/db.ts`) connection defaults from `ef_admin` to least-privilege DML accounts (`dotnet_backend`, `nuxt_frontend`).
- Hardened agent command signature verification to fail-secure mode when `ServerPublicKey` is absent, unless `AllowUnsignedCommands` is explicitly enabled.
- Reconciled table names and column definitions between Python seed pipeline (`seed_pipeline.py`) and EF Core entities (`client_certificates`, `schema_version_manifest`).
- Added Redis authentication (`requirepass`) and restricted PostgreSQL query logging (`log_statement=ddl`) in `infra/database/docker-compose.yml`.
- Configured max database connections to 300 in PostgreSQL container to accommodate Npgsql's connection pool size of 250.
- Deduplicated `MaintenanceTicket` entity configuration in `AppDbContext.cs`.
- Added missing B-tree indexes on `maintenance_tickets(status, priority, created_at, assigned_to, organization_id)` and `agent_events(client_pc_id, timestamp)`.

### Removed
- **Mock Diagnostic Snapshot**: Removed mock `setTimeout` simulation in `/dashboard/telemetry`.
- **Redundant Admin Redirect**: Deleted 14-line `pages/dashboard/admin/index.vue` redirect in favor of alias in `system-settings.vue`.
- **Duplicate Nitro API Route Handlers**: Purged 6 redundant flat-file routes (`machine-groups.get.ts`, `machine-groups.post.ts`, `technicians/absences.get.ts`, `technicians/absences.post.ts`, `technicians/rules.get.ts`, `technicians/rules.post.ts`) in favor of directory-based route standards.
- **Redundant Dataset Fixtures**: Deleted duplicate copy at `frontend/web/fixtures/enterprise_plant_dataset.json` and unified fixture output to root `fixtures/enterprise_plant_dataset.json`.
- **Obsolete Documentation**: Deleted pre-alpha `SCHEDULE.md` and relocated defense slide deck to `docs/presentation.md`.
- **Orphaned Bytecode Caches**: Purged unversioned root and seed `__pycache__` directories.

### Fixed
- **Edge Agent Safe Lifecycle & Double Disposal Prevention (`AdsSimulationServer.cs`, `MinimalOpcClient.cs`, `Worker.cs`)**: Prevented process aborts (`SIGABRT 134`) caused by unhandled `ObjectDisposedException` during ASP.NET Core singleton shutdown. Added thread-safe idempotency guards and defensive disposal handling across Beckhoff TwinCAT ADS and Minimal OPC UA subsystems.
- **Windows Edge Agent Runtime Isolation & Dev Routing (`run_dev.sh`, `tools/tui.py`, `tools/dev_manager.py`)**: Prevented host port collisions on `5998` and `48898`. Routed `./run_dev.sh restart agent` and `stop agent` to the active Windows container when enabled. Deduplicated port 5998 in `dev_manager.py` topology monitor and added real-time `STANDBY` state visualization in `tools/tui.py` for host Linux agent fallback.
- **Edge Fleet Simulator Unbuffered Logging & Direct PID Lifecycle (`fleet_simulator.py`, `run_dev.sh`)**: Configured unbuffered output (`python -u`) and rate-limited line logging in `fleet_simulator.py` when redirected to files. Ensured reliable PID tracking and process detaching across service restarts.
- **Backend DI Captive Dependency Resolution**: Fixed startup crash (exit code 134) in `App.Backend.Api` caused by singleton `PluginService` consuming scoped `AppDbContext`. Refactored `PluginService` to inject `IServiceScopeFactory` and manage transient scopes during database transactions while preserving test constructor overloads. Added `DependencyInjectionIntegrityTests` to validate service descriptor graph on every test build.
- **Python Fleet Simulator Test Alignment**: Resolved legacy hostname discrepancies (`CPC-*` -> `IPC-L01-*`) and updated hardware assertions across `test_mock_cmi_runner.py` and `test_simulated_pc_integration.py` (9/9 tests passing).
- **Active Directory OU Organization Tagging**: Connected plant organizations tab to Active Directory OU discovery so tenant cards dynamically render matching OU paths and VLAN tags.

## [0.1.0-alpha] - 2026-09-02

### Added
- Initial project baseline: ASP.NET Core .NET 9 API, Nuxt 4 Web Frontend, Edge Agent Daemon.
- Hybrid Graph-Relational inventory model with Table-per-Type (TPT) inheritance.
- GIN indexed JSONB metadata for dynamic industrial asset telemetry.
- Field-level AES-256-GCM encryption for license keys and sensitive layout assets.
- Initial seed pipeline generating 500 manufacturing stations, 500 IPCs, and associated components.
