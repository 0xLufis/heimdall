# Troubleshooting

Symptoms seen on real Heimdall installations and dev stacks, how to confirm the cause, and the fix.
Settings are explained in the [Configuration Reference](CONFIGURATION_REFERENCE.md); administration
tasks in the [Administrator Guide](ADMIN_GUIDE.md).

## Web app and BFF

| Symptom | Check | Cause and fix |
| --- | --- | --- |
| Every page and `/api/health` answer 500, message `Cannot access '<name>' before initialization` | the Nitro log (`.logs/frontend.log` in dev) | An import cycle among `server/` modules; Nitro evaluates a module before its exports exist. Break the cycle (move the shared helper into its own module without imports, as `server/utils/backendBaseUrl.ts`). `tests/frontend/unit/ServerImportCycles.test.ts` catches it in CI. |
| Nuxt warns `Duplicated imports "<name>"` | dev server log | Two `server/utils` or `app/utils` files export the same name; Nuxt auto-imports only one of them. Rename one or import explicitly. |
| A feature works in development but answers 401 elsewhere | the BFF route's backend call | In Development the backend treats unauthenticated calls as the dev administrator. Every BFF → backend call must send the caller's session through `backendAuthHeaders(event)` / `backendFetch`. |
| Behind HTTPS all backend calls are anonymous / the hub answers 401 | cookie name in the browser | HTTPS deployments use `__Secure-better-auth.session_token`; both the BFF (`readSessionCookie`) and the backend accept it since 2026-11-13. Update both. |
| Live updates never arrive in the browser | network tab: `/hubs/maintenance` negotiate | `SIGNALR_HUB_URL` must be same-origin (`/hubs/maintenance`) in production; an internal hostname is unreachable from browsers. |
| `nuxt dev` grows to several GB after hours of edits | `ps -o rss` of the nuxt process | Toolchain growth with many HMR rebuilds. `just restart frontend`; keep `HEIMDALL_NUXT_DEVTOOLS` off. |
| First navigation on a cold dev server is lost (page reloads once) | browser console: Vite "optimized dependencies changed, reloading" | Vite discovered a lazily imported dependency. Add it to `vite.optimizeDeps.include` in `nuxt.config.ts`. |

## Sign-in, MFA and permissions

| Symptom | Cause and fix |
| --- | --- |
| MFA challenge answers 429 | Five wrong codes per account (twenty per address) in 15 minutes; wait for the window or verify with a backup code. |
| Existing MFA enrollments stopped verifying after a redeploy | `HEIMDALL_ENCRYPTION_KEY` changed; the TOTP secrets were encrypted with a key derived from it. Restore the key or have users enroll again. |
| An administrator cannot grant a role or edit a user | Rank rule: only roles strictly below one's own rank, only users ranked below (section 1 of the Administrator Guide). |
| An IT administrator cannot import or disable a trusted CA (403) | The trust store is global: writes need SystemAdministration as well. |
| Simulated SSO sign-in missing | Only with `HEIMDALL_ENABLE_DEV=true` and never with `NODE_ENV=production`. |

## Kiosks

| Symptom | Cause and fix |
| --- | --- |
| Kiosk shows the pairing screen / 401 | The token is not in `HEIMDALL_TERMINAL_TOKENS` in the bound form (`<token>@<clientPcId>[:<station>...]`), or the reverse proxy does not forward the client certificate from an address in `HEIMDALL_TRUSTED_PROXIES`. |
| Kiosk answers 403 for a station | The station is not bound to that workstation's client PC. |
| Kiosk tickets fail with 503 | `HEIMDALL_BFF_SERVICE_KEY` is missing on the backend or the frontend (must match). |

## MQTT ingestion and telemetry

