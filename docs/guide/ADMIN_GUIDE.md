# Administrator Guide

Tasks of the people who run a Heimdall installation: user and role administration, organisations,
MFA, directory integration, certificates, kiosks, edge agents and monitoring. The end-user view is in
the [User Guide](USER_GUIDE.md); every variable named here is listed in the
[Configuration Reference](CONFIGURATION_REFERENCE.md); the reasons behind each rule are in
[Security & Compliance](../architecture/SECURITY_AND_COMPLIANCE.md).

## 1. Who can do what

Roles come from the catalogue in `shared/roles.ts` (BFF and Better-Auth; `app/utils/roles.ts` re-exports it for the UI), which mirrors the backend (`SecurityConstants.cs`).
The administration policies:

| Policy | Roles | Covers |
| --- | --- | --- |
| SystemAdministration | `system_admin`, `heimdall_admin`, `admin` (the platform administrators) | system settings, audit log, MFA policy, admin role delegation, global trust store and Heimdall CA, master policy push to every organisation, logging and ingestion administration |
| PlantWideAccess | the platform administrators and `plant_director` (unscoped, see section 2) | plant data of every organisation, read and write: machines, machine groups, tickets (including force close), tasks, inventory, escalation matrix, delegations, organisations, scripts, alert rules, templates |
| ItAdministration | `system_admin`, `it_admin`, `it_site_admin` (+ Heimdall admins when *Admin Role Delegation* is on) | AD / Entra integration, OU approvals, security-group mappings, automation API keys, certificate issuance and revocation |
| EngineeringAdministration | `system_admin`, `plant_director`, `engineering_admin`, `plant_engineering_manager`, `senior_engineering_manager` | functional settings, machine groups, Lua "run for real" |
| EndpointConfigManagement | platform administrators, `plant_director` and the engineering roles (`engineering_admin` … `controls_engineer`, `group_leader`) | agent configuration and commands, telemetry templates, metrics and component bindings, PLC driver health, crash reports, station 3D models |
| PluginManagement | as EndpointConfigManagement, without `plant_director` | agent plugins: register (countersign), push, delete |
| RemoteExecution | as EndpointConfigManagement, without `controls_engineer` | remote desktop, diagnostic snapshots |

**Plant director.** `plant_director` has master read/write access to plant data in every organisation
(PlantWideAccess plus every plant-data policy: endpoint configuration, remote execution, functional
settings, delegations, skills, components, escalation matrix, organisations) and no system
administration: no user, role or session management, no authentication or delegation settings, no PKI
or trust store, no system settings, no automation API keys or security-group mappings, no plugin
signing, no Identity Studio. It grants no role and administers no user; only `system_admin` and
`heimdall_admin` can grant the role or change its holder.

**Rank rule.** Nobody changes their own role. A role can only be granted strictly below the granter's
rank, and only users ranked below the administrator can be changed or suspended (`system_admin` and
`heimdall_admin` may act at their own rank). The users page offers only the roles you may grant. The
same rule applies in Better-Auth Studio (`/admin/studio`), whose writes pass `studioWriteGuard.ts`.

**Identity Studio** (`/admin/studio`, *Administration* menu) is for the platform administrators (`system_admin`,
`heimdall_admin`, `admin`). Sign in to Heimdall first, then open it: it uses your Heimdall session and has no
sign-in of its own (a signed-out browser is sent to the Heimdall sign-in). It shows no session tokens, password
hashes or other secrets. Suspending or demoting an administrator, or signing out of Heimdall, ends their Studio
access at once. Suspending a user (in Studio or on the users page) signs them out everywhere at once. Studio's tools and test-data seeding exist only in development builds.

**Admin Role Delegation** (*System Settings*): two switches, both off unless saved as on.
*Heimdall admins act as IT admins* grants the ItAdministration policy to Heimdall administrators;
*Engineering admins may manage accounts* lets `engineering_admin` use the user-administration endpoints, for the
users of their own organisations only: an engineering administrator changes, suspends, deletes or resets the password
of a user only when both are members of a common organisation, and an account they create joins their active
organisation (select one first). Impersonation is for platform administrators only.
The effective value for the signed-in user is `GET /api/v1/systemsettings/admin-role-delegation/effective`.

