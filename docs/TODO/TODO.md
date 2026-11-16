# Open items and decisions (2026-11-12)

Consolidated after the plant-simulation / hardening work on branch `feature/simulated-plant-and-hardening`. Each item names the file or endpoint where the work starts.

## Decisions taken (with sanity check)

| Decision | Implemented as | Sanity check |
|---|---|---|
| User directory is global | Every signed-in user lists and searches all users (`/api/users`, `GET /api/v1/auth/users`, search) | Fine inside one company; e-mail and role become visible to operators too (TISAX data minimisation: acceptable, note it in the ISMS). |
| Organisations are managed by Heimdall admins, the plant director, middle managers and up, and anyone granted the right | `OrganizationManagement` policy: `system_admin`, `heimdall_admin`, `admin`, `plant_director` manage all; `engineering_admin`, `plant_engineering_manager`, `senior_engineering_manager`, `group_leader`, `manager` and holders of `organizations.manage` manage the organisations they belong to | Consistent in backend, BFF and Better-Auth. |
| Lua runs under a user identity, with access requests to managers / administrators (2026-11-16) | Scripts run as their last editor (`lua_scripts.run_as_user_id`), schedules as the schedule's last editor; `LuaRunAccessResolver` resolves the user, role, policies (Program.cs) and memberships when the run starts; `DbPlantDataProvider` checks every write against them and the script's grants (`lua_access_requests`, approved by a manager of the script's organisation or a platform administrator, never the requester, never beyond the approver's own rights, bound to the source hash, optional expiry, revocable, audited) | Grants cover the script's own scope only. A manual run still needs the caller's `RemoteExecution` and uses the caller's tenant scope, with the run-as user's rights on top. Trigger runs cache the resolved identity for 15 s. |
| Time zones are per organisation, UTC by default (2026-11-16) | `organization_settings.time_zone` (IANA, validated; backend-owned table because `auth.organization` belongs to Better-Auth's migrations), `GET/PUT /api/v1/organization/{id}/settings`, BFF `PATCH /api/organizations/{id}`. Default for Lua schedules without a zone, the escalation overview timeline and the dashboard ticket trend; those responses name the zone | A schedule keeps the zone it was saved with: changing the organisation's zone does not move existing schedules. Shift patterns and SLA clocks are durations, not calendar days, and are unaffected. The UI still labels trend days as UTC and has no zone picker. |
| Plant directors have master read/write access but no system administration (2026-11-16) | `PlantWideAccess` policy (`system_admin`, `heimdall_admin`, `admin`, `plant_director`): not tenant-scoped, writes every organisation's machine groups, alert rules, templates, tickets, escalation matrix; `plant_director` added to every plant-data policy (`EndpointConfigManagement`, `EngineeringAdministration`, `RemoteExecution`, `FunctionalSettingsManagement`, `DelegationManagement`, `SkillsManagement`, `ComponentManagement`). `SystemAdministration` is `system_admin`, `heimdall_admin`, `admin` only; plugins moved to `PluginManagement` (without the plant director) | Backend (`PlantDirectorAccessTests`), BFF and Better-Auth (`PlantDirectorAccess.test.ts`) agree. The plant director grants no role and administers no user. Open: it holds `RemoteExecution` (needed to run Lua scripts; also remote file checks and remote desktop) - confirm. The UI still reads the older catalogue `app/utils/roles.ts` (make it a re-export of `shared/roles.ts`). |
| KPI Builder removed, Lua is the KPI tool | Builder deleted; "New KPI" wizard with five templates, API reference, station test runs | OK. Test runs are dry runs (writes recorded, not applied). |
| Stale threshold below 60 s | Per station: stale after 3 missed samples (`clamp(3 x interval, 3 s, 5 min)`), freshness by arrival including unchanged blocks; OFFLINE on the agent's MQTT last will | 4 s sampling gives ~12 s with no extra traffic. A 5 s threshold needs sampling every <= 1.7 s (~2.4x MQTT and SignalR traffic). Freshness uses the MQTT receive time (since 2026-11-12), so an ingestion backlog no longer makes old data look fresh. |
| Global search lists stations first | Stations, controllers, tickets, people, inventory; page-scoped searches keep their own entity first | OK. |
| Logs bounded by size and age, spooled to disk, verbosity configurable | File logger with rotation and a bounded spool; dev logs off the RAM-backed `/tmp` | See the logging section of `docs/guide/DEV_GUIDE.md`. |
| Inventory page on backend data | Thin BFF mapping onto `/api/v1/inventory/*` | OK; backend gaps listed below. |
| Plugins: user certificate for installing, double signature with machine certificates | User signs the package hash; the server countersigns with its computer certificate; agents verify both chains | Verification does not require a code-signing EKU, so ordinary AD user certificates work (Heimdall-issued user certificates carry codeSigning). Decide whether to require the EKU. Plugins use `PluginManagement` (the `EndpointConfigManagement` roles without the plant director), which includes engineers. |
| Machine groups: scope writes, allow reads | `MachineGroup.OrganizationId`; writes by platform admins and the plant director, members of the owning organisation, and `EngineeringAdministration` for platform-managed groups | OK. Lua scripts run as their last editor and follow the same rule for that user (scripts without a run-as user: platform-managed groups only). |
| Ingestion capacity | Parallel per device (`MqttIngestionDispatcher`): each controller in order, up to `Mqtt:IngestionParallelism` controllers at once, newest pending PLC block per symbol, bounded queues | Re-measure under the enterprise simulator with `GET /api/v1/admin/mqtt-ingestion`. Several backend instances still share the station snapshot last-writer-wins. |
| Kiosk: no auth in dev/demo, computer certificates in production | Dev bypass only with `HEIMDALL_ENABLE_DEV=true`, never under `NODE_ENV=production`; production via proxy-verified client certificate mapped to the controller's stations | Done: `POST /api/v1/pki/workstation-identity` and the kiosk ticket / station endpoints require the BFF service key (`HEIMDALL_BFF_SERVICE_KEY`, 503 when unset outside Development / Test). `docker-compose.prod.yml` passes the key to both services when it is set. |
| Certificates from AD or Heimdall; Heimdall root self-signed or AD/CA-derived | One trust store (`trusted_ca_certificates`), subordinate CA via CSR, SAN conventions for users and computers | AD-issued revocation defaults to `NoCheck` (warning); use `Online` in production when CRLs are reachable. |

## Open items

### Telemetry and ingestion
- [x] MQTT messages were processed one at a time. Now queued per device and processed in parallel (`Services/Mqtt/MqttIngestionDispatcher.cs`), pending PLC blocks coalesced per symbol, queues bounded; counters at `GET /api/v1/admin/mqtt-ingestion`.
- [x] Freshness is recorded at MQTT receive time (`ProcessPlcMemoryAsync(..., receivedAt)`).
- [x] (shared through Redis every 5 s) The station arrival map is per backend instance (`StationFreshness.cs`); other instances fall back to the snapshot and the 60 s rule.
- [x] (`SubscribeStations` / `Unsubscribe`; single-station views subscribe; fleet views keep the organisation feed by design) SignalR sends every station event to every dashboard of the organisation (~23 KiB/s, ~60 messages/s per dashboard for 100 stations). The browser now applies them per station and at most every 250 ms (`useStationTelemetry.ts`), but the bandwidth remains: subscribe per page or throttle per client.

### Edge agent and Windows
- [x] Firewall: the developer allowed the Docker range to reach the host backend (2026-11-13); the Windows VM agent's lifecycle and crash reports now reach the backend over MQTT / HTTP.
- [x] Windows-only paths exercised on the Windows 10 LTSC VM as a real service (2026-11-13): service stop, OS shutdown and restart with event-log evidence and the volatile-registry boot id, kill, supervised restart through SCM recovery, power loss (QEMU reset), tray, terminal overlay, UWF exclusions; bugs found there fixed (WINDOWS_AGENT_TESTING §9). Not covered: MSI build (no WiX), a UWF filter actually enabled, a real (licensed) Windows host.
- [x] `RecordStopIntent` is used by the supervisor's memory-overrun restart; `AgentLifecycleChanged` SignalR event added. Lifecycle timeline UI and simulator lifecycle reports added.
- [x] Spool encryption (`SpoolEncryptionMode`) is not implemented; spool files are plaintext.
- [x] `ControllerRepository.UpsertByMacAddressAsync` and PLC ingestion only move `LastOnline` forward.
- [x] `DiagnosticSnapshotController` persists crash telemetry (`agent_crash_reports`, `GET /api/v1/DiagnosticSnapshot/crash-reports`).
- [x] Deployment: UWF exclusions for the agent's config, state, spool and DPAPI keys (`Set-HeimdallUwfExclusions.ps1`, untested on a UWF device).
- [x] The VM image ships `infra/windows/tray/` (tray runner + `Start-HeimdallTerminal.ps1`, the stale `oem/` copy removed) and `setup.ps1` installs both. Open: the kiosk launcher is untested on Windows.
- [x] (automatic signed distribution on every trust-store change, manual push, per-agent editing) Trust bundle is not distributed to agents automatically (`AgentConfig.TrustedCaCertificatesPem`); the agent config UI cannot set it.
- [x] Real PLC drivers: OPC UA (verified against `opc-plc`) and Modbus TCP; Beckhoff ADS implemented but not verified against a TwinCAT runtime. OPC UA PubSub deliberately deferred (design note in `EDGE_AGENT_AND_PROTOCOLS.md` 7.7).
- [x] The unwired deadband evaluator, recipe merger and bandwidth throttler were removed (no producers or consumers; design kept in `EDGE_AGENT_AND_PROTOCOLS.md`).
- [x] The backend no longer subscribes to `recipes/request` (nothing published or answered it; agents load recipes from files). A server-side recipe sync needs a recipe store first.

### Security and identity
- [x] **High: agent local API is open** (fixed: loopback default, secrets redacted, `X-Heimdall-Local-Key` for writes). `src/agent/App.Agent.Daemon/Program.cs` binds `http://0.0.0.0:5998` unless `AGENT_URLS` is set; `GET /api/config` returns the whole configuration including `ExtensionApiKey`, and `POST /api/config` changes `BackendUrl`, both without authentication. Bind to loopback by default, redact secrets, require a key for writes (check the tray app, the local configurator and the Windows VM test setup, which publish 5998).
- [x] **High: MFA verification** (fixed 2026-11-13: session user only, no bypass code, unenrolled users refused). Still open: persist enrollments (no table; Better-Auth twoFactor not configured). Original note: `server/api/user/mfa/challenge.post.ts` / `verify.post.ts` take `userId` from the request body before the session, and `verifyMfaChallenge` (`server/utils/userMfaStore.ts`) accepts any 6-character code for users without an enrollment in every environment (`123456` for enrolled users outside production). Enrollments live in Nitro memory. Use the session user only, refuse unenrolled users, persist enrollments.
- [x] (fixed: server-signed commands, fail-closed agent key / Copia secret / dev flags in Production) `FILE_CHECK` commands are queued unsigned, so agents with a `ServerPublicKey` reject them; with `HEIMDALL_AGENT_KEY` unset the embedded broker accepts any client (ingestion still rejects outside dev); the Copia webhook is accepted unverified when `COPIA_WEBHOOK_SECRET` is unset; the ADS toggle and other dev endpoints depend only on feature flags.
- [x] (fixed: tenant-scoped keys, namespace-generation invalidation) Ticket and dashboard caches use global keys (`MaintenanceTicketController.cs`, `DashboardController.cs`); `CacheService.RemoveByPatternAsync` clears only process memory.
- [x] (fixed: signed sessions) SSO-simulation sessions are not real Better-Auth sessions: `/api/auth/admin/*` (role change, suspend, sessions) answers 401 under the simulated login; issue signed sessions instead.
- [x] `useAuthSession.ts` admin flags follow `app/utils/roles.ts` (the non-admin tier flags such as `isEngineer` still use regexes).
- [x] Pseudo-IT-admin delegation defaults off in UI and BFF; `allowEngineeringAdminUserCreation` is enforced on `/api/auth/admin/*`. Open: backend `GET /api/v1/systemsettings/admin-role-delegation` default and an effective read for non-admins.
- [x] Identity Studio lets `it_admin` write roles outside the admin guard (`studio.config.ts`).
- [x] The rank rule allows lateral grants (an engineering admin can grant `it_admin`).
- [x] Frontend unit tests write to the dev database (`useDb` default) - e.g. `usr-test-entra-001`.
- [x] Smaller: `technicianRulesStore.ts` client `callerRole`, `SignIn.vue` logging, backend `CreateRule` role escalation, `DelegationController` client organisation, `activeDirectoryStore.ts` approvers as `it_admin`.
- [x] Security-group mappings and automation keys live in the backend; the BFF proxies them.
- [x] PKI: CRL / OCSP published, plugins persisted, admin UI for the trust store, issuance and the subordinate CA (`/dashboard/admin/pki`).
- [x] Command signing (`PluginService.cs`) refuses a temporary key outside Development / Test (`SigningKeyUnavailableException`, 503).
- [x] `UPDATE_CONFIG` signatures are supplied by the caller, not made by the server.
- [x] Ticket auto-close / retract comments and change history are written only by the BFF route; calls straight to the backend endpoint skip them.
- [x] **BFF ticket routes (`server/api/tickets/**`) do not check the caller** (fixed: deny-by-default session guard `server/middleware/03.apiAuth.ts`): outside development anyone who reaches the frontend can list and change tickets in the BFF store. Require a signed-in user (the kiosk has its own `/api/terminal/*` routes). Their backend calls now carry the caller's session (`backendAuthHeaders`).
- [x] **Tickets created through the BFF never reach the backend** (fixed: backend-first create). Still open: the backend's `CreateTicket` invents telemetry when `machineId` is set. Original note:: `index.post.ts` sends a `tkt-<timestamp>` id (the backend expects a GUID), a string `pendingReason` and a `null` / string `escalationHandoverState` (numeric enum), so the create fails (now logged) and the ticket lives only in Nitro memory until a restart. It also stores a fabricated `telemetrySnapshot` when none is sent, and `ensureTicketInStore` invents placeholder tickets (`STATION-01`) for unknown ids. Create in the backend first and cache its response.
- [x] `server/api/terminal/machine/[id].get.ts` forwards the raw client headers (including `X-Organization-Id`) to the backend.
- [x] OU approval in the UI writes to the BFF dataset store, while the AD import checks the backend's `ad_ou_governances`.

- [x] **Self-registration is open** (review 2026-11-16; closed the same day: accounts by invitation only, see `CHANGELOG.md` Security and `docs/guide/ADMIN_GUIDE.md` section 2): `emailAndPassword.enabled` without `disableSignUp` (`server/utils/auth.ts`), `/api/auth` is public and `/auth/signup` exists. Anyone who reaches the web UI gets an account with role `user`, which satisfies `MaintenanceOperations` (tickets and tasks without an organisation, the global user directory). Decide: disable sign-up outside dev, restrict it to invited e-mail addresses, or give new accounts a role without rights.
- [x] (the runner skips levels the matrix already announced for the ticket and raises it again when the next unannounced level is due; `Postgres_Runner_DoesNotAnnounceALevelTwice_...`) Manual escalation to a level below one the matrix already raised (`TicketEscalationService.EscalateAsync`): the runner then tried to raise that level again every round and failed on `ux_ticket_escalation_events_matrix_level`.
- [x] (`POST /api/v1/tickets` uses server time; only platform administrators may back-date, nobody may date the future; machine-raised and kiosk tickets always used server time, so the fleet simulator is unaffected) A ticket's `createdAt` was taken from the create body, and the escalation matrix and SLA clocks start there.
- [x] (owner decision 2026-11-16: per-caller fixed windows on the anonymous, credential and report endpoints, per-reporter limits on ingestion incl. MQTT, section `RateLimiting`, `GET /api/v1/admin/rate-limits`; `Security/RateLimiting`) The backend's rate limiter policies (`ApiLimiter`, `StrictLimiter`, `Program.cs`) are attached to no endpoint, so `UseRateLimiter` limits nothing; they are also single global buckets.
- [ ] Rate limits behind the BFF: the BFF does not send `X-Forwarded-For`, so what it forwards without credentials (task tracker webhooks through `proxyToBackendAnonymous`) shares the BFF's address bucket even with `RateLimiting:TrustedProxies` set. Have the BFF append the client address, then list the BFF under `TrustedProxies`. Automation API key endpoints (`api/v1/automation/...`) are not limited.

### Analytics, inventory, machine groups
- [x] Alert rules are stored and evaluated in the backend; the UI uses `/api/v1/alert-rules`, `/api/v1/alerts` and `AlertRaised`; runtime MTBF from PLC hour counters.
- [x] Inventory: atomic take / restock, usage ledger, serialized parts with atomic naming and template numbering, lifecycle condition, full `PUT`, timestamps; suppliers, asset templates, spare-part policies and machine import live in the backend and the BFF proxies them.
- [x] (UI fixed: any depth, type / members / owner, real machine types, delete confirmation, dead store removed) Machine groups UI: only three levels render (sub-lines invisible), machine types list does not match real types, delete without confirmation, no UI for group type / members / owning organisation; `UpdateAsync` ignores `GroupType`; `machineGroupsStore.ts` is dead code.
- [x] Tickets: comments and service logs have read endpoints (the BFF ticket mapper now keeps `alarmCode`, `controllerSource` and probes).
- [x] Simulator: tickets left open by a restart are auto-closed on start. The demo `tickets.json` stays a seed by design (time tokens resolve relative to now; live tickets come from the simulator).

### Lua automation (scheduling and browser runtime, 2026-11-14)
- [x] Scheduled scripts run: `lua_script_schedules` / `lua_script_runs` (migration `LuaScriptSchedules`), hosted `LuaScheduleRunner` with an optimistic lease (safe with several instances), cron (Cronos, IANA zones, DST) or intervals, missed-run policy, per-run time limit, targets, run history with retention, `LuaScriptRunFinished`; schedule editor, run history and overview on the scripts page.
- [x] Lua in the browser (wasmoon, lazily loaded): syntax check and lint while typing; UI extensions with a `client_script` run in a read-only, bounded browser sandbox.
- [x] (installed, checked 2026-11-16) Owner action: `bun install` in `src/frontend/web` to install `wasmoon@1.16.0` (added to `package.json` / `bun.lock` on `feature/lua-scheduling`); without it the editor falls back to lint only and browser scripts report the runtime as unavailable.
- [x] (owner decision 2026-11-16: a script runs as its last editor, a schedule as the schedule's last editor; rights and organisation are resolved when the run starts and the run fails closed otherwise; access requests grant a script a right its run-as user lacks; migration `LuaRunAsAndAccessRequests`. UI to build: run-as display, request / approval screens) Scheduled runs have no user identity (like every trigger): machine-group writes stay limited to platform-managed groups.
- [x] (a run with targets sees and changes only those stations, the members of the target machine groups, their tickets and the target groups; the task board is not station-bound and stays unconfined) Target scope is passed as context only; the sandbox does not restrict a scheduled script to its targets.
- [ ] Lua grants cover the script's own scope only (its organisation; rows without an organisation for a global script): a script cannot be granted writes in another organisation, because runs keep the owner's write scope. Decide whether cross-organisation grants are wanted.
- [x] (owner decision 2026-11-16: premade scripts run as the system user `system:lua` - `RemoteExecution`, `PlantWideAccess`, `MaintenanceOperations` only; assigned by the seeders and at start to seeded rows never saved since; `runAsIsSystem` on the script) Premade (seeded) scripts have no run-as user and stay restricted.
- [ ] User-authored scripts saved before run-as identities (and scripts saved by a caller without an account, e.g. the development fallback principal) have no run-as user and keep the restricted behaviour until saved by a real account. Decide whether to refuse runs of such scripts in production after a migration period.
- [x] (`organization_settings.time_zone`, IANA, UTC by default; schedules saved without a zone take the script's organisation's zone, then `Lua:Scheduling:DefaultTimeZone`; UI to build: zone picker on the organisation page) No per-organisation time zone exists; schedules default to `Lua:Scheduling:DefaultTimeZone`.
- [ ] The browser time limit is checked every 1000 VM instructions by wasmoon's hook; a single long `string.rep` / `table.concat` inside the memory limit is not interrupted (bounded by the 4 MB memory cap). Move browser runs into a Web Worker if scripts get heavier.
- [ ] Browser Lua is 5.4 and the server is MoonSharp (5.2 dialect): the lint flags the common differences (`//`, bitwise operators, `<const>`), not all (e.g. integer/float formatting). A server-side compile check on save would close the gap.
- [ ] Not verified in a real browser session: the schedule editor, live run updates and a wasmoon load through the Nuxt dev server (unit tests cover components and the real wasmoon engine under Node).

### Search
- [x] **Search revamp: launcher like the Linux / macOS runner apps** (done 2026-11-13) (KRunner, Ulauncher, Alfred, Spotlight, Raycast): keyboard-first global launcher with runners, keyword scopes, per-result actions, frecency ranking and a preview pane. Plan in `docs/TODO/search.TODO.md` ("Revamp").
- [x] Inventory filter tags go through global search `filters=` (other tag keys still use `/api/v1/inventory/search`); ticket search is index-backed (stored ticket numbers, trigram indexes). (Done: `/dashboard/users?q=`; unmounted `TagContextSearch` removed.)

### Frontend and dev tooling
- [x] **Put debug and dev features behind compiler flags** (requested and done 2026-11-14): dev and debug features compile only into dev builds (`HeimdallDevFeatures` → `HEIMDALL_DEV`, Nuxt `__HEIMDALL_DEV__`; owner decision: debug features share the dev flag); release builds ignore the runtime switches with a warning; `DevFeatureBuildTests`, `just check-release-backend` / `check-release-frontend` prove it; staging builds dev-feature images with dev features off and debug on.
- [x] About ten secondary lists have no right-click menu (machine groups, security groups, alert rules, templates, spare-part policies, delegations).
- [x] Nuxt DevTools is opt-in (`HEIMDALL_NUXT_DEVTOOLS=true`); the Vite main process growth itself is toolchain.
- [x] e2e (Playwright): the 56 non-writing tests pass against the live dev stack (`just test-e2e`). The four suites that write data (kiosk, tickets studio, escalation tree, MFA/AD/PKI governance) are opt-in and were not run.
- [x] Production runs PostgreSQL 18 like dev and staging (owner decision 2026-11-13); existing 16 volumes upgrade with `just prod-pg-upgrade` (dump, backup volume, restore, table-count check; tested on a seeded 16 volume).

### UI
- [x] The station slide-out panel (`StationDetailWorkbench.vue`) is not exposed as a dialog (`role="dialog"`, `aria-modal`, focus trap), and opening it for a new station loads topology, dedications and users twice (separate `open` and `machine` watchers).

## UI rework (2026-11-16)

- [x] Entity pages: stations (`/dashboard/machines/[id]`), client PCs (`/dashboard/clients/[id]`), organisations, tasks and Lua scripts have their own routes; lists link to them, old `?id=` / `?tree=` / `?selected=` links redirect (`utils/entityLinks.ts`, `utils/deepLinkQueries.ts`). Conventions: `docs/architecture/FRONTEND_AND_PWA.md` 10.1.1.
- [x] Dropdowns: no raw `<select>` left; short fixed choices are segmented controls or chips, long lists the searchable combobox (`components/ui/segmented-control`, `chip`, `searchable-select`, `native-select`).
- [x] Analytics and telemetry charts on real time axes with shared scales (`utils/chartScale.ts`, `components/charts/`).
- [x] Client PC metric history (`client_pc_metric_minutes`, `GET ClientPc/{id}/metrics`) and command list (`GET AgentCommand/{clientPcId}`, no payloads).
- [ ] Agents do not acknowledge commands: the command list knows queued / delivered / expired only. A completion report from the agent would give `completed` and a result.
- [ ] No per-station spare-stock endpoint: the station page lists installed parts and links to the inventory search.
- [ ] No supplier list screen (the API exists: `/api/inventory/suppliers`).
- [ ] The "Pinned telemetry" section of the overview has no way to pin: `pinToOverview` (`composables/useTelemetryMetrics.ts`) is never called. Add a pin action or remove the section.
- [ ] Trends API: cumulative counters are not offered as trend metrics; offer them as rates if wanted.

## Owner decisions still open (2026-11-16)

- [x] Self-registration (see Security and identity): invite-only (done 2026-11-16). Follow-up choices left to the owner: organisation managers invite accounts with role `user` only (role assignment stays with user administrators); a single-tenant Entra directory account still needs no invitation; link lifetime 7 days.
- [ ] `plant_director` holds `RemoteExecution` (needed to run Lua scripts; also covers remote file checks and remote desktop): keep, or split script running from the other two.
- [ ] User-authored scripts without a run-as user keep the restricted behaviour indefinitely (premade ones now run as the system user): refuse them in production after a migration period?
- [ ] Default plugin confinement for manifests without the field is `standard`; `strict` would break plugins with unscoped `fs.write`.
- [ ] Windows plugin confinement beyond the Job object (low-privilege account or AppContainer); until then `strict` plugins need `AllowUnconfinedPlugins` there.

## Kept from earlier notes

- Escalations, open: delivering notifications to the resolved people; matrix rows by station / machine group; shift calendars. Guide: `docs/guide/ESCALATION_MATRIX.md`.
- Active Directory and other IT infrastructure are read-only for Heimdall (`ItInfraGovernance.test.ts`).
- SAP Plant Maintenance connector: out of scope.

The earlier "Dashboard landing ... Broken features" checklists were removed on 2026-11-16: every item was done, and most named components that have since been replaced (see `CHANGELOG.md` and git history).
