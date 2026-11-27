# Heimdall High Availability (HA) & Deployment Architecture

This document defines high availability clustering, frontend operation behind reverse proxies, shared session storage, and container orchestration guidelines, and states what the current code does not support yet.

---

## 1. High Availability Cluster Architecture

```text
             CLIENTS / OT BROWSERS / KIOSK TERMINALS                  EDGE AGENTS /
                                |                                     FLEET SIMULATOR
                                v                                            |
  +-----------------------------------------------------------+              |
  | Reverse Proxy Layer (e.g. nginx, HAProxy, Traefik)        |              |
  | - TLS termination (TLS 1.3 recommended)                   |              | MQTT 5, TCP 1883
  | - Kiosk client certificates verified here and             |              | (not through the
  |   forwarded to the BFF in X-Client-Cert                   |              | HTTP proxy)
  | - / -> Nuxt nodes (load balanced)                         |              |
  | - /hubs/ -> backend SignalR hub                           |              |
  +-----------------------------+--------------------------+--+              |
                                |                          |                 |
              +-----------------+---------+                |                 |
              v                           v                | SignalR         |
  +------------------------+  +------------------------+   | /hubs/          |
  | Nuxt 4 / Nitro Node #1 |  | Nuxt 4 / Nitro Node #2 |   | maintenance     |
  | - SPA shell / BFF :3000|  | - SPA shell / BFF :3000|   |                 |
  | - In-memory stores:    |  | - In-memory stores:    |   |                 |
  |   not stateless yet    |  |   not stateless yet    |   |                 |
  | - Better-Auth: Drizzle |  | - Better-Auth: Drizzle |   |                 |
  |   -> auth schema       |  |   -> auth schema       |   |                 |
  +-----------+------------+  +-----------+------------+   |                 |
              |                           |                |                 |
              +-------------+-------------+                |                 |
                            | REST /api/v1, session bearer |                 |
                            v and X-Organization-Id        v                 v
  +------------------------------------------------------------------------------------------+
  | Heimdall Backend (.NET 10, single instance today)                                        |
  | - REST /api/v1, SignalR /hubs/maintenance (no Redis backplane yet)                       |
  | - Embedded MQTT 5 broker (MQTTnet, agent key) and telemetry ingestion                    |
  +-----------------+-----------------------------------------------+------------------------+
                    v                                               v
  +------------------------------------+    +------------------------------------------------+
  | Redis (HA)                         |    | PostgreSQL primary / replica                   |
  | - backend L2 cache: station        |    | - backend schema (EF Core)                     |
  |   snapshots, change-gate state,    |    | - auth schema (Better-Auth users, sessions,    |
  |   query results                    |    |   organizations)                               |
  +------------------------------------+    +------------------------------------------------+
```

---

## 2. Frontend State & Session Sharing

The target is a stateless Nuxt 4 / Nitro frontend; the current code is not there yet:

- **Session Tokens**: Better-Auth session tokens are stored in HTTP-only cookies and validated against the `auth.session` table in PostgreSQL (Drizzle), which every Nuxt node shares. The backend validates the same bearer token against that table and caches the result for 5 minutes (`BetterAuthHandler`). Redis is not involved.
- **In-memory BFF state**: Nitro still keeps the ticket decoration cache in process memory (fields the backend has no column for, `docs/TODO/TODO.md` "Ticket decoration cache"), the MFA and password sign-in attempt limiters (`attemptRateLimiter.ts`, `signInAttemptGuard.ts`) and dev-only stores (AD mock, demo fleet, the simulated Teams out-of-office list). The cache is neither shared between nodes nor persisted, so a second Nuxt node (even with sticky sessions) shows different change history and comment decorations. Run a single Nuxt node until it moves to the backend. The MFA policy, user-defined telemetry metrics, parts and tickets themselves are the backend's (2026-11-25, review ssr-bff 4.1); MFA enrolments are in PostgreSQL.
- **WebSocket / SSE**: SignalR has no Redis backplane (`AddSignalR()` only), so a hub event reaches only the clients of the backend instance that sent it. Run a single backend instance, or add a backplane before scaling out.
- **Cache Storage**: Redis holds the backend's L2 cache (station snapshots, PLC change-gate state, cached query results). The Nitro BFF does not use Redis.

---

## 3. Kubernetes Probes & Container Orchestration

Each frontend container provides standard HTTP health and readiness endpoints:

```yaml
livenessProbe:
  httpGet:
    path: /api/health
    port: 3000
  initialDelaySeconds: 10
  periodSeconds: 15

readinessProbe:
  httpGet:
    path: /api/ready
    port: 3000
  initialDelaySeconds: 5
  periodSeconds: 10
```