## 2. Organisations and tenancy

Every machine, controller, ticket, inventory item and certificate belongs to an organisation; users see
their active organisation's data plus global rows (rows without an organisation). Holders of the
**PlantWideAccess** policy (`system_admin`, `heimdall_admin`, `admin` and `plant_director`) are not scoped
to an organisation (`TenantScopeMiddleware`), whatever organisation is active: they see and change
every organisation's data and the global rows. The first three are the **platform administrators**
(SystemAdministration); the plant director has the data access without the administration.
Grant `admin` and `plant_director` with that in mind; for a plant manager who should see only one
organisation, use a tenant-scoped role (for example `manager`).

- **Manage organisations** at `/dashboard/organizations` (Heimdall admins; middle managers and up for the
  organisations they belong to; anyone granted `organizations.manage`). The grant is set on a user's page by
  holders of the right by role: platform administrators and the plant director for anyone, managers only for users
  of an organisation they belong to. A granted user cannot pass the grant on.
- **Accounts are created by invitation only.** There is no open registration: `/auth/signup` without an
  invitation link only explains this, and the server refuses a sign-up without a valid link. To invite, open
  the organisation's page (or *Invite User* on the Users page), enter the address, choose the member role in
  the organisation and, if you are a user administrator, the account's role (everyone else invites a `user`;
  a user administrator assigns the role afterwards). Heimdall sends no e-mail: you get a **one-time link**
  to hand over yourself. It is shown once, creates one account for that address only and expires after
  7 days. The organisation page lists the invitations with their status (waiting, expired, accepted,
  withdrawn); *New link* replaces a link (the old one stops working), the bin withdraws the invitation.
  The new account gets the role and organisation of its invitation and nothing else, and starts signed in
  to that organisation. Who may invite: managers of an organisation (`OrganizationManagement`) for the
  organisations they belong to, and platform administrators for all. The plant director cannot invite
  (it manages no accounts) but can still add people who already have an account.
  **Existing accounts join by accepting.** Only the organisation administrators (platform administrators
  and the plant director) add an address that already has an account directly. Everyone else invites it
  like any other address: the person opens the link, signs in with that address and presses *Join*. The
  account keeps its role (an invitation never changes an existing account's role), and nobody becomes a
  member of an organisation without accepting. This matters because membership is what decides "own
  user" for user certificates, skills and the automation membership sync.
  **Single sign-on:** with Microsoft Entra ID bound to your tenant (`AZURE_AD_TENANT_ID` set to the tenant,
  not `common` / `organizations` / `consumers`) a directory account is created on its first sign-in without
  an invitation: your directory is the gate. GitHub, Google and a multi-tenant Microsoft app create an
  account only for an address with a waiting invitation. User administrators can also create accounts
  directly (Identity Studio, `/api/auth/admin/create-user`).
- **Global rows are read-only for tenants**: OU certificate rules, AD OU approvals, generic templates,
  delegation recipes, component recipes, technician rules, absences, personnel groups, maintenance tickets and
  inventory items without an organisation can only be changed by platform administrators (tenants get 403); a
  tenant's own row of the same key takes precedence. A user without an organisation sees the global rows only and
  changes or creates none. What a tenant creates in these catalogues belongs to its organisation and is
  invisible to other organisations. Catalogue entries that existed before 2026-11-13 became global, except
  machine dedications (technician rules of a machine), which took their machine's organisation; a platform
  administrator can recreate an entry for an organisation (body `organizationId`) if it should be that
  organisation's own.
- **Lua scripts run as their last editor**, with that user's rights as they are when the run starts: suspend
  or delete the user, take the role's `RemoteExecution` away or remove them from the organisation and the script's
  runs fail (`Run refused: ...` in the run history) until someone with the rights saves it again. A write the
  run-as user may not make through the API is refused in the script too. When a script needs more, its owner files
  an **access request** (right and reason); a manager of the script's organisation or a platform administrator
  approves it, optionally with an expiry. Nobody approves their own request or one for a script that runs as them,
  and nobody grants a right they do not hold. The grant belongs to the script as it was approved: editing the
  source invalidates it. Scheduled scripts with targets are confined to those stations and machine groups.
  Premade (seeded) scripts run as the built-in **System** user until somebody saves them: it is not an account
  (nobody can sign in as it or pick it), it may create and change tickets and tasks in every organisation and
  nothing else, and saving such a script makes it run as whoever saved it. The scripts page marks these
  scripts *System*, and the workbench asks before such a save ("Save and run as you?"), because even a save
  without a change moves the script to the editor's identity and rights. In *Request access* a right the
  run-as user already holds is shown as *Held* and cannot be requested again.
- **Lua scripts** belong to the organisation of the user who created them; scripts that existed before
  2026-11-13 and scripts created by platform administrators without an organisation are global: every
  tenant sees and runs them, only platform administrators change them. Automatic triggers run a script
  in its owner's scope: a station's telemetry triggers only its organisation's scripts and the global
  ones, and a global script may change only rows without an organisation (to act on a tenant's machines,
  create the script in that organisation).
- **Items created by a tenant user always belong to that user's organisation**, whatever the request says.
  Items created before 2026-11-13 through the web app may have no organisation (visible to every tenant):
  assign them in the inventory editor.

## 3. Users, sign-in and MFA

- **Single sign-on**: configure Entra ID with `AZURE_AD_CLIENT_ID`, `AZURE_AD_CLIENT_SECRET`,
  `AZURE_AD_TENANT_ID`. Directory group membership maps to a role and organisations through
  security-group mappings (section 4) when a directory account signs in for the first time.
- **MFA enrollment** is per user (*Settings → Security*): scan the TOTP secret, confirm a code, store the
  backup codes (shown once; *Manage recovery codes* shows how many are left and regenerates them).
  Disabling MFA asks for a current code. Five wrong codes per account (twenty per address) in 15 minutes
  lock attempts with HTTP 429 for the rest of the window.
- **MFA policy** (*System Settings → MFA*, SystemAdministration): per role and group, how long a verified
  session stays trusted. Enrollment secrets are encrypted with a key derived from `HEIMDALL_ENCRYPTION_KEY`;
  changing that key makes existing enrollments unreadable, so users would have to enroll again.
- **Sessions**: Better-Auth sessions are signed with `BETTER_AUTH_SECRET`. The dev SSO simulation
  (`POST /api/auth/sso/simulate`) exists only with `HEIMDALL_ENABLE_DEV=true` and never with
  `NODE_ENV=production`.

## 4. Directory integration (`/dashboard/security-groups`, `/dashboard/admin/system-settings`)

**OU governance.** Active Directory discovery lists organisational units with their candidate hosts.
An IT administrator approves an OU as *Read only* or *Read/Write*; only *Read/Write* OUs can import hosts
as client PCs (the import wizard preselects exactly those and marks the others *Not approved*).
Approvals belong to the approving organisation; approvals without an organisation are global and
read-only for tenants.

**Security-group mappings** map a directory group (Entra or AD) to an organisation and role. Each
mapping records its provenance (ticket, source system, requested by, approved by, reason) and every
change is audited. Neither automation nor a tenant IT administrator can map a group to a
platform-administration role. A tenant IT administrator (and an organisation's automation key) maps
groups only to roles below IT and engineering administration: `it_admin`, `it_site_admin`,
`engineering_admin`, `plant_engineering_manager` and `senior_engineering_manager` mappings are stored
by platform administrators (a platform automation key may store them too). On *Security Groups* a tenant
IT administrator's role picker offers only the roles it may map; an existing mapping to one of the others
is shown read-only (its toggle and delete are locked, with the reason), and a refused save shows the
server's message.

**What a mapping does at single sign-on.** When Entra ID is bound to your tenant (section 2) and a
directory account signs in for the first time, Heimdall reads the `groups` claim of the ID token
Entra ID issued, evaluates it against the enabled mappings and creates the account with:

- **one role**: of the roles the matching mappings name, the most privileged (the order of the role
  list, system administrator first). No match: `user`. The role is the account's role in every
  organisation, so an organisation's mappings decide it only when all matching organisation mappings
  are of one organisation; when the groups are mapped by several organisations the account starts as
  `user` (an administrator raises it). Mappings without an organisation and platform-administration
  or plant-director mappings (both stored by platform administrators only) always count;
- **membership** (`member`) in the organisation of every matching mapping, if that organisation exists.
  The first session starts in one of them. A mapping to a platform-administration role or the plant
  director adds no membership (those roles are not bound to an organisation).

This happens **once, when the account is created**. A later sign-in changes neither role nor
memberships, so a role an administrator assigned stays, and editing or deleting a mapping does not
promote or demote existing accounts: change those on the Users page, or use the automation
`POST …/sync` for memberships. Accounts created from an invitation, by an administrator or through any
other sign-in provider get nothing from the mappings. Nothing the browser sends (request body, query,
headers) is read for this, only the token.

A mapping that a **platform administrator** stored for a group with a platform-administration role
(`system_admin`, `heimdall_admin`, `admin`) or `plant_director` is applied as written: every member of
that directory group who signs in for the first time becomes that administrator. Review such mappings
(the *Role* column on *Security Groups*) and who can change the group's membership in the directory.

To switch this on:

1. In the Entra app registration, *Token configuration → Add groups claim* (security groups, ID token;
   group ID). Entra leaves the claim out for a user in more than 200 groups; such an account starts as
   `user`. Limit the claim to the groups assigned to the application if that can happen.
2. Create an automation API key with the scope `security_groups:evaluate` (below) and set it as
   `HEIMDALL_DIRECTORY_MAPPING_API_KEY` on the frontend. A key bound to an organisation applies that
   organisation's mappings only; a key without an organisation applies all.

Without the key or the claim, directory accounts are created as `user` without an organisation (the
frontend log says so once) and an administrator assigns role and organisation.

**Automation API keys** let outside IT tooling (ticket systems, identity governance) manage mappings:
create a key under *Security Groups → API Keys* with the scopes it needs (`security_groups:read`,
`security_groups:write`, `security_groups:evaluate`, `tickets:create`) and an expiry. The raw
`hmd_auto_…` key is shown once; only its hash is stored. Keys act only within their organisation, are
revoked rather than deleted, and are accepted only on `/api/v1/automation/security-groups/*`
(`X-Api-Key` header), including `POST …/sync`, which adds organisation memberships from the matching
mappings and never removes any.

## 5. Certificates and trust (`/dashboard/admin/pki`)

Heimdall runs its own certificate authority for users, kiosk computers and plugin countersigning.

- **Heimdall CA**: create a self-signed root, or make Heimdall a subordinate of an enterprise / AD CA
  (generate a CSR, have it signed, import the certificate and chain). Download the CA certificate and the
  trust bundle from the page.
- **Trust store**: import, disable, re-enable or remove trusted CAs (AD-issued and other enterprise CAs).
  The trust store and the Heimdall CA are **global**, so changing them requires a platform administrator
  (SystemAdministration) in addition to ItAdministration. The active Heimdall CA cannot be disabled or
  removed; replace it first.
- **Distribution**: every trust-store change queues a signed configuration command carrying only the
  trust bundle to the agents (an undelivered older bundle is replaced). *Push trust bundle* sends it again
  on demand, to your organisation or (system administrators) to every organisation. The bundle marks which CA is
  Heimdall's (`Heimdall-Trust-Source` lines): after upgrading from a backend without the marks, push it to every
  organisation once. Until an agent has it, it refuses to install new plugins and does not pin its MQTT broker; agents
  whose broker certificate comes from an enterprise or public CA need `MqttTrustedBrokerCertificatesPem` in
  `agent.json` before that push.
- **Issuance and revocation**: issue user or computer certificates (from a CSR, or with a generated key
  shown once as PKCS#12). A tenant IT administrator gets a computer certificate only for one of the organisation's
  client PCs (its host name or machine identifier) and never for a platform host name: set
  `HEIMDALL_PLATFORM_HOSTNAMES` on the backend to the broker, backend and web app host names. A tenant's user
  certificate names members of the organisation only (its UPN and e-mail are members' e-mail addresses): the
  *Issue certificate* form suggests them and refuses other names before sending. A user certificate is never bound
  to a client PC (issue a computer certificate for the PC). A refused issue keeps the server's reason in the form.
  Revoke with an RFC 5280 reason; the time, reason and administrator are recorded.
  Revocation is published as a CRL (`GET /api/v1/certificatemanagement/crl`) and through OCSP; set
  `HEIMDALL_PKI_PUBLIC_URL` so new certificates name these endpoints.
- **OU auto-enrolment rules**: map an AD OU to a certificate profile; saving the same OU again updates the
  rule.

## 6. Station kiosks

A kiosk is a station terminal (`/terminal/machine/<station>`, compact overlay with `?overlay=1`) that
operators use without personal sign-in. It authenticates as its workstation, in one of two ways:

1. **Computer certificate** (production): a TLS-terminating reverse proxy verifies the client certificate
   and forwards it. Set `HEIMDALL_TRUST_CLIENT_CERT_HEADER=true`, the header name
   (`HEIMDALL_CLIENT_CERT_HEADER`, default `X-Client-Cert`) and the proxy addresses
   (`HEIMDALL_TRUSTED_PROXIES`). The certificate is mapped to the computer's client PC and its stations.
2. **Workstation token**: add `<token>@<clientPcId>` to `HEIMDALL_TERMINAL_TOKENS` (the stations then come
   from the backend), or `<token>@<clientPcId>:<station>|<station>` to pin them. Entries without a
   client PC are ignored.

Either way the kiosk reaches only the stations bound to that workstation, and the BFF calls the backend
with `HEIMDALL_BFF_SERVICE_KEY`. On the Windows HMI, `Start-HeimdallTerminal.ps1` opens the terminal as
a chromeless always-on-top window; the tray icon has a menu entry for it (WINDOWS_AGENT_TESTING §7). When the
agent's kiosk browser plugin runs in Kiosk or App mode, the tray opens the window the agent describes only while the
agent runs as the Windows service `HeimdallAgent` (`Start-HeimdallTerminal.ps1 -AgentServiceName` for another name),
and starts only Edge or Chrome from Program Files. Give the workstation token to the agent, not to the operator's
session: the plugin's `token` setting, or `HEIMDALL_TERMINAL_TOKEN` as a machine variable followed by a restart of
the service.

**Rate limits for kiosks.** The backend counts kiosk calls per workstation when the call names one, and
otherwise per client address, which it only knows from the `X-Forwarded-For` the BFF adds. For that the
backend's `RateLimiting:TrustedProxies` must name the BFF host (and the reverse proxy in front of it, by the
address the BFF sees). The production and staging compose files do this for the frontend container
(`HEIMDALL_BFF_ADDRESS`; add the reverse proxy with `HEIMDALL_REVERSE_PROXY_ADDRESS`); on any other
deployment set `RateLimiting__TrustedProxies__0` yourself. Without it the kiosk calls that carry the
workstation in the body (workstation identity, tickets) are not limited per address, and refused station
lookups are not counted (`RateLimiting:Reporters:KioskStationMiss`). Do not list a whole network: every
host in a trusted range can choose the address it is counted under. `docs/guide/CONFIGURATION_REFERENCE.md`.

## 7. Edge agents and controllers (`/dashboard/clients`)

- **Health**: the client panel shows the agent's lifecycle timeline (starts with how the previous run
  ended - orderly stop, OS shutdown, crash, kill, power loss - stops, MQTT last will, damaged files the running agent restored or set aside), PLC driver health,
  crash reports and reported system information.
- **Commands** (*Agent command*): configuration updates (operational settings such as poll intervals and the spool
  quota, and the trust bundle) and file checks.
  The backend signs every command; queuing answers 503 when `HEIMDALL_MASTER_PRIVATE_KEY` is not set.
  *Push Policy* (System Settings) sends the master policy to the active organisation's agents, or to every
  organisation on explicit choice by a system administrator.
- **Organisation**: an agent that reports without being registered creates a client PC without an organisation
  (shared, read-only for tenants). A system administrator assigns it to an organisation, or moves a PC to another
  one, with *Assign* / *Move* in the Controller panel of its page (`PUT /api/v1/ClientPc/{id}/organization`, audited as
  `ClientPcOrganizationAssigned` / `ClientPcOrganizationMoved`). Its stations, hardware and history move with it; the
  move is refused with the reasons while another organisation's rows refer to them
  ([Edge Agent Guide](EDGE_AGENT_GUIDE.md) section 4).
- **Remote desktop**: with `HEIMDALL_REMOTE_DESKTOP_GATEWAY` on, noVNC sessions go through the BFF relay to
  the controller's registered VNC endpoint only (RemoteExecution policy, four sessions per user), and only when that
  endpoint is the controller's own address or allowed by `HEIMDALL_REMOTE_DESKTOP_ALLOWED_TARGETS`
  (SECURITY_AND_COMPLIANCE.md 9.1a).
- Installing agents and configuring PLC drivers is described in the
  [Edge Agent & Protocols](../architecture/EDGE_AGENT_AND_PROTOCOLS.md) document and, for Windows,
  [WINDOWS_AGENT_TESTING](../WINDOWS_AGENT_TESTING.md).

## 8. Monitoring and logs

| What | Where |
| --- | --- |
| MQTT ingestion backlog (queue delay, coalesced / dropped PLC blocks) | `GET /api/v1/admin/mqtt-ingestion`; a warning is logged while the delay exceeds 5 s |
| Log levels at runtime | `GET/POST /api/v1/admin/logging` |
| Rate limits in force and throttled callers | `GET /api/v1/admin/rate-limits` (SystemAdministration); a bucket `ip:<BFF address>` there means the BFF is missing from `RateLimiting:TrustedProxies` |
| Audit history | per ticket its change history, per part the inventory record's audit drawer; there is no unified audit log yet (`docs/TODO/TODO.md`) |
| Alerts | *Analytics → Alert rules*: rules are evaluated by the backend on ingestion and every 30 s; alerts can be acknowledged |
| Security posture at start-up | backend log lines from `StartupSecurityPosture` naming missing secrets |

## 9. Upgrades

Before an upgrade, read the *Operator action* entries of the [changelog](../../CHANGELOG.md): new secrets,
EF Core and Drizzle migrations, and one-off steps such as `just prod-pg-upgrade` (PostgreSQL 16 → 18,
[Deployment & HA](../DEPLOYMENT_HA.md)) or rewriting kiosk tokens to the bound form.

The EF Core migrations were squashed into one baseline, `20261122203353_InitialSchema`. A database installed before
that has the old chain in `public."__EFMigrationsHistory"`: bring it to `20261118194559_AuditLogImmutability` with
the previous release first if it is older, then run `infra/database/baseline-existing-database.sql` once as the
migration role (`psql -v ON_ERROR_STOP=1 "<ef_admin connection>" -f infra/database/baseline-existing-database.sql`)
before applying migrations. It replaces the history rows with the baseline row in one transaction, changes no
schema or data, refuses on any other history and is a no-op once done. A new installation needs nothing extra.