| Symptom | Check | Cause and fix |
| --- | --- | --- |
| Stations flap between live and stale, data minutes old | `GET /api/v1/admin/mqtt-ingestion`: `lastQueueDelayMs`, `pending` | Ingestion cannot keep up. Raise `Mqtt__IngestionParallelism`, check database latency; `coalesced` growing means samples are being skipped as designed, `dropped` growing means per-device queues overflow. |
| No agent connects; broker log shows rejected clients | backend start-up log (`StartupSecurityPosture`) | Outside Development the broker requires `HEIMDALL_AGENT_KEY`; agents must send the same key. |
| An agent connects and is dropped at once; backend log "Rejecting MQTT connection … the user name must be 'heimdall_agent:\<machineIdentifier>'" | backend log | The agent predates the per-device topic ACL. Upgrade it (`install-service.ps1` / package), or set `MQTT_REQUIRE_AGENT_IDENTITY=false` for an upgrade window (no device isolation while it is off). |
| An agent stays connected but nothing of it arrives; or it is disconnected after a publish | backend log (refused publish / subscribe) | It publishes to another device's topic or subscribes beyond its own `commands`: agents may only use `heimdall/devices/{own id}/…`. Check the agent's machine identifier and any custom publisher. |
| A re-imaged controller's reports are rejected | backend log "MAC … held by a client PC with another machine identifier" | Its MAC belongs to a client PC record with a different identity. Delete or fix the stale client PC, then let it report again. |
| New devices do not appear during a large roll-out | backend log from `UnassignedClientPcGate` | Unassigned client PCs are capped (`Ingestion:AutoRegistration:MaxPerMinute` 30, `MaxUnassigned` 500); assign them to their organisation (system administrators: *Assign* on the client PC page, `PUT /api/v1/ClientPc/{id}/organization`), delete stale ones or raise the limits, or register new controllers with their organisation before they report (Edge Agent Guide section 4). |
| Connections drop when an agent sends a large report | backend log, `MQTT_MAX_PACKET_SIZE` | Packets above 4 MiB close the connection before they are buffered; raise the limit if large telemetry batches are legitimate. |
| `GET /api/v1/admin/mqtt-ingestion` shows `overflowed` growing | the same endpoint (`pendingBytes`) | Ingestion lanes are full beyond twice their capacity or 256 MiB pending; check database latency and `Mqtt:IngestionParallelism`. |
| Machine-raised tickets over HTTP answer 400 / 403 | the caller's headers | With the agent key the caller must send `X-Heimdall-Machine-Identifier` of a device bound to the station (station controllers). |
| A Docker-hosted agent (e.g. the Windows test VM) cannot reach a host-run backend | `nc -z <host gateway> 1883` from the container | Host firewall. On the dev machine: `sudo ufw allow proto tcp from 172.16.0.0/12 to any port 1883,5001`. |
| Station shows no live values although the agent publishes PLC blocks | backend log at Debug level (`Heimdall.Backend.Api` = Debug via `/api/v1/admin/logging`): "carries station telemetry but no unique station is bound" | The controller is bound to no station, or to several; bind it in the station panel. |
| Trends empty for a new station | trend response `source` | The minute history fills once per minute; until then the in-memory buffer is used. |

## Edge agents

