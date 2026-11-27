# Heimdall Production & Staging Operations Guide

This guide details how to manage, deploy, and operate the Heimdall Industrial OT Platform in **Staging** and **Production** environments using the `just` command runner, documents the recommended **filesystem installation directory structure**, and provides an exhaustive reference for all **required configuration variables**.

---

## 1. Overview & Architecture Matrix

Heimdall supports three primary lifecycle environments:

| Environment | Dev Features (`HEIMDALL_ENABLE_DEV`) | Debug Features (`HEIMDALL_ENABLE_DEBUG`) | Database Name | Auth / Encryption Keys | Primary Purpose |
| :--- | :--- | :--- | :--- | :--- | :--- |
| **Development** | `true` (Enabled) | `true` (Enabled) | `heimdall_dev_db` | Standard Dev Keys | Rapid local iteration with Vite HMR, Swagger UI, simulated AD OUs, and dev personas. |
| **Staging** | **`false` (Disabled)** | **`true` (Enabled)** | `heimdall_staging_db` | Non-Default Entropy | Mirror production security & architecture; full enterprise seed data; verbose diagnostics & inspection enabled. |
| **Production** | **`false` (Disabled)** | **`false` (Disabled)** | `heimdall_db` | Cryptographic Entropy | Live plant floor operation; zero mock bypasses; strict zero-trust authentication; production telemetry ingestion. |

