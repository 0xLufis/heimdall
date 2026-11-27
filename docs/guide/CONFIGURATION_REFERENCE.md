# Configuration Reference

Every environment variable and setting Heimdall reads, grouped by component, with what it does and
what production needs. Variables marked **required (prod)** stop the service or a feature from working
outside Development / Test when missing; the backend logs missing secrets at start-up
(`StartupSecurityPosture`). Settings with a `:` are ASP.NET Core configuration keys: set them in
`appsettings*.json` or as environment variables with `__` instead of `:` (`Mqtt__IngestionParallelism=4`).

Related: [Production & Staging Guide](PRODUCTION_AND_STAGING_GUIDE.md) (deployment steps),
[Developer Guide](DEV_GUIDE.md) (local stack), [Security & Compliance](../architecture/SECURITY_AND_COMPLIANCE.md)
(why each secret exists), [Edge Agent & Protocols](../architecture/EDGE_AGENT_AND_PROTOCOLS.md) (agent configuration).

## 0. Build-time dev features

Dev features and debug features exist only in dev builds (one build flag for both); in a release build the
runtime switches below that are marked **dev builds only** do nothing (the code is not there), and the
backend, agent and BFF log a start-up warning when one is set anyway. Details: [Security & Compliance](../architecture/SECURITY_AND_COMPLIANCE.md#35-dev-and-debug-features-are-compiled-out-of-release-builds).

| Build switch | Component | Default | Purpose |
| --- | --- | --- | --- |
| `HeimdallDevFeatures` (MSBuild, `-p:HeimdallDevFeatures=true\|false`) | backend, agent | `true` for Debug (`dotnet run`, `dotnet watch`, `dotnet test`), `false` for Release (`-c Release`: Dockerfiles, `scripts/package.py`, `deployment/`) | Defines `HEIMDALL_DEV`: dev endpoints, the anonymous dev administrator, developer exception page, Swagger UI, dev CORS origins, the agent's ADS / OPC UA simulation servers and ADS toggle; and the debug features: `DiagnosticSnapshot/{id}/raw-dump`, `ClientPc/{id}/telemetry/raw-dump`, `ClientPc/{id}/snapshots/{snapshotId}/download`, the agent's `GET /api/diagnostics/dump`, `DIAGNOSTIC_DUMP` command and live OPC UA node values in `/api/status`. A release build that is asked for them (`HEIMDALL_ENABLE_DEV`, Development environment, `HEIMDALL_ENABLE_DEBUG`) logs a warning (`DevFeaturesNotInBuild`, `DebugFeaturesNotInBuild`) and runs without. Dockerfiles: build arg `HEIMDALL_DEV_FEATURES` (default `false`). |
| `HEIMDALL_DEV_BUILD` (`true` / `false`, at build time) | frontend | on for `nuxi dev` and Vitest, off for `nuxi build` | Sets `__HEIMDALL_DEV__`: SSO simulation, `/api/dev/*`, `/api/ad-mock/*`, simulator proxy and panel, claims sandbox, kiosk dev bypass and demo tokens, BFF synthetic administrator, dev bootstrap plugins; and the debug UI (`app/components/debug/`): diagnostic snapshot panel of the telemetry stream (capture, payload, history, export), raw-stream delta option, alert-rule preview sandbox, persona simulation. A release build with a dev / debug switch set logs `[heimdall-build] ... ignored` at start-up. Dockerfile build arg of the same name (default `false`). |

Checks: `just check-release-backend` (reflection over a Release build), `just check-release-frontend`
(grep of a production `.output`).

Staging (`docker-compose.staging.yml`) needs the debug features, so it builds its images as dev-feature
builds (`HEIMDALL_DEV_FEATURES=true`, `HEIMDALL_DEV_BUILD=true`) with `HEIMDALL_ENABLE_DEV=false` and
`HEIMDALL_ENABLE_DEBUG=true`: those images are not the release artifacts. `docker-compose.prod.yml` builds
release images, which ignore `HEIMDALL_ENABLE_DEBUG`.

## 1. Secrets shared by several components

| Variable | Used by | Purpose | Production |
| --- | --- | --- | --- |
| `HEIMDALL_AGENT_KEY` | backend, agent, simulator | Shared key of edge agents: MQTT credential, `x-agent-key` user property, `X-Heimdall-Agent-Key` on the agent's HTTP calls (crash telemetry, recipe events, machine-raised tickets, which also name the device in `X-Heimdall-Machine-Identifier`). `AgentKeyPolicy` compares it in constant time. | **required (prod)**: without it the broker refuses every client outside Development / Test; a value ever committed to the repository (`PublishedSecrets.AgentKeys`) stops the backend from starting outside Development / Test. |
| `HEIMDALL_ENCRYPTION_KEY` | backend, frontend (BFF) | Backend: AES-256-GCM column encryption. BFF: HKDF source for MFA secrets (`server/utils/fieldEncryption.ts`). Same value on both. 32+ bytes. | **required (prod)**; a built-in development key is used only in Development / Test; a committed value (`PublishedSecrets.EncryptionKeys`) stops the backend and the BFF from starting in Staging / Production. Also keys the signature of the backend's cached sessions (Redis). |
| `HEIMDALL_BFF_SERVICE_KEY` | backend, frontend | `X-Heimdall-Service-Key` the BFF presents for workstation (kiosk) calls: `pki/workstation-identity`, `terminal/tickets`, `terminal/stations/{key}`, machine-raised tickets. 32+ characters. | **required (prod)** for kiosks; those endpoints answer 503 without it. |
| `HEIMDALL_MASTER_PRIVATE_KEY` | backend | RSA private key (PEM) that signs every queued agent command envelope and plugin package (`ICommandSigner`). Agents trust its public key as `ServerPublicKey` in `agent.json` (the only place command verification reads it). | **required (prod)**: command queuing and plugin registration answer 503 without it; a temporary key is used only in Development / Test. |
| `BETTER_AUTH_SECRET` | frontend | Signs Better-Auth session cookies. | **required (prod)**, unique per installation; a committed value (`server/utils/authSecret.ts`) stops the BFF from starting with `NODE_ENV=production`. |
| `POSTGRES_PASSWORD`, `REDIS_PASSWORD` | compose (staging, production) | Database superuser and Redis `requirepass`. Staging also needs `EF_ADMIN_PASSWORD`, `DOTNET_BACKEND_PASSWORD`, `NUXT_FRONTEND_PASSWORD`, `DRIZZLE_ADMIN_PASSWORD` (application roles). | **required**: no compose default (`${VAR:?}`); neither service publishes a port (`PRODUCTION_AND_STAGING_GUIDE.md` 2.4). Outside Development and Test the backend refuses to start when its database connection (`DATABASE_URL`, `ConnectionStrings__DefaultConnection`) or `REDIS_CONNECTION_STRING` uses a committed development password (`postgres_dev_password`, `your_backend_pw`, `your_frontend_pw`, `migrate`, `heimdall_redis_dev_secret`; review r10 B-7). |

## 2. Backend (`src/backend/Heimdall.Backend.Api`)

| Variable / setting | Default | Purpose |
| --- | --- | --- |
| `ASPNETCORE_ENVIRONMENT` | `Production` | `Development` and `Test` relax the fail-closed rules (dev administrator for unauthenticated requests in dev builds only, temporary signing key, open broker, no published-secret refusal). A release build (no `HEIMDALL_DEV`) **refuses to start in `Development`** (review r10 B-3); use `Production` or `Staging`. A release build also reads no `.env` file from its working directory: its environment comes from the service manager or the container only. |
| `ASPNETCORE_URLS` | — | Listen addresses (compose: `http://+:5001`). |
| `ConnectionStrings__DefaultConnection` | — | PostgreSQL connection string (runtime role `dotnet_backend`; migrations use `ef_admin`). |
| `REDIS_CONNECTION_STRING` | — | Redis for the distributed cache, cache namespaces, shared station freshness. Without it an in-process cache is used (single instance only). |
| `ALLOWED_ORIGINS` | — | Comma / semicolon separated browser origins, besides the backend's own, that may call it with the session cookie: the CORS policy (with credentials) and the cross-site request guard (unsafe methods and `/hubs`, API reference 1.1) use this one list. Not needed when the web app and `/api/v1` share one origin behind the reverse proxy (the guard then recognises the own origin; behind a TLS proxy list it in `RateLimiting:TrustedProxies`, or put the public origin here). Dev builds with dev features (and the Test environment) use the local dev servers' origins instead. |
| `HEIMDALL_MODULE_PRESET`, `HEIMDALL_PRESET`, `HEIMDALL_MODULES`, `HEIMDALL_ENABLED_MODULES`, `HEIMDALL_DISABLED_MODULES`, `HEIMDALL_DISABLE_MODULES`, `HEIMDALL_MODULE_TICKETING` / `_INVENTORY` / `_TELEMETRY` (and the `HEIMDALL_ENABLE_*`, `ENABLE_*`, `NUXT_PUBLIC_ENABLE_*` aliases) | all modules on | Platform modules, read at start-up with the BFF's precedence (`docs/MODULE_ARCHITECTURE.md` section 5). A disabled module's endpoints answer 503 `ModuleDisabled` to every caller. **Set the same values for the frontend**, or the UI and the API disagree; the production and staging compose files pass the six main variables to both containers. |
| `HEIMDALL_ENABLE_DEV` | `false` | **Dev builds only** (section 0). Dev features (dev endpoints, dev settings override, simulated AD discovery, Swagger, dev CORS). Ignored in the `Production` environment and in release builds. |
| `HEIMDALL_ENABLE_DEBUG` / `HEIMDALL_DEBUG` | `false` | **Dev builds only** (section 0). Debug features: raw diagnostic snapshot / telemetry dumps and snapshot JSON download. Not refused by the `Production` environment, but a release build ignores it (warned at start-up). |
| `HEIMDALL_LEGACY_COMMAND_SIGNATURES` | `true` | Also emit the old payload-only command signature for agents older than the envelope format. Set `false` once every agent is updated. |
| `HEIMDALL_PKI_PUBLIC_URL` | — | Public base URL put into new certificates as CRL distribution point / OCSP (AIA). Its host is a reserved platform host name (next row). |
| `HEIMDALL_PLATFORM_HOSTNAMES` | — | Host names of the platform, comma-separated: the MQTT broker host agents connect to (their `MQTT_BROKER_HOST`), the backend and web app host names. A tenant cannot obtain a Heimdall computer certificate for them (400), so no tenant can impersonate the broker to agents, which accept a Heimdall-issued broker certificate; platform administrators can. The host of `HEIMDALL_PKI_PUBLIC_URL` and a non-loopback `MQTT_BROKER_HOST` / `Mqtt:BrokerHost` are reserved too. Tenants' computer certificates name their own client PCs only (host name, or an FQDN whose first label it is, and / or machine identifier). |
| `TaskTrackers:AllowedPrivateNetworks` (`TaskTrackers__AllowedPrivateNetworks`, a comma separated string or `__0`, `__1`, ...) | empty | Private networks (CIDR, or single addresses) task tracker connections may call, e.g. `10.20.0.0/16` for an on-premise Jira. Without an entry the backend calls public addresses only: loopback, link-local (cloud metadata), private, shared (`100.64/10`), IPv6 unique-local, multicast and reserved addresses are refused when a connection is saved and when it connects (review r9 A-3). Loopback and link-local stay refused even when listed. An entry that is not an address or CIDR stops the start-up. Names the backend cannot resolve are refused, and IPv6 forms carrying an IPv4 address (NAT64, 6to4, IPv4-compatible) are judged by that address; documentation, benchmarking (`198.18/15`, opt-in), Teredo and other IETF special-purpose ranges are refused (review r10 B-5 / B-6; list in `SECURITY_AND_COMPLIANCE.md`). **Do not list `172.16.0.0/12`**: it contains the compose network (`172.30.241.0/24`: PostgreSQL, Redis, the backend's port 5001); list the tracker's own subnet. |
| `TaskTrackers:Proxy` (`TaskTrackers__Proxy`) | empty | Forward proxy (absolute `http(s)://host:port` URL) for task tracker calls. Tracker calls ignore `HTTP_PROXY` / `HTTPS_PROXY` / `ALL_PROXY` (review r10 B-5): only this setting routes them through a proxy. With a proxy the connect check applies to the proxy's address (list it in `TaskTrackers:AllowedPrivateNetworks` if it is private), the target name is checked before sending (it must resolve at the backend), and **the proxy itself must refuse internal destinations**, since the backend cannot see where the proxy connects. A value that is not an http(s) URL stops the start-up. |
| `COPIA_WEBHOOK_SECRET` | — | HMAC secret of the Copia webhook; **required (prod)** if Copia is used (503 otherwise), and the signature header is mandatory when set. |
| `COPIA_API_URL`, `COPIA_DEVICE_LINK_ENABLED` | — | Optional Copia DeviceLink notification. |
| `MQTT_EMBEDDED_BROKER`, `MQTT_EMBEDDED_PORT` | `true`, `1883` | Host the MQTTnet broker inside the backend. Set `false` to use an external broker. With the embedded broker the backend's ingestion client always connects to it on loopback and `MQTT_EMBEDDED_PORT`; agents publish to that port (their own `MQTT_BROKER_PORT`). |
| `MQTT_BROKER_HOST`, `MQTT_BROKER_PORT` (`Mqtt:BrokerHost`, `Mqtt:BrokerPort`) | `127.0.0.1`, `1883` | The **external** broker the ingestion client connects to (`MQTT_EMBEDDED_BROKER=false`). With the embedded broker leave them unset or name it (a loopback host such as `localhost`, and `MQTT_EMBEDDED_PORT`): set to another host or port the backend refuses to start outside Development (in Development it logs an error and uses the embedded broker), since one of the two brokers would have no subscriber and acknowledge agent reports that are then lost. |
| `MQTT_REQUIRE_AGENT_IDENTITY` (`Mqtt:RequireAgentIdentity`) | `true` | Embedded broker: agents must connect as `heimdall_agent:{machineIdentifier}` and are held to that device's topics. `false` admits agents older than the topic ACL (user `heimdall_agent`) for an upgrade window, without device isolation for them (`EDGE_AGENT_AND_PROTOCOLS.md` 1.4). |
| `MQTT_DEVICE_AUTHENTICATION` (`Mqtt:DeviceAuthentication`) | `CertificateOrSharedKey` | Embedded broker, how agents prove their device (security review r10 C-1). `CertificateOrSharedKey`: device certificates on the TLS listener, the shared agent key on the plain port with a warning per connection, refused for a device that once connected with its certificate (pinned). `CertificateOnly`: agents only with a device certificate; the plain port listens on loopback (127.0.0.1) only and admits only the backend's own client. The same setting governs the agent HTTP endpoints (crash telemetry, recipe events, machine-raised tickets): `CertificateOrSharedKey` accepts the agent key with a warning except for a pinned device, `CertificateOnly` accepts only calls signed with the device certificate's key. An unknown value fails the start. |
| `MQTT_TLS_PORT` (`Mqtt:TlsPort`) | `8883` | Embedded broker: TLS listener that requires a client certificate issued by a Heimdall CA (TLS 1.2 / 1.3, 10 s handshake limit). `0` turns it off. |
| `MQTT_TLS_HOSTNAMES` (`Mqtt:TlsHostNames`) | `HEIMDALL_PLATFORM_HOSTNAMES`, else machine name and `localhost` | Host names (comma-separated) in the broker certificate the backend issues from the active Heimdall CA (renewed 30 days before expiry); reserved platform host names, no tenant certificate can name them. Logged as a warning outside Development when unset. |
| `MQTT_TLS_CERTIFICATE_PATH`, `MQTT_TLS_CERTIFICATE_PASSWORD` (`Mqtt:TlsCertificatePath`, `Mqtt:TlsCertificatePassword`) | unset | A PKCS #12 server certificate (with key) for the TLS listener instead of one from the Heimdall CA. Agents accept it only if pinned (`MqttTrustedBrokerCertificatesPem`) or issued by the Heimdall CA. |
| `MQTT_BACKEND_USERNAME`, `MQTT_BACKEND_PASSWORD` (`Mqtt:Username`, `Mqtt:Password`) | — | Ingestion client account on an **external** broker (`MQTT_EMBEDDED_BROKER=false`); without them it falls back to `heimdall_backend` / the agent key. Ignored with the embedded broker, which trusts its in-process client by a per-process secret. |
| `Mqtt:IngestionParallelism` | `0` (core count, 2..8) | Devices ingested at the same time; each device's messages stay in order. `1` = strictly sequential. |
| `Mqtt:IngestionLaneCapacity` | `256` | Pending messages per device before the oldest PLC block is dropped (system info and events are never dropped). |
| `Mqtt:CoalescePlcMemory` | `true` | A queued PLC block is replaced by a newer block of the same symbol. |
| `Mqtt:IngestionMaxPendingBytes` | `268435456` (256 MiB) | Payload bytes all device lanes may hold; beyond it (or beyond twice `IngestionLaneCapacity` system info / events in one lane) incoming messages are dropped and counted (`overflowed`). |
| `MQTT_MAX_PACKET_SIZE` (`Mqtt:MaxPacketSizeBytes`) | `4194304` (4 MiB) | Largest MQTT packet the embedded broker reads; a client announcing more is disconnected before the packet is buffered. |
| `Telemetry:QuarantineRetentionDays` | `14` | Retention of `malformed_telemetry_quarantine` records (hourly sweep); stored payloads are capped at 64 KiB. |
| `Ingestion:AutoRegistration:MaxPerMinute` | `30` | Client PCs created per minute for devices that report without being registered (organisation-less); `0` disables automatic registration. |
| `Ingestion:AutoRegistration:MaxUnassigned` | `500` | Organisation-less client PCs that may exist; beyond it unknown devices are refused (logged) until some are deleted or assigned to an organisation (`PUT /api/v1/ClientPc/{id}/organization`, system administrators; `docs/guide/EDGE_AGENT_GUIDE.md` section 4). |
| `Telemetry:HistoryRetentionDays` | `30` | Retention of the per-minute station history (`station_telemetry_minutes`). |
| `Telemetry:PlcMemory:KeepAliveSeconds` | `10` | An unchanged PLC block is still forwarded this often. |
| `Telemetry:Station:SourceStaleMissedReports` | `3` | A PLC source's station fields become no data after this many of its report intervals without a block (at least as many keep-alives; 60 s before its interval is known; at most 1 h). |
| `Telemetry:Station:SourceStaleSeconds` | unset | One fixed staleness window (seconds) for every PLC source instead. |
| `Analytics:Freshness:*`, `Analytics:TelemetryStaleSeconds` | 3 missed samples, 3 s .. 5 min | Station staleness rule (`StationFreshness.cs`). |
| `Lua:Scheduling:Enabled` | `true` | This instance runs scheduled Lua scripts (`LuaScheduleRunner`). Several instances may all run it: a due occurrence is claimed by exactly one (optimistic lease on `lua_script_schedules.version`). Run now and the endpoints work either way. |
| `Lua:Scheduling:TickSeconds` | `15` | Scheduling round interval. |
| `Lua:Scheduling:DefaultTimeZone` | `UTC` | IANA zone of schedules saved without one when the script has no organisation or its organisation chose no time zone (the organisation's zone, set on the organisation, comes first). |
| `ClientPc:MetricHistoryRetentionDays` | `30` | Days of per-minute client PC metric history (`client_pc_metric_minutes`: CPU, memory, free disk) kept; swept hourly. |
| `AgentCommands:RetentionDays` | `90` | Agent commands (`queued_agent_commands`) kept after they left the queue: a delivered or expired-and-dropped command is deleted this many days after it was queued and delivered, a command no agent fetched (dead PC) once it has been expired this long; never-delivered commands without an expiry stay. Swept hourly (`RetentionSweeper`). Positive whole numbers only; otherwise the default. |
| `AgentEvents:RetentionDays` | `90` | Agent events (`agent_events`: lifecycle, command outcomes, clock, crashes, extension events) older than this are deleted by the hourly `RetentionSweeper`. Positive whole numbers only; otherwise the default. |
| `Audit:RetentionDays` | `365` | Audit rows (`audit_logs`) older than this are deleted by the hourly `RetentionSweeper`, the only writer the append-only trigger lets delete them (security doc section 7). Keep at least 365 for automotive audits. Positive whole numbers only; otherwise the default. |
| `Lua:Scheduling:MinIntervalSeconds` | `60` | Shortest fixed interval. |
| `Lua:Scheduling:DefaultTimeoutSeconds`, `MaxTimeoutSeconds` | `30`, `300` | Time budget of one scheduled run (the sandbox's `MaxExecutionTime` for that run) and its upper bound. |
| `Lua:Scheduling:MaxConcurrentRuns` | `4` | Scheduled runs one instance executes at the same time; further due schedules wait for the next round. |
| `Lua:Scheduling:MissedRunGraceSeconds` | `90` (at least 2 ticks) | An occurrence noticed later than this is *missed* and handled by the schedule's policy (Skip: one Skipped run is recorded; RunOnce: it runs once). |
| `Lua:Scheduling:MaxRunsPerScript`, `RunRetentionDays` | `200`, `30` | Run history kept per script and by age (`lua_script_runs`). |
| `Lua:Scheduling:InstanceId` | host:pid:random | Lease owner name of the instance. |
| `Lua:Scheduling:SlaCheckIntervalSeconds` | `300` | Interval of the `SlaPreventiveCheck` Lua scripts, run by the same runner (`0` = never; `POST /api/v1/lua/sla/evaluate` still runs them). With several instances one runs them per interval: the next due time is the `system_settings` row `LuaSlaPreventiveCheck`, advanced by a conditional update. Not shorter than `TickSeconds`; needs `Lua:Scheduling:Enabled`. |
| `RateLimiting:Enabled` (`RateLimiting__Enabled`) | `true` | Master switch of every limit below (the backend test host sets `false`). All limits are fixed windows: at most `PermitLimit` per `WindowSeconds`, answered with HTTP 429, `Retry-After` and `ApiError` `RateLimited`. |
| `RateLimiting:Anonymous:PermitLimit`, `:WindowSeconds` | `300`, `60` | Per caller on the endpoints without a user session: trust bundle, CRL, OCSP, the Copia and task tracker webhooks, the kiosk station view. Also the limit of an unidentified caller on the report endpoints. |
| `RateLimiting:Auth:PermitLimit`, `:WindowSeconds` | `60`, `60` | Per caller on credential and enrolment routes: `CertificateManagement/issue` and `generate`, automation API key create / verify, `Auth/session/evict`; `pki/workstation-identity` for callers without the BFF service key. |
| `RateLimiting:WorkstationIdentity:PermitLimit`, `:WindowSeconds` | `1200`, `60` | `pki/workstation-identity` calls the BFF relays with its service key, per forwarded client address (the request names no kiosk: the certificate or client PC id is in the body). Sized for many kiosks behind one address (an OT NAT, a plant proxy), each of which asks about once a minute (the BFF's identity cache); one kiosk is held to `Reporters:KioskIdentity` and refused lookups of an address to `Reporters:KioskStationMiss`. |
| `RateLimiting:Reports:PermitLimit`, `:WindowSeconds` | `600`, `60` | Per identified caller (agent, kiosk, user) on the HTTP report endpoints: crash telemetry, recipe change events, machine-raised tickets, kiosk tickets. |
| `RateLimiting:Reporters:Mqtt:PermitLimit`, `:WindowSeconds` | `2000`, `10` | MQTT messages of one device (all channels; 200 a second sustained). Messages over the limit are dropped before they are queued and counted (`rateLimited` of `GET /api/v1/admin/mqtt-ingestion`). |
| `RateLimiting:Reporters:CrashReport:*` | `30`, `60` | Crash reports of one machine identifier (the report's, whatever connection delivers it). |
| `RateLimiting:Reporters:RecipeChange:*` | `120`, `60` | Recipe change events of one machine identifier. |
| `RateLimiting:Reporters:KioskTicket:*` | `30`, `60` | Tickets one kiosk workstation raises. |
| `RateLimiting:Reporters:MachineTicket:*` | `60`, `60` | Machine-raised tickets for one station. |
| `RateLimiting:Reporters:KioskIdentity:*` | `30`, `60` | `pki/workstation-identity` lookups of one kiosk (its client PC id, or its certificate). |
| `RateLimiting:Reporters:KioskStationMiss:*` | `60`, `60` | Refused kiosk lookups of one client address: station lookups (`terminal/stations/{key}`: 401 unknown workstation or invalid certificate, 403 station not bound) and workstation-identity lookups that answer `valid: false` (unknown client PC, certificate invalid or not mapped). Past it that address gets 429 instead of the refusal until the window ends; answered lookups are not counted and keep working. The station view's HTTP limit is per claimed workstation, so this is what stops one address from trying station keys or workstation ids by claiming a new workstation each time. Counted only when the BFF is a trusted proxy and forwarded the client address. |
| `RateLimiting:LogIntervalSeconds` | `60` | A throttled caller or reporter is logged once (warning), then summarised at most this often. |
| `RateLimiting:TrustedProxies` (`RateLimiting__TrustedProxies__0`, ...) | empty (`docker-compose.prod.yml` / `docker-compose.staging.yml`: the frontend container's fixed address) | Addresses or CIDR ranges of reverse proxies (the BFF host, a load balancer) whose `X-Forwarded-For` gives the client address (right-most entry that is not itself a trusted proxy). Empty: the socket address is the client, so everything a proxy forwards without credentials shares the proxy's bucket. The BFF appends the address of the socket each request arrived on to `X-Forwarded-For` (keeping a received chain to its left), so **the list must name the BFF host**, and a reverse proxy in front of the BFF as well (by the address the BFF sees it under); a client-invented header then never becomes the right-most untrusted entry. **Kiosk calls**: a request with the BFF service key is counted per kiosk it names (`kiosk:cert:` / `kiosk:pc:` / `kiosk:device:`); one that names none (`pki/workstation-identity`, kiosk tickets, BFF-relayed machine tickets: the workstation is in the body) is counted by the forwarded client address (`ip:<address>`, the bucket and limits that address has without the BFF) when the BFF is listed here and forwarded one. If the BFF is not listed, or forwarded nothing, such a call is not limited at the HTTP level (the BFF's own address would be one bucket for every kiosk) and only the reporter limits apply. List only addresses that are proxies: anything else in a trusted range can pick its own bucket with a forged header, which is why there is no default range in code. The shipped production and staging compose files give the frontend container a fixed address on the compose network (`HEIMDALL_BFF_ADDRESS`, default `172.30.241.10` / `172.30.242.10`; subnet `HEIMDALL_NET_SUBNET`, dynamic range `HEIMDALL_NET_DYNAMIC_RANGE`) and set it as `RateLimiting__TrustedProxies__0`; `HEIMDALL_REVERSE_PROXY_ADDRESS` (address or CIDR, empty by default) becomes entry `1`. The development compose file and `just` set nothing. **The same list decides whose `X-Forwarded-Proto` / `X-Forwarded-Host` are believed** for the backend's own origin in the cross-site request guard (API reference 1.1): when a TLS-terminating reverse proxy routes `/api/v1/` or `/hubs/` to the backend (the browser calling it directly), list that proxy (`HEIMDALL_REVERSE_PROXY_ADDRESS`, the address the backend sees it under) and have it set `X-Forwarded-For`, `X-Forwarded-Proto` and `X-Forwarded-Host` (production guide 4.4), or cookie requests from the web app are refused (403 `CrossSiteRequestRejected`) and every direct caller shares the proxy's rate-limit bucket. |
| `Logging:LogLevel:*`, `Logging:File:*` | — | Console / file log levels and rotation; runtime overrides through `GET/POST /api/v1/admin/logging`. |
| `HEIMDALL_AUTOMATION_API_KEYS` | — | **Removed.** Start-up warns if still set; use database-backed automation keys (`/api/v1/automation-api-keys`). |

Monitoring endpoints (system administrators): `GET /api/v1/admin/mqtt-ingestion` (ingestion backlog and
counters), `GET /api/v1/admin/rate-limits` (limits in force and who is being throttled), `GET /api/v1/admin/logging`.

Who a rate limit counts (`RateLimitCaller`): a valid agent key counts the device named in
`X-Heimdall-Machine-Identifier`, else the agent's address; a valid BFF service key counts the kiosk the BFF forwards
(workstation certificate header, `clientPcId` query value or machine identifier header) and is not limited when the
request names none (the reporter limits `KioskTicket` / `MachineTicket` then apply inside the endpoint); a session
counts the user; anything else counts the client address (IPv6 per /64). Identifiers a caller claims are believed
only together with a valid key. Metric: counter `heimdall.rate_limit.rejections` (meter `Heimdall.RateLimiting`, tag
`scope`).

## 3. Frontend / BFF (`src/frontend/web`)

| Variable | Default | Purpose |
| --- | --- | --- |
| `NODE_ENV` | — | `production` disables every dev path (SSO simulation, kiosk dev bypass, dev mocks) regardless of other flags. A production `nuxi build` does not contain them at all (section 0). |
| `DATABASE_URL` | — | PostgreSQL for the auth schema (Better-Auth, Drizzle; runtime role `nuxt_frontend`). |
| `BETTER_AUTH_URL` | dev: `http://localhost:3000` | Public origin of the web app (`https://heimdall.plant.example`). **Required with `NODE_ENV=production`**: the BFF refuses to start without it, with a non-http(s) or a localhost / loopback URL, and both release compose files require it (security review r9 S1). Better-Auth trusts only this origin for sign-in requests with cookies, sets the `__Secure-` session cookie only for an https origin and builds SSO redirect URIs from it. Also an allowed origin of the BFF's cross-site request guard (`SECURITY_AND_COMPLIANCE.md` 12.1). In production it must be `https:` unless `HEIMDALL_ALLOW_HTTP_ORIGIN=true` (security review r10 B-8). |
| `BETTER_AUTH_TRUSTED_ORIGINS` | — | Optional, read by Better-Auth itself: further origins (comma-separated) it trusts besides `BETTER_AUTH_URL`. Outside production the local dev servers (`localhost` / `127.0.0.1` on 3000 and 5099) are trusted too (`trustedOrigins` in `server/utils/auth.ts`). With `NODE_ENV=production` the BFF refuses to start when an entry is a pattern (`*`, `https://*.example.com`), not an absolute http(s) origin, or plain `http:` without `HEIMDALL_ALLOW_HTTP_ORIGIN=true`. |
| `HEIMDALL_ALLOW_HTTP_ORIGIN` | off | `true` allows a plain `http:` `BETTER_AUTH_URL` and trusted origins in production: the session cookie then has no `Secure` flag and travels in clear text. Only for an isolated plant network without TLS. |
| `ALLOWED_ORIGINS` (frontend) | — | Optional, the backend's variable (section 1): origins besides the web app's own that may send unsafe cookie requests to the BFF's own routes. Needed only when the UI is served from another origin than the one it calls. |
| `BACKEND_API_URL` | `http://localhost:5099` | Backend base URL the BFF calls (`server/utils/backendBaseUrl.ts`). |
| `BACKEND_FETCH_TIMEOUT_MS` | `10000` | Default timeout of BFF → backend calls (machine import uses 120 s); a timeout answers 504. |
| `SIGNALR_HUB_URL` | dev: `http://localhost:5099/hubs/maintenance`, prod: `/hubs/maintenance` | Hub URL the browser connects to; keep it same-origin in production. |
| `HEIMDALL_ENABLE_DEV` | `false` | **Dev builds only** (section 0). Dev features in the BFF (SSO simulation, kiosk dev bypass, dev routes, the bootstrap administrator `admin@heimdall.dev`). Only the exact value `true` turns them on; unset is off whatever `NODE_ENV` says. The SSO simulation and the kiosk dev bypass are never active with `NODE_ENV=production`. |
| `HEIMDALL_TERMINAL_DEV_BYPASS` | on with `HEIMDALL_ENABLE_DEV` | **Dev builds only**. `false` keeps the kiosk terminal's dev auth bypass off while the other dev features stay on. |
| `NUXT_PUBLIC_ENABLE_DEV_FEATURES` | — | Runtime-config override of the client's dev-feature flag; has no effect in a production build. |
| `HEIMDALL_ENABLE_DEBUG` / `HEIMDALL_DEBUG` | `false` | **Dev builds only** (section 0). Debug UI: diagnostic snapshot panel, raw-stream delta option, alert-rule sandbox (also with dev features), persona simulation (also with dev features). |
| `NUXT_PUBLIC_ENABLE_DEBUG_FEATURES` | — | Runtime-config override of the client's debug-feature flag; has no effect in a production build. |
| `HEIMDALL_ENABLE_SIMULATION` | on with dev features | **Dev builds only**. Simulator control panel, `/api/simulator/*` proxy, claims evaluation sandbox. |
| `HEIMDALL_MODULE_PRESET`, `HEIMDALL_MODULE_TICKETING`, `HEIMDALL_MODULE_INVENTORY`, `HEIMDALL_MODULE_TELEMETRY`, `HEIMDALL_MODULES`, `HEIMDALL_DISABLED_MODULES` | preset `all` | Module toggles: preset (`all`, `telemetry-ticketing`, `ticketing-only`, `telemetry-only`, `core-only`), single switches or lists. The backend reads the same variables and enforces them on `/api/v1` (section 2): give both the same values. |
| `HEIMDALL_TERMINAL_TOKENS` | — | Kiosk tokens, comma separated, each bound to its workstation: `<token>@<clientPcId>` (stations from the backend) or `<token>@<clientPcId>:<station>\|<station>`; `clientPcId` is the client PC's id in Heimdall (a GUID; the log names an entry with anything else, which the backend refuses). Unbound entries are ignored. |
| `HEIMDALL_TRUST_CLIENT_CERT_HEADER`, `HEIMDALL_CLIENT_CERT_HEADER`, `HEIMDALL_TRUSTED_PROXIES` | off, `X-Client-Cert`, — | Kiosk client-certificate authentication behind a TLS-terminating proxy: trust the forwarded certificate header only from the listed proxy IPs / IPv4 CIDRs. The BFF's cross-site request guard believes `X-Forwarded-Host` / `X-Forwarded-Proto` (its own origin) only from these addresses too, and the `/api/v1` / `/hubs` pass-through forwards them to the backend from these addresses only (else the connection's own scheme and `Host`): behind a TLS proxy, list it here so the backend's own origin is the https one. A malformed entry (`10.0.5.0/`, a prefix that is not 0-32 in digits) is ignored and logged, never widened. The sign-in rate limits and Identity Studio's IP allow-list take the client address from the socket, or from the right-most `X-Forwarded-For` entry that is not a listed proxy when the socket peer is one: list your reverse proxy here, or every client behind it counts as the proxy's address. |
| `HEIMDALL_REMOTE_DESKTOP_GATEWAY` | off | Enable the authenticated noVNC relay (`/api/remote-desktop/{controllerId}`). Read at run time by the BFF, which also hands it to the browser with each page (`runtimeConfig.public.remoteDesktopGateway`, `server/plugins/remoteDesktopRuntimeConfig.ts`), so the web UI uses the relay exactly when it is on; no rebuild and no `NUXT_PUBLIC_*` variable needed. `docker-compose.prod.yml` / `.staging.yml` pass it and the other `HEIMDALL_REMOTE_DESKTOP_*` settings from `.env`. |
| `HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS` | — | Where the relay may connect: comma-separated host names, IP addresses and IPv4 CIDRs (a malformed entry is ignored and logged at start-up). Unset: only to the controller's own reported address (IP address or host name). Set: only to listed hosts and addresses in listed networks. Loopback, link-local and the BFF host's own addresses only when an entry names them exactly (`127.0.0.1`, not `127.0.0.0/8`). The dev stack sets `127.0.0.1` (`.env.dev`). |
| `HEIMDALL_REMOTE_DESKTOP_DEFAULT_HOST` | `127.0.0.1` | Host used when a controller's VNC endpoint has none; relayed to only when the allow-list names it. |
| `HEIMDALL_REMOTE_DESKTOP_IDLE_MINUTES` | `15` | A relay that carries no frame in either direction for this long is closed (a controller that lost power sends nothing). The viewer's socket is also pinged every 30 s; two missed pongs end the relay. |
| `HEIMDALL_REMOTE_DESKTOP_MAX_SESSION_MINUTES` | `480` | Longest a relay stays open. Independently of it, an open relay is authorized again every minute (session, `RemoteExecution`, controller visibility, unchanged endpoint) and closed when that fails. |
| `AZURE_AD_CLIENT_ID`, `AZURE_AD_CLIENT_SECRET`, `AZURE_AD_TENANT_ID` (aliases `MICROSOFT_ENTRA_ID_*`, `AZURE_*`) | — | Entra ID single sign-on. The release compose files pass the `AZURE_AD_*` and `MICROSOFT_ENTRA_ID_*` names to the frontend container, not the bare `AZURE_*` aliases. |
| `HEIMDALL_DIRECTORY_MAPPING_API_KEY` | — | Automation API key (`hmd_auto_…`, scope `security_groups:evaluate`) the frontend uses to map the directory groups of a new single-tenant Entra ID account to its role and organisations at its first sign-in (`docs/guide/ADMIN_GUIDE.md` section 4). Unset: such accounts start as `user`. |
| `GITHUB_CLIENT_ID/SECRET`, `GOOGLE_CLIENT_ID/SECRET` | — | Optional social sign-in providers. |
| `STUDIO_BASE_PATH`, `STUDIO_ALLOWED_IPS` | `/admin/studio`, — | Identity Studio path and IP allow-list. The allow-list is matched on the socket peer, or on the client a proxy in `HEIMDALL_TRUSTED_PROXIES` forwarded; a client's own `X-Forwarded-For` is ignored. Studio admits platform administrators signed in to Heimdall only (`SECURITY_AND_COMPLIANCE.md` 13.1). |
| `HEIMDALL_NUXT_DEVTOOLS` | off | Nuxt DevTools in development (opt-in: they grow the dev server's memory). |
| `TEST_DATABASE_URL` | — | Unit tests only: a real database to use instead of the per-file PGlite one. |

## 4. Edge agent (`src/agent/Heimdall.Agent.Daemon`)

Most agent settings live in `agent.json` (`%ProgramData%\Heimdall\agent.json` on Windows,
`/var/lib/heimdall-agent/config/agent.json` in the Linux package); PLC drivers in its `PlcDrivers` section
(example: `packaging/agent/plc-drivers.example.json`; every setting in
`docs/architecture/EDGE_AGENT_AND_PROTOCOLS.md` section 7). An OPC UA driver trusts the server
certificates and CAs of its own `OpcUa.TrustedServerCertificatesPem`; `OpcUa.TrustAgentCaCertificates`
(default `false`) adds the agent's `TrustedCaCertificatesPem` to that driver's trust list. A
CA-issued server certificate must name the host of the driver's `Endpoint` (with `Sign` / `SignAndEncrypt`;
a certificate listed itself is accepted whatever host it names). The connection and trust settings of `agent.json`
(`BackendUrl`, `ServerPublicKey`, `MqttUseTls`, `AuthType` with `ClientCertificatePath` / `ClientCertificateKeyPath` /
`ClientCertificatePassword` / `ClientCertificateThumbprint`, `MqttClientCertificatePem`, `MqttTlsPort`,
`TrustedCaCertificatesPem`) are explained in
`docs/guide/EDGE_AGENT_GUIDE.md` section 4. Environment variables the agent reads:

| Variable | Default | Purpose |
| --- | --- | --- |
| `MQTT_BROKER_HOST` | the host of `BackendUrl`, else `127.0.0.1` | Broker the agent connects to: the backend's embedded broker (the backend's own `MQTT_BROKER_*` in section 2 are its ingestion client, a different thing). |
| `MQTT_BROKER_PORT` | `1883`; `8883` with TLS | Broker port, used only together with `MQTT_BROKER_HOST` (with the `BackendUrl` host the agent takes the default). |
| `MQTT_USE_TLS` | `MqttUseTls` in `agent.json` (`false`) | TLS to the broker (`true` / `false`, `1` / `0`, `yes` / `no`; overrides `MqttUseTls`). The broker certificate is checked against `TrustedCaCertificatesPem` (host name and chain), else the OS trust store. `AuthType` `HeimdallCert` / `UserCert` with a client certificate always uses TLS. |
| `MQTT_TLS_PORT` (agent) | `MqttTlsPort` in `agent.json` (`8883`) | Broker port for connections with a client certificate (the device certificate, or `AuthType` `HeimdallCert` / `UserCert`). Without it: `MQTT_BROKER_PORT` when `MQTT_USE_TLS` is on, else 8883. |
| `BACKEND_URL`, `Backend__Url` | — | The backend's HTTP API for the agent (`BackendUrl` in `agent.json`, default `http://localhost:5001`). **Required for crash reports and recipe change events**, which the agent POSTs there (`/api/v1/DiagnosticSnapshot/crash-telemetry`, `recipe-changed`; signed with the device certificate's key once it has one, else with the agent key), not over MQTT: set the address and port the controller reaches the backend's HTTP listener on: the reverse proxy's origin, which routes `/api/v1/` to the backend, or port 5001 of the compose files, which they publish on the host's loopback unless `BACKEND_HTTP_BIND=0.0.0.0`. The variable (`Backend__Url` wins over `BACKEND_URL`) fills in `BackendUrl` only while `agent.json` still carries the default; a value in `agent.json` wins. Also the broker host when `MQTT_BROKER_HOST` is unset. |
| `HEIMDALL_AGENT_KEY` | — | See section 1. |
| `HEIMDALL_DEV_MQTT_RENEW_NOW` | — | Dev builds of the agent only (absent from release builds): `1` makes the MQTT device certificate due for renewal at once, to exercise the renewal without waiting. |
| `AGENT_URLS` | `http://127.0.0.1:5998` | Local API / dashboard listen address. Non-loopback bindings are logged. |
| `AGENT_ALLOWED_HOSTS` | — | Further host names (comma- or semicolon-separated) the local API answers to. It answers only requests whose `Host` is an IP address, `localhost`, the machine's name or a host name of `AGENT_URLS` (400 otherwise), so a web page cannot read it through DNS rebinding; list the DNS names you use to reach a widened binding (`http://0.0.0.0:5998`). |
| `HEIMDALL_LOCAL_API_KEY` | generated `<state>/local-api.key` | `X-Heimdall-Local-Key` required for local API writes and the diagnostic dump (dev builds). |
| `HEIMDALL_EXTENSION_KEY` | generated `<state>/extension-api.key` | Key of the local extension API, required of every caller (`X-Extension-Key` / Bearer), loopback ones too; `ExtensionApiKey` in `agent.json` takes precedence. Passed to process plugins that declare `localapi`. |
| `HEIMDALL_MASTER_PUBLIC_KEY` | — | Not a command-trust setting: commands are verified only against `ServerPublicKey` in `agent.json`, and an agent without it rejects every command. Read only by the plugin dev-mode check of legacy single-signed manifests (dev builds only), as the key to fall back to when `ServerPublicKey` is empty (`docs/architecture/EDGE_AGENT_AND_PROTOCOLS.md` section 8). |
| `HEIMDALL_CONFIG_DIR` | `%ProgramData%\Heimdall` / `/etc/heimdall` (the Linux package's unit sets `/var/lib/heimdall-agent/config`) | Directory of `agent.json` and its `.bak`; the agent must be able to write it (it rewrites `agent.json` on `UPDATE_CONFIG`, trust bundles, plugin settings and local API changes). When it differs from the default and holds no configuration yet, the `agent.json` at the default location is adopted once (copied). |
| `HEIMDALL_STATE_DIR` | `%ProgramData%\Heimdall\state` / `/var/lib/heimdall` | Identity, session markers, crash records, `local-api.key`, `spool.key`, `command-nonces.json`, OPC UA PKI. Back it up; exclude it from write filters (`Set-HeimdallUwfExclusions.ps1`). |
| `HEIMDALL_SPOOL_DIR` | `<install dir>/telemetry_spool` (writable fallbacks) | Offline spool (AES-256-GCM encrypted unless `SpoolEncryptionMode: Plaintext`). |
| `DOTNET_ENVIRONMENT` | `Production` (also when unset; the packaged Linux unit sets it) | The agent host's environment (`ASPNETCORE_ENVIRONMENT` wins when both are set). It gates only the dev features of dev builds: `Development` turns them on unless `HEIMDALL_ENABLE_DEV` says otherwise, `Production` refuses them. It relaxes no security check: OPC UA, PubSub, plugin and command rules follow `Environment` in `agent.json` (below). |
| `HEIMDALL_ENABLE_DEV`, `HEIMDALL_ENABLE_DEBUG` (or `HEIMDALL_DEBUG`) | `false` | **Dev builds only** (section 0). Dev features (ADS / OPC UA simulation servers, ADS toggle) and debug features (`GET /api/diagnostics/dump`, the `DIAGNOSTIC_DUMP` command, live OPC UA node values in `/api/status`); dev features stay off in the Production environment. |
| `HEIMDALL_AGENT_VERSION` | the agent assembly's version | Version the agent reports in crash records and `GET /api/v1/agent/status`. |
| `HEIMDALL_CUSTOM_DRIVER_GROUPS` | — | Extra hardware driver grouping patterns for inventory. |
| `HEIMDALL_TERMINAL_TOKEN`, `HEIMDALL_WEB_URL`, `HEIMDALL_STATION_ID` | — | Kiosk browser plugin fallbacks for `token`, `baseUrl`, `stationId` (same variables as the tray script). The token is read only with capability `secret:terminal-token`, and from the agent's own environment: set it machine-wide and restart the `HeimdallAgent` service (the tray hands the window over without a token of its own; a token only in the logged-on operator's environment is not used). |
| `HEIMDALL_TEST_CHROME` | — | Tests only: browser executable for `KioskBrowserRealChromeTests`. |

Logging (`appsettings.json` next to the binary, or environment variables such as `Logging__EventLog__LogLevel__Default`):

| Setting | Default | Purpose |
| --- | --- | --- |
| `Logging:LogLevel:Default` (and per category) | `Information` | Console, and the systemd journal under systemd (systemd format: `journalctl -u heimdall-agent -p warning` filters by priority). |
| `Logging:EventLog:LogLevel:Default` (and per category) | `Warning` | Windows service only: the Application event log, source `Heimdall Agent` (registered by `install-service.ps1` and the MSI). The global `Logging:LogLevel` does not lower it. Event IDs: the call's own, else a fixed ID per category (1000-60999). Interactive runs write no Event Log entries. |

`Environment` in `agent.json` (default `Production`; `Staging`, `Development` and `Test` are the other values, and
anything else is treated as `Production` and reported under `diagnostics.configuration.issues`) is the agent's own
security environment, separate from `DOTNET_ENVIRONMENT`. Outside `Production` the agent relaxes:

- OPC UA drivers may use security policy `None`, and OPC UA PubSub drivers an unsecured `opc.udp://` or `mqtt://`
  transport, without `AllowUnsecured: true` (in `Production` such a driver is refused without it);
- in dev builds only, plugin dev mode (unsigned, single-signed or legacy-signed plugin bundles installed and run as
  sandboxed): in `Development` and `Test`, and in `Staging` with the local `AllowUnsignedPlugins` switch (default
  `false`; `agent.json` only, a remote update cannot turn it on). Release builds have no dev mode and ignore the
  switch, as `Production` does (logged at start); `docs/architecture/EDGE_AGENT_AND_PROTOCOLS.md` section 8.2;
- in dev builds only, `AllowUnsignedCommands` takes effect (release builds ignore it in every environment).

A signed remote configuration update cannot move an agent out of `Production`; change it locally in `agent.json`.

Plugin settings in `agent.json` (details: `docs/architecture/AGENT_PLUGINS.md`): `Plugins.<id>.Enabled` /
`.Configuration` (per-plugin, schema-validated; built-ins such as `heimdall.kiosk-browser` are off by default),
`AllowedPluginCapabilities` (default `network, network.loopback, fs.read, fs.write, plc.read, localapi, display,
process, secret:terminal-token`; a remote update cannot widen it; a Lua plugin's file scope needs its own scoped entry
such as `fs.read:/var/lib/recipes`, which neither `*` nor the unscoped entries provide), `PluginRestartBackoffSeconds` (2),
`PluginRestartBackoffMaxSeconds` (300), `PluginMaxConsecutiveFailures` (0 = never give up). The kiosk browser plugin
accepts a `browserPath` only at the standard Edge / Chrome / Chromium locations, `extraArguments` only from an
allow-list and a `userDataDir` only inside its data directory (`<state>/plugins/heimdall.kiosk-browser/data`); any
other value stops it with a configuration problem (`docs/architecture/AGENT_PLUGINS.md` section 6).

MQTT broker TLS (`MqttUseTls` / `MQTT_USE_TLS`): the broker's certificate must match the host name and be issued by a
Heimdall CA of `TrustedCaCertificatesPem` (the backend's bundle marks them with `Heimdall-Trust-Source` lines; a bundle
without the marks accepts any of its CAs and the agent logs a warning until the backend's bundle is pushed), or, with
`MqttTrustedBrokerCertificatesPem` (default empty; a trust anchor: `agent.json` or a system administrator's update),
be or chain to one of those certificates instead: for a broker whose certificate an enterprise or public CA issued.
Without a bundle the operating system's trust store decides.

`AllowUnconfinedPlugins` (default `false`; `agent.json` only, a remote update cannot turn it on): run process plugins whose declared OS confinement this host cannot apply (Linux agent not running as root, Windows plugins that need more than a Job object) and plugins that declare `Confinement.Level: none`. Without it such plugins are not installed or started. A development agent that runs as an ordinary user needs it to run process plugins. On Linux only an agent running as
root confines plugins (as the system account `heimdall-plugin`, which `install-service.sh` and the Arch package's
`sysusers.d` entry create; without it confinement is refused): the tarball install runs the agent as `heimdall-agent`
and refuses confined plugins unless this switch runs them unconfined; the Arch package's root unit
(`deployment/agent/heimdall-agent.service`) confines them.

## 5. Fleet simulator (`simulators/fleet`)

| Variable | Default | Purpose |
| --- | --- | --- |
| `MQTT_BROKER` (`host:port`), else `MQTT_BROKER_HOST`, `MQTT_BROKER_PORT` | `127.0.0.1`, `1883` | Broker the simulated agents publish to. |
| `HEIMDALL_AGENT_KEY` | — | Sent as MQTT password (user name `heimdall_agent:{machineIdentifier}`) and `X-Heimdall-Agent-Key`. |
| `BACKEND_API_URL`, `HEIMDALL_SIM_API_TOKEN`, `SIM_ALLOW_REMOTE_BACKEND` | `http://127.0.0.1:5099`, —, off | REST target for plant activity (tickets, spare parts); non-local backends need the explicit switch. |
| `SIM_DATASET` | `enterprise` | Dataset (`enterprise`, `demo`). |
| `SIM_ACTIVITY`, `SIM_INCIDENT_RATE`, `SIM_STATION_INTERVAL` | on, `0.05`, `2.0` s | Plant activity on/off, failures per station-hour, station sample interval. |
| `SIM_CLEANUP_TICKETS` | on | Auto-close machine-raised tickets a previous run left open. |
| `SIM_LIFECYCLE`, `SIM_LIFECYCLE_STATE` | on, — | Agent lifecycle reports per simulated IPC and where their session markers live. |
| `HTTP_PORT` | `5055` | Control API. |

`--client <hostname>` simulates one controller of the dataset (case-insensitive). A hostname the dataset does not
have is refused (exit code 2): the backend would register it as a new client PC that no dataset has. Only
`--allow-unknown-client` simulates such an IPC on purpose (`HW-<hostname>`, no stations).
`simulators/fleet/docker-compose.yml` runs one container per IPC of the enterprise dataset's line 01.

## 6. Developer tooling

| Variable | Purpose |
| --- | --- |
| `HEIMDALL_LOG_MAX_MB`, `HEIMDALL_LOG_BACKUPS`, `HEIMDALL_LOG_MAX_AGE_DAYS` | Rotation of the dev logs in `.logs/` (`tools/logpipe.py`; defaults 10 MB, 3 backups). |
| `E2E_BASE_URL`, `E2E_SSO_EMAIL`, `E2E_STORAGE_STATE`, `E2E_ALLOW_MUTATIONS`, `E2E_TERMINAL_TOKEN`, `E2E_START_SERVER`, `PLAYWRIGHT_CHROME_PATH` | Playwright e2e (`just test-e2e`): target, sign-in user, stored session, opt-in for suites that change PKI / MFA / AD state, kiosk token, start a server, system Chrome. |
| `HEIMDALL_TEST_POSTGRES`, `HEIMDALL_TEST_OPCUA`, `HEIMDALL_TEST_OPCUA_CONTAINER`, `HEIMDALL_TEST_OPCUA_PUBSUB_MULTICAST` | Gated backend / agent integration tests (throwaway PostgreSQL, OPC UA `opc-plc` container, UDP multicast). |
| `OLD_PG_MAJOR`, `PG_UPGRADE_BACKUP_DIR`, `PG_UPGRADE_COMPARE_TABLES` | `just prod-pg-upgrade` (`tools/prod_pg_upgrade.sh`); the last is how many of the largest tables have their row counts compared after the restore (default 10). |
| `SKIP_BACKUP` | `just db-rebuild` (`tools/db_rebuild.py`): `1` drops the dev database without the `pg_dump` backup to `.backups/`. |
| `HEIMDALL_PG_CONTAINER`, `HEIMDALL_PG_HOST`, `HEIMDALL_PG_PORT`, `HEIMDALL_PID_DIR` | `just db-rebuild` against another postgres container (defaults `postgres_heimdall`, `127.0.0.1`, `5432`, `/tmp/heimdall_dev_pids`), for testing it on a throwaway `postgres:18`; `just db-seed` and `just demo-seed` honour `HEIMDALL_PG_CONTAINER`. The database is always `heimdall_dev_db`. |