---

## 4. Edge Agents on Write-Filtered Windows (UWF)

Windows IoT Enterprise / LTSC kiosks and line PCs often run the Unified Write Filter: every write goes to an overlay
that is discarded at restart. The agent's files must survive restarts, so they are excluded from the filter (or placed
on an unfiltered volume with `HEIMDALL_STATE_DIR` / `HEIMDALL_SPOOL_DIR`). Without the exclusions every restart gives
the agent a new identity, local API key and extension API key, loses unsent telemetry, makes records spooled before the restart
unreadable (new `spool.key`) and forgets the nonces of accepted commands (replay protection only within one session).

Files that must persist (`AgentPaths`, Windows defaults):

| Location | Files |
| :--- | :--- |
| Configuration `%ProgramData%\Heimdall` | `agent.json`, `agent.json.bak` (the agent's backup copy) |
| State `%ProgramData%\Heimdall\state` (`HEIMDALL_STATE_DIR`) | `identity.json`, `session.json`, `crash.json`, `recovery-notices.json`, `outbox\` (lifecycle reports), `spool.key` (spool data key, DPAPI machine scope), `local-api.key` (local HTTP API key), `extension-api.key` (extension API key, generated when none is configured), `command-nonces.json` (accepted command nonces), `plugins\` (installed plugins and their data) |
| Spool `<install dir>\telemetry_spool` (`HEIMDALL_SPOOL_DIR`) | spooled records, `corrupt\`, `crash_dumps\` |
| DPAPI machine keys `%SystemRoot%\System32\Microsoft\Protect\S-1-5-18` | Windows rotates them; a key created in the overlay is lost and `spool.key` can no longer be unwrapped |
| Registry `HKLM\SECURITY\Policy\Secrets\$MACHINE.ACC` (domain members) | machine account password (AD sign-in, certificate auto-enrolment) |

`Set-HeimdallUwfExclusions.ps1` (`infra/windows/oem/`, bundled with the Windows agent package) adds these with
`uwfmgr file add-exclusion` / `uwfmgr registry add-exclusion`. It does nothing when UWF is not present (no
`uwfmgr.exe` or no `UWF_Filter` WMI class), skips paths already excluded and directories nested in an excluded one,
and fails loudly when an exclusion cannot be added. `install-service.ps1` runs it after registering the service
(spool `<InstallDir>\telemetry_spool`), the dev VM's OEM `setup.ps1` as well; the agent MSI only installs it next to
the binary (`C:\Program Files\Heimdall\Agent`) and does not run it; `-SkipDpapiKeys` leaves the DPAPI key
directory filtered (only with `SpoolEncryptionMode` `Plaintext`, or when the data key is managed otherwise). Exclusions
take effect after the next restart; a device imaged with UWF already enabled runs the script once (elevated) and
restarts:

```powershell
.\Set-HeimdallUwfExclusions.ps1 -SpoolDir 'C:\Program Files\Heimdall\Agent\telemetry_spool'
uwfmgr file get-exclusions next   # verify
Restart-Computer
```

Changing `agent.json` later needs no commit (the configuration directory is excluded); servicing the agent binary in
`Program Files` does (`uwfmgr servicing enable` or `uwfmgr file commit`).

## PostgreSQL major version

Production runs PostgreSQL 18 (`postgres:18-alpine` in `docker-compose.prod.yml`), the version dev, staging and every migration test use. A data volume initialised by PostgreSQL 16 (the earlier production image) does not start on 18. Upgrade it once with `just prod-pg-upgrade` (`tools/prod_pg_upgrade.sh`), with the same environment as `just prod-up`:

1. stops the stack and dumps the cluster with a PostgreSQL 16 container (`pg_dumpall`, to `./backups/heimdall-pg16-<time>.sql`);
2. copies the old data directory into a backup volume (`<volume>_pg16_<time>`), then empties the data volume;
3. starts PostgreSQL 18, restores the dump and checks it: the restore log may hold no `ERROR` except the two a `--clean` dump produces by design (dropping and re-creating the role the session runs as, `POSTGRES_USER`), the table count must match the old cluster's, and so must the exact row counts of the ten largest tables (`PG_UPGRADE_COMPARE_TABLES`). On any difference it prints the unexpected errors or the table, stops and keeps the old data.

Running it again on an upgraded volume does nothing. Start the stack with `just prod-up` afterwards and remove the backup volume once the application is verified. Tested on 2026-11-13 with a seeded 16 volume (data and roles restored on 18.7).