Dev and debug features are compiled only into dev builds ([Configuration Reference](CONFIGURATION_REFERENCE.md#0-build-time-dev-features)). Production images are release builds: they contain neither, and ignore both switches with a start-up warning. Staging images are built as dev-feature builds (Docker build args `HEIMDALL_DEV_FEATURES=true` / `HEIMDALL_DEV_BUILD=true` in `docker-compose.staging.yml`) so the debug features can run there, with the dev features switched off; they are therefore not the release artifacts.

---

## 2. Using `just` for Production & Staging Environments

Heimdall uses [just](https://github.com/casey/just) as its unified command orchestrator across development, testing, staging, and production.

### 2.1 Prerequisites

Ensure the target server or runner has the following packages:

- **`just`** (`1.50+`)
- **Docker Engine** (`24.0+`) & **Docker Compose v2** (`docker compose` plugin)
- **.NET 10 SDK** (for bare-metal/systemd agent deployments)
- **Bun** or **Node.js 20+** (if building frontend outside containers)

### 2.2 Production Commands Reference

| Command | Action | Description |
| :--- | :--- | :--- |
| `just prod-build` | `docker compose -f docker-compose.prod.yml build` | Compiles optimized container images for backend, frontend, and edge agent. |
| `just prod-up` | `docker compose -f docker-compose.prod.yml up -d` | Launches production PostgreSQL, Redis, ASP.NET Core backend, and Nuxt 4 frontend in detached mode. |
| `just prod-down` | `docker compose -f docker-compose.prod.yml down` | Gracefully stops all production services and disconnects container networks. |
| `just prod-restart` | `just prod-down && sleep 1 && just prod-up` | Safely restarts the entire production stack. |
| `just prod-status` | `docker compose -f docker-compose.prod.yml ps` | Displays healthcheck statuses, port mappings, and container uptimes. |
| `just prod-logs [svc]` | `docker compose -f docker-compose.prod.yml logs -f [svc]` | Streams production logs for `backend`, `frontend`, `postgres`, `redis`, or all services. |
| `just prod-frontend-db-role` | `infra/database/frontend-role.sh` in the postgres container | Creates or updates the web server's database role `nuxt_frontend` and grants it the `auth` tables again (idempotent), then starts the frontend. |

#### Step-by-Step Production Deployment

```bash
# 1. Switch to production configuration
cp .env.example /etc/heimdall/heimdall.env
# Edit secrets and passwords in /etc/heimdall/heimdall.env (see Section 4): the template's dev values are refused.
# Keep ASPNETCORE_ENVIRONMENT=Production (a release backend refuses Development).

# 2. Build production containers
just prod-build

# 3. Boot production stack
just prod-up

# 4. Verify container health
just prod-status

# 5. Tail application logs
just prod-logs backend
```

**The web server's database role.** The web server connects as `nuxt_frontend`, which may read and write the tables of
the `auth` schema and nothing else, not as the database superuser (`POSTGRES_USER`). Set `NUXT_FRONTEND_PASSWORD`
(`openssl rand -hex 32`); the compose file refuses to start without it. On a new data volume the postgres container
creates the role at its first start (`infra/database/frontend-role.sh`, an init script). Run
`just prod-frontend-db-role` (idempotent) in these cases:

- once on an **existing installation**: its volume was initialised before the role existed, and PostgreSQL runs init
  scripts only on an empty volume. Until then the frontend cannot sign in to the database (`password authentication
  failed for user "nuxt_frontend"`);
- after applying **Drizzle migrations** to the `auth` schema (first installation and every update that brings one):
  run them as `POSTGRES_USER`; tables a migration moves into `auth` from another schema get no grants by themselves;
- after changing `NUXT_FRONTEND_PASSWORD`, and after `just prod-pg-upgrade`.

---

### 2.3 Staging Commands Reference

The Staging environment provides an identical configuration to production with **dev features disabled**, but enables **diagnostic debug inspection** (dev-feature images, see section 1) and comes pre-seeded with the enterprise plant dataset (100 machines, 16 organizations, 56 edge IPCs, 550 spare parts).

| Command | Action | Description |
| :--- | :--- | :--- |
| `just staging-up` | `just db-staging-seed && docker compose --env-file .env.staging --env-file .env.staging.local -f docker-compose.staging.yml up -d` | Automatically verifies seed data and brings up the staging environment stack. Refuses to run without `.env.staging.local` (section 2.4). |
| `just staging-down` | `docker compose --env-file .env.staging --env-file .env.staging.local -f docker-compose.staging.yml down` | Stops the staging stack. |
| `just staging-restart` | `just staging-down && just staging-up` | Restarts the staging stack. |
| `just staging-seed` | Seeds `heimdall_staging_db` | Applies `seed_data/incremental_seed.sql` to populate 100 machines and enterprise seed data. |
| `just staging-status` | `docker compose ... -f docker-compose.staging.yml ps` (same env files) | Checks container status for staging. |
| `just test-staging` | `python3 tools/test_staging.py` | Executes the complete verification test suite under staging configuration (DB counts, dev gating, backend & frontend unit tests). |
| `just staging-logs` | `docker compose ... -f docker-compose.staging.yml logs -f` (same env files) | Streams staging logs. |

### 2.4 Staging secrets and the compromised former values

`.env.staging` is committed and holds **no secret values**. The secrets and passwords live in **`.env.staging.local`**
next to it (git-ignored, `.env.*.local`); `docker-compose.staging.yml` requires each of them (`${VAR:?}`) and has no
defaults, so the stack does not start without them:

```bash
# .env.staging.local: one value per line, each generated with: openssl rand -hex 32
BETTER_AUTH_SECRET=...
BETTER_AUTH_URL=https://staging.example.com   # the public origin of the web app (section 4.4)
HEIMDALL_ENCRYPTION_KEY=...
HEIMDALL_AGENT_KEY=...
POSTGRES_PASSWORD=...
REDIS_PASSWORD=...
EF_ADMIN_PASSWORD=...
DOTNET_BACKEND_PASSWORD=...
NUXT_FRONTEND_PASSWORD=...
DRIZZLE_ADMIN_PASSWORD=...
```

Postgres and Redis are **not published** on the host in staging or production: they are reachable on the compose
network only. For operations, `docker compose exec postgres psql -U postgres` works without a published port; when a
host port is needed, add `-f docker-compose.staging.db-ports.yml`, which publishes both on `127.0.0.1` only (reach it
from another machine through an SSH tunnel).

> [!CAUTION]
> **Compromised values (security review r9 S2, 2026-11-26).** Until 2026-11-26 `.env.staging` and the defaults of
> `docker-compose.staging.yml` carried `BETTER_AUTH_SECRET=heimdall_staging_auth_secret_minimum_32_characters_long!`,
> `HEIMDALL_ENCRYPTION_KEY=Heimdall_AES256_GCM_Staging_Key_2026_Secure32B!`,
> `HEIMDALL_AGENT_KEY=heimdall-staging-agent-auth-key-secure`, the Postgres password `postgres_dev_password`, the
> Redis password `heimdall_redis_dev_secret`, the application role passwords `migrate` / `your_backend_pw` /
> `your_frontend_pw` and a `JWT_SIGNING_KEY`, and published Postgres (5432) and Redis (6379) on every interface. Git
> history keeps these values; they were not removed from it. **Every deployment that ever ran with one of them must
> treat it as known to anyone:**
>
> 1. Generate new values for all of the above and put them in `.env.staging.local` (or your secret store).
> 2. `BETTER_AUTH_SECRET`: a new value signs out every user (sessions and Identity Studio cookies signed with the old
>    one stop working); that is intended.
> 3. `HEIMDALL_AGENT_KEY`: give the new key to every agent of that deployment.
> 4. `HEIMDALL_ENCRYPTION_KEY`: values encrypted with the old key (MFA secrets, backup codes, encrypted columns) are
>    unreadable with the new one: export what you need with the old key first, or re-enrol MFA and re-enter the
>    encrypted settings after the change.
> 5. Postgres / Redis passwords: change them in the running services (`ALTER ROLE ... PASSWORD ...`,
>    `CONFIG SET requirepass ...`) or recreate the volumes, then restart with the new values. Treat the data of a
>    deployment whose database or Redis was reachable with the default passwords as possibly read or changed (Redis
>    write access was administrator access to the backend until this release).
>
> The backend and the web app now **refuse to start** in Staging and Production with any of the committed key and
> secret values (`PublishedSecrets` in `Heimdall.Contracts`, `server/utils/authSecret.ts`). Since review r10 B-7 the
> backend also refuses the committed Postgres and Redis passwords in its connection strings, and a release backend
> refuses `ASPNETCORE_ENVIRONMENT=Development` (B-3).

---

## 3. Installation Directory Structure

For bare-metal, systemd, or containerized Linux server installations, Heimdall follows the Linux Filesystem Hierarchy Standard (FHS):

```text
/
├── opt/
│   └── heimdall/                             # Application root directory (owned by heimdall:heimdall, 0755)
│       ├── justfile                          # Master command orchestrator
│       ├── docker-compose.prod.yml           # Production Docker Compose stack
│       ├── docker-compose.staging.yml        # Staging Docker Compose stack
│       ├── backend/                          # Published backend (heimdall-backend), see heimdall-backend.service
│       ├── src/                              # Application source tree (backend, frontend, agent, shared)
│       │   ├── backend/                      # Backend ASP.NET Core source
│       │   ├── frontend/                     # Nuxt 4 web dashboard
│       │   ├── agent/                        # Industrial edge agent daemon
│       │   └── shared/                       # Contracts and shared entities
│       ├── seed_data/                        # Enterprise plant dataset and seed scripts
│       │   ├── inventory_seed.csv            # 100 machines, 56 PCs, 550 serialized stock parts
│       │   ├── incremental_seed.sql          # Transactional PostgreSQL database seed script
│       │   └── seed_pipeline.py              # Data pipeline and referential integrity validator
│       ├── scripts/                          # Packaging and release automation scripts
│       └── tools/                            # TUI dashboard, dev manager, process and log helpers, test suites
│           ├── tui.py                        # Terminal dashboard (interfacing with just)
│           ├── dev_manager.py                # Healthcheck and service topology checker
│           ├── devproc.py                    # Starts / stops services by their process session
│           ├── logpipe.py                    # Bounded, rotating log files for the just recipes
│           └── test_staging.py               # Staging verification suite
│
├── etc/
│   └── heimdall/                             # Platform configuration & secrets (0700, root:heimdall)
│       ├── heimdall.env                      # Production / Staging environment file (chmod 0600)
│       ├── backend.env                       # Read by heimdall-backend.service (EnvironmentFile)
│       ├── agent.env                         # Industrial edge agent daemon environment
│       ├── certs/                            # Cryptographic keys and TLS certificates (0700)
│       │   ├── ca.crt                        # Internal Certificate Authority certificate
│       │   ├── server.crt                    # Server public TLS certificate
│       │   └── server.key                    # Server private key (chmod 0600)
│       └── redis.conf                        # Production Redis security configuration
│
├── var/
│   ├── lib/
│   │   ├── heimdall/                         # Persistent state & database volumes (0750, heimdall:heimdall)
│   │   │   ├── postgres_data/                # PostgreSQL database files
│   │   │   ├── redis_data/                   # Redis AOF (Append-Only File) storage
│   │   │   └── uploads/                      # Reserved for ticket attachments & CAD blueprints (not written yet)
│   │   └── heimdall-agent/                   # Packaged edge agent (agent.env sets HEIMDALL_STATE_DIR / _SPOOL_DIR)
│   │       ├── config/agent.json             # Agent configuration (0600; the unit sets HEIMDALL_CONFIG_DIR; the agent
│   │       │                                 # rewrites it on signed UPDATE_CONFIG and local API writes)
│   │       ├── state/                        # identity.json, session.json, crash.json, outbox/ (lifecycle reports)
│   │       └── spool/                        # Telemetry spool, one checksummed file per record; crash_dumps/
│   │                                         # Unset: state /var/lib/heimdall, spool <install dir>/telemetry_spool,
│   │                                         # each falling back to the next writable directory (AgentPaths)
│   │
│   └── log/
│       └── heimdall/                         # Centralized application logs (0755, heimdall:heimdall)
│           ├── backend.log                   # Bounded backend file log (Logging__File__Enabled=true and
│           │                                 # Logging__File__Path=/var/log/heimdall; rotated, 200 MB cap)
│           ├── frontend.log                  # Nitro BFF output, when redirected here
│           └── postgresql.log                # Database transaction and query audit logs
│
└── etc/systemd/system/                       # Systemd daemon units (for non-containerized hosts)
    ├── heimdall-backend.service              # ASP.NET Core 10 API daemon
    ├── heimdall-agent.service                # Edge Telemetry Collector daemon (logs to journald)
    └── heimdall-frontend.service             # Nuxt / Node.js web server daemon (no unit file in the repo yet)
```

### 3.1 Permissions & Security Hardening

1. **Service User & Group**:

   ```bash
   sudo useradd -r -s /usr/sbin/nologin -d /opt/heimdall heimdall
   sudo groupadd heimdall
   ```

2. **Configuration Protection**:

   ```bash
   sudo chown -R root:heimdall /etc/heimdall
   sudo chmod 750 /etc/heimdall
   sudo chmod 600 /etc/heimdall/*.env
   sudo chmod 600 /etc/heimdall/certs/*.key
   ```

3. **Data Directories**:

   ```bash
   sudo chown -R heimdall:heimdall /var/lib/heimdall /var/log/heimdall
   sudo chmod 750 /var/lib/heimdall
   ```

---

## 4. Required Configuration Reference

Every environment requires specific variables defined in `.env` (or `/etc/heimdall/heimdall.env`). Templates are provided at:

- **`.env.example`**: General reference template with comments and instructions.
- **`.env.dev`**: Ready-to-use local development configuration.
- **`.env.staging`**: Staging environment configuration (dev features disabled, debug enabled).

### 4.1 Environment Targets & Feature Flags

| Variable | Staging | Production | Description |
| :--- | :--- | :--- | :--- |
| `ASPNETCORE_ENVIRONMENT` | `Staging` | `Production` | Controls ASP.NET Core hosting model, exception pages, and bundle optimizations. |
| `NODE_ENV` | `production` | `production` | Nitro production mode and Vite production bundling (the app itself renders in the browser, `ssr: false`). |
| `DOTNET_ENVIRONMENT` | `Staging` | `Production` | Worker daemon environment flag for Edge Agent. |
| `HEIMDALL_ENABLE_DEV` | **`false`** | **`false`** | **Critical Security Guard**. When `false`, disables Swagger/OpenAPI docs, simulated AD OU endpoints, dev login bypass, and dev database resets. |
| `HEIMDALL_ENABLE_DEBUG` | **`true`** | **`false`** | Enables verbose diagnostic dumps and telemetry inspection without enabling dev bypasses. |
| `NUXT_PUBLIC_ENABLE_DEV_FEATURES` | **`false`** | **`false`** | Hides dev tools and persona spoofing UI elements in the frontend client. |
| `NUXT_PUBLIC_ENABLE_DEBUG_FEATURES` | **`true`** | **`false`** | Exposes diagnostic inspection dialogs in the frontend client. |

---

### 4.2 Cryptographic & Security Keys

> [!CAUTION]
> In Staging and Production the BFF (`NODE_ENV=production`) refuses to start without a `BETTER_AUTH_SECRET` or with one ever committed to this repository (dev / example values, the former `docker-compose.prod.yml` default and the former staging value), and refuses a committed `HEIMDALL_ENCRYPTION_KEY`; the backend (`ASPNETCORE_ENVIRONMENT` other than Development / Test) refuses to start with a committed `HEIMDALL_AGENT_KEY` or `HEIMDALL_ENCRYPTION_KEY`, and to encrypt or decrypt without `HEIMDALL_ENCRYPTION_KEY`. Neither compose file has a default for any key or password. You MUST supply cryptographically secure random keys.

| Variable | Minimum Length | Purpose & Generation |
| :--- | :--- | :--- |
| `HEIMDALL_ENCRYPTION_KEY` | 32 characters | AES-256-GCM database field encryption (e.g. SVG floor plans, license keys). Generate with: `openssl rand -hex 16` |
| `BETTER_AUTH_SECRET` | 32 characters | Better-Auth user session signature and cookie encryption. Generate with: `openssl rand -hex 32` |
| `HEIMDALL_AGENT_KEY` | 32 characters | Pre-shared key for edge IPC agents connecting to the embedded MQTT broker (MQTT credentials `heimdall_agent` / key, user property `x-agent-key`). |

---

### 4.3 Database & Cache Configuration

| Variable | Staging Example | Production Example | Description |
| :--- | :--- | :--- | :--- |
| `POSTGRES_DB` | `heimdall_staging_db` | `heimdall_db` | Relational database schema name. |
| `POSTGRES_USER` | `heimdall_admin` | `heimdall_admin` | PostgreSQL admin username. |
| `POSTGRES_PASSWORD` | Strong password (required) | Cryptographically random password (required) | PostgreSQL master user password. No compose default. |
| `NUXT_FRONTEND_PASSWORD` | Required | Required (`openssl rand -hex 32`: it goes into a connection URL) | Password of `nuxt_frontend`, the web server's database role: read and write on the `auth` schema, nothing else. Production creates it with `infra/database/frontend-role.sh` (section 2.2); staging with `infra/database/init/01-init-roles.sh`. No default: the stack does not start without it. |
| `EF_ADMIN_PASSWORD`, `DOTNET_BACKEND_PASSWORD`, `DRIZZLE_ADMIN_PASSWORD` | Required (staging) | n/a (the backend uses `POSTGRES_USER`) | Passwords of the other application roles `infra/database/init/01-init-roles.sh` creates in the staging database; the backend connects as `ef_admin`. No defaults. |
| `DATABASE_URL` | `postgresql://...:5432/heimdall_staging_db` | `postgresql://...:5432/heimdall_db?sslmode=require` | Connection URI used by Drizzle ORM and Nitro BFF. |
| `ConnectionStrings__DefaultConnection` | `Host=...;Database=heimdall_staging_db;...` | `Host=...;Database=heimdall_db;SslMode=Require;...` | Connection string used by ASP.NET Core EF Core. |
| `REDIS_PASSWORD` | Strong password (required) | Cryptographically random password (required) | Redis authentication secret (`requirepass`; Redis holds the backend's L2 cache, session entries included, which the backend signs, so a Redis writer cannot add or change one). No compose default. |
| `REDIS_CONNECTION_STRING` | `redis:6379,password=...` | `redis:6379,password=...,ssl=true` | StackExchange.Redis connection string for backend. The Nitro BFF does not use Redis. |

---

### 4.4 Networking, Ports & Reverse Proxy

`BETTER_AUTH_URL` (frontend) must be the origin users open, e.g. `https://heimdall.plant.example`: both
`docker-compose.prod.yml` and `docker-compose.staging.yml` require it, and the web app refuses to start without it or
with a `localhost` URL (security review r9 S1). Without it Better-Auth assumed `http://localhost:3000`: sign-in from
the real origin was refused (`INVALID_ORIGIN`), the session cookie lost its `__Secure-` prefix on HTTPS and SSO
redirected to localhost.

| Variable | Default Port | Description |
| :--- | :--- | :--- |
| `WEB_PORT` / `PORT` | `3000` | Nuxt 4 web application port. Reverse proxy terminates SSL and forwards here. |
| `BACKEND_HTTP_PORT` | `5099` (staging), `5001` (`docker-compose.prod.yml`) | ASP.NET Core REST API & SignalR hub port. |
| `BACKEND_ALT_PORT` | `5001` (staging only) | Secondary cleartext HTTP port (same REST API; there is no gRPC). |
| `WEB_BIND` | `127.0.0.1` | Host address the web port is published on. The default suits a reverse proxy on the host. Without one, `0.0.0.0` publishes it on every interface (read the warning below). |
| `BACKEND_HTTP_BIND` | `127.0.0.1` | Host address the backend's HTTP ports are published on. `0.0.0.0` only when agents post crash reports and recipe events to the backend directly instead of through the reverse proxy (their `BackendUrl`, `docs/guide/EDGE_AGENT_GUIDE.md`). |
| `MQTT_PORT` | `1883` | MQTT 5 broker embedded in the backend, plain TCP: agents that still authenticate with the shared agent key. Not proxied by the HTTP reverse proxy: expose it to the agent VLAN only, and close it at the firewall once `MQTT_DEVICE_AUTHENTICATION=CertificateOnly` (the backend's own client uses loopback inside the container). |
| `MQTT_TLS_PUBLISHED_PORT` | `8883` | The broker's TLS listener (mutual TLS with device certificates). Expose it directly to the agent VLAN; do not terminate TLS in a proxy, the broker must see the client certificate. |
| `MQTT_DEVICE_AUTHENTICATION` | `CertificateOrSharedKey` | `CertificateOnly` once every agent connects with its device certificate (section 4.5). |
| `MQTT_TLS_HOSTNAMES` | empty | Host names agents dial the broker by (the host of their `BackendUrl` or `MQTT_BROKER_HOST`), comma-separated. They go into the broker certificate the backend issues from the Heimdall CA and become reserved platform host names. Required once agents use certificates. |
| `ALLOWED_ORIGINS` | Comma-separated list | Strict CORS policy domain allowlist (e.g. `https://heimdall.plant.corp`). |
| `BACKEND_API_URL` | `http://backend:5099` (staging), `http://backend:5001` (production compose) | Internal network URL used by the Nitro BFF to reach the .NET backend API. |
| `SIGNALR_HUB_URL` | `https://heimdall.plant.corp/hubs/maintenance` | Public or proxy URL for live maintenance web socket subscriptions. |

**Kiosk terminal authentication**: the proxy verifies the computer certificate (`ssl_verify_client`) and forwards it in `X-Client-Cert`. The Nuxt BFF only trusts that header when `HEIMDALL_TRUST_CLIENT_CERT_HEADER=true` and the peer address is listed in `HEIMDALL_TRUSTED_PROXIES`. Telemetry agents use device certificates directly with the broker's TLS listener (section 4.5), not through this proxy.

**Client addresses behind a reverse proxy (frontend).** With a reverse proxy in front of the web app, set
`HEIMDALL_TRUSTED_PROXIES` to the proxy's address as the BFF sees it (a proxy on the docker host: the compose network's
gateway, `172.30.241.1` in production, `172.30.242.1` in staging). Without it the BFF sees the proxy's address for
every user: Better-Auth's sign-in limit (3 requests per 10 s per address) and the BFF's per-address limit on wrong
passwords then apply to the whole plant at once, and the kiosk certificate header is never believed. Both compose
files pass this variable and the other frontend settings of `docs/guide/CONFIGURATION_REFERENCE.md` section 3 (kiosk
tokens and certificate header, `ALLOWED_ORIGINS`, `BETTER_AUTH_TRUSTED_ORIGINS`, `HEIMDALL_ALLOW_HTTP_ORIGIN`,
Identity Studio, single sign-on) from `.env` to the frontend container. A variable that is in `.env` but not in the
service's `environment` list does not reach the container.

**Published ports and the gateway address.** The compose files publish the web port and the backend's HTTP ports on
the host's loopback only (`WEB_BIND`, `BACKEND_HTTP_BIND`); the broker ports (1883, 8883) stay on every interface,
because agents on other machines connect to them. Docker relays some connections to a published port (from the host
itself, and over IPv6) so that they arrive from the compose network's gateway, the same address a reverse proxy on the
host is trusted under. Do not list the gateway in `HEIMDALL_TRUSTED_PROXIES` or `HEIMDALL_REVERSE_PROXY_ADDRESS` while
the web or backend port is published on all interfaces (`WEB_BIND=0.0.0.0`, `BACKEND_HTTP_BIND=0.0.0.0`): any client
could then set its own `X-Client-Cert` (posing as a kiosk), `X-Forwarded-For` and `X-Forwarded-Host`. Ports Docker
publishes are opened in its own firewall rules, past host firewalls such as ufw: restrict the broker ports with
`DOCKER-USER` rules or a network firewall.

**Direct browser calls to `/api/v1` and `/hubs` (what the backend enforces itself).** The web app calls the backend's
`/api/v1/*` on its own origin for everything the BFF does not own (docs/architecture/FRONTEND_AND_PWA.md, "What Nitro
still serves"). The backend authenticates the session cookie, applies module gating and the cross-site request (CSRF)
guard on its own (API reference 1.1). There are two ways the request gets there, and they behave the same:

- **Without a reverse proxy** (only the web port published on the network, `WEB_BIND=0.0.0.0`): Nitro passes `/api/v1/**` and
  `/hubs/**` through unchanged (`server/utils/backendPassThrough.ts`). It forwards the method, the streamed body (up to
  the largest backend limit, 50 MiB plus overhead; each endpoint enforces its own), the cookie and the browser headers
  (`Origin`, `Referer`, `Sec-Fetch-*`), adds no credential of its own (no bearer token, service key or
  `X-Organization-Id`), drops client-sent forwarding headers and sets `X-Forwarded-For` (the received chain plus its
  socket peer), `X-Forwarded-Host` (the `Host` it was called with) and `X-Forwarded-Proto` (the scheme of its own
  listener). The backend believes these only from a trusted proxy: the frontend container's fixed address is
  `RateLimiting__TrustedProxies__0` in both compose files (`HEIMDALL_BFF_ADDRESS`, default `172.30.241.10` in
  production, `172.30.242.10` in staging). Keep the two in sync if you change the subnet. The backend's answer,
  refusals included, comes back with its status, headers and body; a read (GET) whose response has not started within
  10 s is 504, an unreachable backend 502; nothing is retried.
- **With the nginx snippet below:** `/api/v1/` and `/hubs/` go straight to the backend and never reach Nitro. The
  only differences are nginx's own limits (`client_max_body_size`, `proxy_read_timeout`), set as in the snippet.

For a deployment that routes them to the backend through a proxy, set:

- `HEIMDALL_REVERSE_PROXY_ADDRESS`: the reverse proxy's address as the backend sees it (a proxy on the docker host: the
  compose network's gateway, `172.30.241.1` in production, `172.30.242.1` in staging). It becomes
  `RateLimiting__TrustedProxies__1`; only then does the backend believe the proxy's `X-Forwarded-Proto` /
  `X-Forwarded-Host` (the public origin, `https://heimdall.plant.corp`) and `X-Forwarded-For` (per-client rate limits).
  Without it, behind TLS termination, the backend sees `http://...` and refuses the web app's cookie requests with 403
  `CrossSiteRequestRejected`. Alternative: put the public origin into `ALLOWED_ORIGINS`.
- The proxy headers of the snippet below on `/api/v1/` and `/hubs/` (overwritten, not appended).
- `ALLOWED_ORIGINS` only for web apps served from another origin than `/api/v1`.
- The module variables (`HEIMDALL_MODULE_PRESET`, `HEIMDALL_MODULES`, `HEIMDALL_DISABLED_MODULES`,
  `HEIMDALL_MODULE_TICKETING|INVENTORY|TELEMETRY`) once, in `.env`: the compose files pass them to the backend and the
  frontend. Before this release the backend did not read them, so a disabled module's `/api/v1` endpoints were open to
  anyone who could reach `/api/v1` or the published backend port; they now answer 503.
- The backend's HTTP port (`BACKEND_HTTP_PORT`, 5001) is published on the host's loopback only. Point the agents'
  `BackendUrl` at the reverse proxy's origin, which routes `/api/v1/` to the backend. Set `BACKEND_HTTP_BIND=0.0.0.0`
  only if agents must reach the port directly: the guards hold there too, but the proxy is where TLS and client
  certificates are checked.

#### Recommended Nginx Reverse Proxy Snippet

Only the backend's own prefixes (`/api/v1/` and `/hubs/`) go to the backend; everything else, including the BFF's `/api/*` routes (`/api/auth`, `/api/organizations`, `/api/terminal`, ...), goes to Nuxt. The BFF's external-caller routes under `/api/v1/` (`/api/v1/automation/*`, `/api/v1/certificatemanagement/{crl,ocsp}`) are served by the backend directly with this snippet, as they always were here. The upstream port is `5001` for `docker-compose.prod.yml` (`5099` in staging).

The remote-desktop gateway (`HEIMDALL_REMOTE_DESKTOP_GATEWAY=true`) is a WebSocket served by the BFF at `/api/remote-desktop/{controllerId}`: its location must forward the upgrade (`proxy_http_version 1.1`, `Upgrade`, `Connection`), or every session reaches Nitro as a plain GET and is answered 426. The BFF accepts the upgrade only from the web UI's own origin, so forward `Host` as below (or set `BETTER_AUTH_URL` to the public origin). Sessions can be quiet for minutes; the BFF pings the browser every 30 s and closes idle relays itself (`HEIMDALL_REMOTE_DESKTOP_IDLE_MINUTES`), so a long `proxy_read_timeout` is safe.

```nginx
server {
    listen 443 ssl http2;
    server_name heimdall.plant.corp;

    ssl_certificate /etc/heimdall/certs/server.crt;
    ssl_certificate_key /etc/heimdall/certs/server.key;

    # Kiosk terminals: verify the computer certificate here (mTLS terminates at this proxy)
    # ssl_client_certificate /etc/heimdall/certs/heimdall-trust-bundle.pem;
    # ssl_verify_client optional;

    # Frontend Web Dashboard & Nitro BFF (the app shell and assets, and the BFF's own /api/* routes). The app renders
    # in the browser (ssr: false), but Nitro still serves the shell: it carries the run-time config and the
    # security headers, so it is not a static site that this proxy could serve from disk.
    location / {
        proxy_pass http://127.0.0.1:3000;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        # Forward the verified kiosk certificate (see SECURITY_AND_COMPLIANCE.md, kiosk terminal)
        # proxy_set_header X-Client-Cert $ssl_client_escaped_cert;
    }

    # Remote-desktop gateway: noVNC WebSocket relay in the Nitro BFF (HEIMDALL_REMOTE_DESKTOP_GATEWAY)
    location /api/remote-desktop/ {
        proxy_pass http://127.0.0.1:3000;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $proxy_add_x_forwarded_for;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_read_timeout 1h;
        proxy_send_timeout 1h;
    }

    # SignalR Real-Time Maintenance WebSockets
    location /hubs/ {
        proxy_pass http://127.0.0.1:5001/hubs/;
        proxy_http_version 1.1;
        proxy_set_header Upgrade $http_upgrade;
        proxy_set_header Connection "upgrade";
        proxy_set_header Host $host;
        # Overwrite (never append to) what the client sent: the backend believes these from a trusted proxy only.
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header X-Forwarded-Host $http_host;
        proxy_cache_bypass $http_upgrade;
    }

    # Backend REST API, /api/v1/ only (telemetry arrives over MQTT on port 1883, not through this proxy)
    location /api/v1/ {
        proxy_pass http://127.0.0.1:5001/api/v1/;
        # The largest upload the backend accepts (a 3D station model, 50 MiB); each endpoint enforces its own limit.
        client_max_body_size 51m;
        proxy_set_header Host $host;
        proxy_set_header X-Real-IP $remote_addr;
        proxy_set_header X-Forwarded-For $remote_addr;
        proxy_set_header X-Forwarded-Proto $scheme;
        proxy_set_header X-Forwarded-Host $http_host;
    }
}
```

### 4.5 Migrating the agent fleet to device certificates

Security review r10 C-1: with the shared `HEIMDALL_AGENT_KEY` alone, anyone holding the key can act as any device of any
organisation. Device certificates bind each agent to its own device. The broker runs both ways during the migration
(`MQTT_DEVICE_AUTHENTICATION=CertificateOrSharedKey`, the default); nothing breaks until you switch to `CertificateOnly`.

1. **Heimdall CA.** Make sure an active Heimdall CA exists (Administration, PKI: self-signed or subordinate). The broker
   never creates one; without it TLS handshakes fail and the log says so.
2. **Broker host names.** Set `MQTT_TLS_HOSTNAMES` to the names agents dial (the host of their `BackendUrl`, or
   `MQTT_BROKER_HOST` on the agents), publish 8883 to the agent VLAN, restart the backend. The log shows
   `MQTT TLS listener on port 8883 ...`. To use an enterprise certificate instead, set `MQTT_TLS_CERTIFICATE_PATH` /
   `MQTT_TLS_CERTIFICATE_PASSWORD` (PKCS #12); agents then need it pinned (`MqttTrustedBrokerCertificatesPem`).
3. **Trust bundle and agent version.** Push the trust bundle to the agents (`POST certificatemanagement/trust-bundle/push`,
   "Load Heimdall bundle" in the UI) so they can check the broker certificate, and update the agents to this version.
4. **Per agent: issue the certificate.** On first start without a certificate the agent writes
   `<state>/mqtt/device.csr` (the agent's state directory: `HEIMDALL_STATE_DIR`, `/var/lib/heimdall-agent/state` for the Linux
   package, `%ProgramData%\Heimdall\state` on Windows) and logs `No MQTT device certificate yet ... public key SHA-256 <fingerprint>`. Send the
   request (`POST /api/v1/CertificateManagement/mqtt-device` with `clientPcId` and `csrPem`, IT administration;
   tenants for their own client PCs). Compare `publicKeySha256` in the answer with the fingerprint in the agent's log:
   while the shared key is accepted, a key holder could have submitted a request in the device's name. The backend
   sends the certificate in a signed configuration update with the next command delivery; the agent then reconnects on
   8883 (`Edge Agent successfully connected ... client certificate`). From that moment the device is pinned: the shared
   key no longer admits it.
5. **Watch the count.** The backend logs at start how many client PCs seen in the last 30 days never connected with a
   certificate, and `GET /api/v1/admin/mqtt-ingestion` shows it live (`deviceAuthentication.sharedKeyDevicesRecent`,
   `sharedKeySessions`). Every shared-key connection is also logged as a warning with its device.
6. **Switch.** When the count is 0, set `MQTT_DEVICE_AUTHENTICATION=CertificateOnly` and restart. The plain port 1883
   then listens on loopback only (the backend's own ingestion client is its only user); remove its port mapping and close
   it at the firewall as well. Agents without a certificate can no longer connect, and the agent HTTP endpoints (crash
   telemetry, recipe events, machine-raised tickets) accept only calls signed with the device key (agents with a
   certificate sign them already; in `CertificateOrSharedKey` the shared key works there too, except for pinned devices).

**Renewal.** Certificates are valid 365 days by default (`validityDays`). The agent renews its certificate by itself: a
third of the lifetime before expiry, at most 30 days before, it generates a fresh key and sends a request over its
certificate session; the backend issues for the same device and organisation and delivers it with the next command
delivery; the agent reconnects with it and keeps the old key until that worked. The log shows `... is due for renewal:
request 1 sent` on the agent and `MQTT device ... renewed its certificate` on the backend; each renewal is in the audit
log (`MqttDeviceCertificateRenewed`). Limits: one renewal per device per 12 hours. The old certificate is not revoked
and expires on its own. Nothing to do for the operator unless a renewal keeps failing (the agent logs every attempt; a
revoked certificate or a removed pin is refused).

**Expired, lost or stolen.** An expired certificate can neither connect nor renew. Enrol the device again: issue a
certificate from its request (`<state>/mqtt/device.csr`, for its current key) with
`POST /api/v1/CertificateManagement/mqtt-device` and copy the returned `certificatePem` to `<state>/mqtt/device.crt` on
the host; the agent uses it at its next connection attempt (the signed command alone cannot reach an agent that cannot
connect). To replace the key as well, delete `<state>/mqtt/device-key.pem` and restart the agent first: it writes a new
request. A reinstalled host whose key is lost is enrolled the same way. Delete its row from `backend.mqtt_device_pins`
only if it must fall back to the shared key temporarily (`CertificateOrSharedKey` only). Revoke a stolen certificate
under PKI; the broker refuses it at the next connect and at its next renewal request, the HTTP endpoints at the next
call.

**Removing the shared key.** Once `CertificateOnly` runs and every agent connects with its certificate (the count
above is 0), no agent path needs `HEIMDALL_AGENT_KEY`: remove it from the agents. Keep it on the backend while anything
else still uses it: the fleet simulator and dev tools (Development), an external broker setup that authenticates agents
with it (`MQTT_EMBEDDED_BROKER=false`, `x-agent-key`), and PLC gateways or scripts that raise machine tickets with
`X-Heimdall-Agent-Key`. With none of those, remove it from the backend too; the broker then refuses every shared-key
connection as `NotAuthorized` (outside Development / Test).

---

## 5. Verification & Health Monitoring

To verify any deployment:

```bash
# Check service topology and latency across all subsystems
just status

# Execute the staging verification suite
just test-staging

# Monitor live log streams
just logs backend
```

In production, health endpoints can be probed by external orchestrators (Kubernetes / Prometheus / Consul):

- **Web Frontend Probe**: `http://localhost:3000/` (HTTP 200)
- **Backend API Probe**: there is no health endpoint yet; probe the anonymous `GET http://localhost:5001/api/v1/certificatemanagement/trust-bundle` (port `5099` in staging) or the TCP ports 5001 / 1883
- **Database Probe**: `pg_isready -h localhost -p 5432 -U postgres`
- **Redis Probe**: `redis-cli -a <password> ping` (PONG)