| Symptom | Check | Cause and fix |
| --- | --- | --- |
| Commands never apply; agent logs signature failures | agent log, backend queue response | The backend signs with `HEIMDALL_MASTER_PRIVATE_KEY`; the agent must trust the matching public key as `ServerPublicKey` in `agent.json` (`HEIMDALL_MASTER_PUBLIC_KEY` in the environment does not count for commands). Queuing answers 503 when no key is configured. Agents older than the envelope format need `HEIMDALL_LEGACY_COMMAND_SIGNATURES=true` on the backend. |
| Commands show *Failed: … issued in the future* (or *… expired at …*); an `AgentClock` warning in the PC's agent events | `GET /api/v1/ClientPc` → `agentClockOffsetSeconds` (the dashboard flags a clock more than 5 minutes off on the client PC and labels the events *Clock offset* and *Command outcome*), the PC's clock | Signed commands carry the backend's time and the agent allows 5 minutes of difference, so a PC whose clock is more than 5 minutes behind rejects every command (one far ahead rejects them as expired). Synchronise the PC's clock with NTP (Windows: `w32tm /resync`, domain or plant time server; Linux: `timedatectl set-ntp true`, chrony or systemd-timesyncd) and check the time zone of a local-time hardware clock. The event `The agent's clock is back within 5 min` confirms it. Every agent needs a synchronised clock. |
| Local API answers 401 | request headers | Writes and the diagnostic dump need `X-Heimdall-Local-Key` (`HEIMDALL_LOCAL_API_KEY` or `<state>/local-api.key`). |
| Local API unreachable from another machine | `AGENT_URLS` | Loopback by default; set `AGENT_URLS=http://0.0.0.0:5998` deliberately (and keep the key). |
| OPC UA driver stays disconnected with a certificate error | driver health `lastError`, `<state>/opcua/pki/rejected` | The server's certificate is not trusted (add it to the driver's trusted list or the agent trust bundle), or the server does not trust the agent's certificate in `<state>/opcua/pki/own/certs`. Untrusted certificates are never auto-accepted. |
| PLC driver refused at start-up | agent log from `PlcDriverConfigValidator` | A broken enabled driver is disabled on load; OPC UA without security, plain `mqtt://` / `opc.udp://` PubSub need `AllowUnsecured: true` in Production. |
| State lost after every reboot on a Windows HMI | `uwfmgr file get-exclusions` | Unified Write Filter discards the state directory; run `Set-HeimdallUwfExclusions.ps1` and restart. |
| Previous run classified wrongly on Windows | `GET /api/status` → `diagnostics.lifecycle.previousRun.evidence` | The classification uses session markers, the volatile boot id and event-log entries (1074, 6006, 6008, Kernel-Power 41). See WINDOWS_AGENT_TESTING §9 for verified behaviour. |

## Database and deployment

| Symptom | Cause and fix |
| --- | --- |
| Production PostgreSQL container restarts with "database files are incompatible with server" | A 16 data volume under the 18 image: run `just prod-pg-upgrade` (keeps a backup volume and a dump). |
| `docker compose up` stops with "required variable … is missing" | `docker-compose.prod.yml` refuses to start without `HEIMDALL_AGENT_KEY`, `HEIMDALL_ENCRYPTION_KEY`, `HEIMDALL_MASTER_PRIVATE_KEY`. |
| A new feature answers 500 with "relation … does not exist" | Migrations not applied: `dotnet ef database update --project src/shared/Heimdall.Shared --startup-project src/backend/Heimdall.Backend.Api` and, for the `auth` schema, `DATABASE_URL=<migration role URL> bun x drizzle-kit migrate` from `src/frontend/web` (`just dev-setup` runs both in dev). |
| `dotnet ef database update` fails on `20261122203353_InitialSchema` with "relation … already exists" | The database was created before the migrations were squashed. Run `infra/database/baseline-existing-database.sql` once (DEV_GUIDE section 3.2), then update again. |
| `bun x drizzle-kit migrate` stops with "Please provide required params for Postgres driver: url: undefined" | `drizzle.config.ts` reads only `DATABASE_URL`, and no env file sets it for a manual run (the root `.env.dev` value is the backend's runtime role, which may not alter the `auth` tables). Pass the migration role: `DATABASE_URL=postgresql://drizzle_admin:<password>@127.0.0.1:5432/heimdall_dev_db bun x drizzle-kit migrate`; the dev password is the `DRIZZLE_ADMIN_PASSWORD` default in `infra/database/init/01-init-roles.sh`. Only migrations newer than the last row of `auth.__drizzle_migrations` are applied. |
| Dev AD discovery shows only five OUs | The backend did not find `fixtures/enterprise_plant_dataset.json` (fixed 2026-11-13 for `dotnet watch`); check the working directory. |

## Dev machine notes

- Check whether dev services run with `ps -eo pid,args | grep -E "[d]otnet watch|[n]uxt dev"`; `pgrep -f`
  with the same pattern also matches the shell that runs it.
- Do not switch branches in the main checkout while `just` services run; `dotnet watch` exits when a watched
  directory disappears. Use a git worktree and fast-forward.
- Frontend unit tests: always `--maxWorkers=2` on a 15 GB machine; test files that use the database call
  `useTestDatabase()` so PGlite starts in `beforeAll`.
