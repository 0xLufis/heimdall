# Agent plugins and the kiosk browser

This document describes the edge agent's plugin model (lifecycle, capabilities, supervision, versioning,
configuration, status reporting) and the first built-in plugin, the **kiosk browser**
(`heimdall.kiosk-browser`). Signing (the engineer's signature plus the backend's countersignature, verified by the
agent against the Heimdall CA) is described in `SECURITY_AND_COMPLIANCE.md` §11 and `EDGE_AGENT_AND_PROTOCOLS.md` §8.

Code: `src/agent/Heimdall.Agent.Daemon/Infrastructure/Plugins/` (model, host, supervisor),
`.../Plugins/KioskBrowser/` (kiosk), `src/shared/Heimdall.Contracts/Plugins/` (manifest, rules, status and command
contracts), `src/agent/Heimdall.Agent.Daemon/LocalApi/PluginLocalApi.cs` (local API),
`infra/windows/tray/` (tray hand-off). Tests: `PluginLifecycleModelTests`, `PluginSupervisionTests`,
`KioskBrowserPluginTests`, `KioskBrowserRealChromeTests` (real browser, `HEIMDALL_TEST_CHROME=<path>`).

## 1. Overview

```text
 backend ──signed INSTALL_PLUGIN / UNINSTALL_PLUGIN / EXECUTE_PLUGIN / PLUGIN_CONTROL──► CommandHandler
                                                                                          │
   PluginManager (catalogue)                         PluginHost (BackgroundService)       │
   ├─ installed bundles  ◄── FilePluginStore          ├─ reconcile: enabled + runnable     │
   │   <state>/plugins/<id>/{plugin.json,versions/}   │   service plugins are running      │
   ├─ built-in plugins (IBuiltInPlugin, DI)           ├─ SupervisedPlugin per service ◄────┘
   ├─ install / upgrade / rollback / uninstall        │   (back-off, health, crash loop)
   └─ settings: agent.json Plugins.<id>               └─ status ─► local API, inventory report
```

* **Command plugins** (`Kind: "Command"`, the default and what every older manifest is) run once per
  `EXECUTE_PLUGIN`, inside the sandbox directory, with the execution timeout - exactly as before.
* **Service plugins** (`Kind: "Service"`) are long-running. The agent starts them when they are installed /
  enabled, keeps them running (restart with back-off after an exit or crash, restart after repeated failed
  health checks = hang), restarts them when their version, configuration or granted capabilities change, and
  stops them on request, when disabled / uninstalled / a capability is revoked, and on agent shutdown.
* **Built-in plugins** are first-party features compiled into the agent (trusted like the agent binary, no
  bundle signature) that use the same manifest, settings, supervision and reporting. Register an
  `IBuiltInPlugin` in `Program.cs`. Built-in ids (`heimdall.*`) cannot be taken by an installed bundle.
* **Lua plugins** (`runtimeType: "Lua"`) are installed bundles whose entrypoint is a Lua script: the agent runs it
  in-process in its Lua sandbox, with a native API (PLC values, telemetry, events, state, files, HTTP) gated by the
  plugin's capabilities, as a command or a service plugin (section 7, reference [`docs/api/LUA_AGENT_API.md`](../api/LUA_AGENT_API.md)). Every
  other runtime type is a process plugin, as before.

## 2. Manifest schema 2

All new fields are optional, so every schema-1 manifest (and `PluginPackageRecord.ManifestJson` stored by
older backends) still deserializes, validates and installs. `PluginManifestRules` (in `Heimdall.Contracts`, usable
by the backend too) normalizes and validates.

**Plugin ids** are lower-case slugs (`PluginIds`): `a-z`, `0-9`, `.`, `_` and `-`, starting with a letter or digit,
no trailing dot, at most 64 characters, no Windows device name. The backend refuses another id at registration, the
agent at install, in `PLUGIN_CONTROL`, `UNINSTALL_PLUGIN` / `EXECUTE_PLUGIN` and on the `/api/plugins/{id}` routes
(trimmed and lower-cased first; anything else is `InvalidInput` / 400), and it does not load a stored plugin with such
an id. Dependency ids follow the same rule.

```json
{
  "pluginId": "spindle-vibration",
  "name": "Spindle vibration collector",
  "version": "1.3.0",
  "entrypoint": "run.sh",
  "targetOs": "Linux",
  "manifestSchemaVersion": 2,
  "kind": "Service",
  "capabilities": ["network", "plc.read", "localapi", "fs.read:/var/lib/recipes"],
  "minAgentVersion": "1.2.0",
  "maxAgentVersion": null,
  "dependencies": [ { "pluginId": "heimdall-python-runtime", "minVersion": "3.11.0" } ],
  "service": { "restartPolicy": "OnFailure", "autoStart": true, "healthCheckIntervalSeconds": 30, "unhealthyThreshold": 3 },
  "configurationSchema": {
    "properties": {
      "sampleRateHz": { "type": "integer", "default": 1000, "minimum": 1, "maximum": 20000 },
      "endpoint":     { "type": "string" },
      "apiToken":     { "type": "string", "secret": true }
    },
    "required": ["endpoint"]
  }
}
```

| Field | Schema-1 / absent | Meaning |
| --- | --- | --- |
| `manifestSchemaVersion` | 1 | A manifest newer than the agent understands (> 2) is refused. |
| `kind` | `Command` | `Command` or `Service`. |
| `capabilities` | legacy set (below) | What the plugin may access (§3). Schema 2 without the field = none. |
| `minAgentVersion` / `maxAgentVersion` | none | Semantic versions; checked at install, rollback and every start. |
| `targetOs` | `Any` | Existing field, now enforced (`Windows`, `Linux`, `Any`). |
| `dependencies` | none | Other plugins (installed or built-in) with a minimum version. |
| `service` | defaults | Restart policy `Always` / `OnFailure` (default) / `Never`, auto start, health check interval (0 = the agent default, at most 86,400 s) and unhealthy threshold (0 = the default, at most 1,000); values outside are refused at registration and install. |
| `configurationSchema` | none | Types `string`, `integer`, `number`, `boolean`, `array` (of strings); `default`, `enum`, `minimum`, `maximum`, `secret`, `required`. Without a schema the values are passed through unchecked (schema 1). |
| `runtimeType` | `Python` | Informational for process plugins (the entrypoint's extension picks the interpreter); `Lua` (case-insensitive) makes it a Lua plugin (section 7). |
| `lua` | defaults | Lua plugins only: `tickIntervalMs` (100 to 86,400,000; 0 = 1,000), `callBudgetMs` (10 to 30,000; 0 = 1,000), `memoryMb` (0 to 256; 0 = 32). Values outside are refused at registration and install. |

**The signed manifest is authoritative.** For a double-signed bundle the agent takes the manifest and files
from the signed package (`PayloadBase64`), not from the unsigned copy next to it, at install and again at every
load of a stored bundle, so nobody can strip or add a declared capability, change the kind or the confinement level
after signing, also not by editing the stored bundle.

## 3. Capabilities and their enforcement

| Capability | Grants |
| --- | --- |
| `network` | Outbound network access. |
| `network.loopback` | Local services only (e.g. the browser DevTools port). |
| `fs.read[:<path>]`, `fs.write[:<path>]` | Files below the path (unscoped = anywhere). The plugin's own data directory is always writable. A Lua plugin's scope needs a scoped entry in the policy and never reaches system directories (section 7). |
| `plc.read`, `plc.write` | `plc.read`: PLC values through the agent's drivers. `plc.write` (Lua plugins only): write into the command inbox (`stCommand`) of the Heimdall bridge block on an ADS PLC, and nowhere else (`Ads.BridgeInstance`; `docs/api/LUA_AGENT_API.md` 4.6); every attempt is audited (event source `AgentPlcWrite`). `plc.write` is never in the default policy. |
| `localapi` | The local extension API: the process receives `HEIMDALL_AGENT_URL` and `HEIMDALL_EXTENSION_KEY`. Telemetry and events posted there are forwarded to the backend on the device's MQTT topics, from bounded queues that drop the oldest entries first (10,000 points / 1,000 events, 4 MiB each; `docs/api/API_REFERENCE.md` §6.1). |
| `display` | Windows / UI on the interactive desktop. |
| `process` | Start further processes. |
| `secret:<name>` | A named agent secret (`HEIMDALL_<NAME>` from the agent's environment, e.g. `secret:terminal-token` = `HEIMDALL_TERMINAL_TOKEN`; used by the built-in kiosk plugin). A Lua plugin's `agent.secret(name)` reads `HEIMDALL_PLUGIN_SECRET_<NAME>` instead, never the agent's own secrets; a process plugin gets `HEIMDALL_PLUGIN_SECRET_<NAME>` in its environment (and no other plugin secret). |

Schema-1 manifests get the **legacy set** `network`, `fs.read`, `fs.write`, `process` - what an unrestricted
child process could always do. They do not get the extension key, PLC access or secrets.

The agent's policy is `AllowedPluginCapabilities` in `agent.json`, default
`network, network.loopback, fs.read, fs.write, plc.read, localapi, display, process, secret:terminal-token`.
A grant without scope covers the scoped forms; `*` covers everything; `..` in a scope never matches. Exception: a
**Lua** plugin's `fs.read:<dir>` / `fs.write:<dir>` is covered only by a scoped policy entry of the same name
(`fs.write:/var/lib/recipes`), not by `*` or the unscoped default entries (section 7, security review r8 F1).
A remote configuration update (`UPDATE_CONFIG` / `SET_MASTER_POLICY`) may narrow the list but not widen it
(like `AllowUnsignedPlugins`); widen it in `agent.json` on the host.

Enforcement points:

1. **Install / rollback**: a plugin declaring anything outside the policy is refused (`PluginExecutionDenied`).
2. **Every start / execution**: the host and `ExecutePluginAsync` re-check the policy, the agent version, the
   OS, the dependencies and the configuration. A plugin whose capability was revoked is stopped and reported
   `Failed` with the reason.
3. **Plugin context** (built-in plugins): `PluginContext.GetSecret`, `.Processes`, `MayRead` / `MayWrite`
   and `Require(...)` throw `PluginCapabilityException` for anything not granted.
4. **Process plugins**: the environment is scrubbed (`HEIMDALL_AGENT_KEY`, `HEIMDALL_MASTER_PRIVATE_KEY`,
   `HEIMDALL_ENCRYPTION_KEY`, `HEIMDALL_LOCAL_API_KEY`, `HEIMDALL_EXTENSION_KEY`, `HEIMDALL_TERMINAL_TOKEN`, and
   every plugin secret `HEIMDALL_PLUGIN_SECRET_*`); the extension key is handed over only with `localapi`, and a
   plugin secret only for a granted `secret:<name>`: `secret:api-token` passes `HEIMDALL_PLUGIN_SECRET_API_TOKEN`,
   no other.
5. **Lua plugins**: every function of the Lua API checks the granted capabilities at the call and answers `nil, reason`
   without one (section 7).

### OS-level confinement of process plugins

The confinement depends on the plugin, so the plugin declares it in its signed manifest:

```json
"Confinement": { "Level": "strict" }
```

| Level | Meaning |
| --- | --- |
| `standard` (also when the field is missing) | No new privileges, private temporary directory, the operating system directories and home directories read-only, kernel interfaces protected; the network follows the capabilities. |
| `strict` | Additionally the whole file system is read-only except the plugin's data directory and its `fs.write:<path>` scopes, home directories are hidden except declared paths, devices are closed, no capabilities, restricted namespaces and system calls, and without `process` no further process (Windows). |
| `none` | No OS confinement. The manifest is supplied by the plugin, so this only takes effect on agents whose own configuration sets `AllowUnconfinedPlugins`. |

What the capabilities imply: `network` leaves the network open; `network.loopback` or `localapi` allow the local host
only; neither closes it. `fs.write:<path>` makes that path writable under `strict`, `fs.read:<path>` below a home
directory makes it visible; an unscoped `fs.write` means "anywhere the account may write" (the system directories stay
read-only). Scopes of a confined plugin must be absolute paths without `..` (`PluginManifestRules.Validate`). At every level
the sandbox (the staged code) is read-only for the plugin and is rebuilt from the signed files for every start and
execution, without following links; the plugin writes to its data directory (`HEIMDALL_PLUGIN_DATA_DIR`).

**Linux** (`PluginConfinementPlanner`): the process is started as a transient systemd service named after the plugin,
`systemd-run --quiet --collect --wait --pipe --service-type=exec --unit=heimdall-plugin-<id> -p ...`; before each start
(and each command execution) a unit of that name that is still running, e.g. after an agent crash, is stopped and
awaited, so a confined plugin never runs twice. The unit runs the plugin as the unprivileged system account
`heimdall-plugin` (`User=` / `Group=`; `install-service.sh` and the package's `sysusers.d` entry create it, a host
without it refuses confinement) with an empty `CapabilityBoundingSet=`, `NoNewPrivileges`, `PrivateTmp`,
`ProtectSystem=full|strict`, `ProtectHome=read-only|tmpfs`, `ReadWritePaths` / `BindPaths` / `BindReadOnlyPaths` from
the plugin's directories and `fs.*` scopes, and `IPAddressDeny=any` (with `IPAddressAllow=localhost` for loopback)
unless `network` is declared. `standard` adds `SystemCallFilter=~@clock @cpu-emulation @debug @module @mount @obsolete
@privileged @raw-io @reboot @swap` (a refused call fails with `EPERM`); `strict` adds `PrivateDevices`,
`RestrictNamespaces`, `SystemCallFilter=@system-service` and `PrivateNetwork` without any network capability. Every
plugin shares the account, so each sees only its own data directory of the agent's plugin tree
(`TemporaryFileSystem=<tree>:ro` with that directory bound back in). Before each start the agent hands the data
directory (0700) and `config.json` to the account with `lchown`, which never follows a link (what earlier root runs
left there is handed over once, recorded in `.data-owner`). Scopes with whitespace, `:` (other than a Windows drive),
quotes, `%`, a backslash in a Unix path or control characters are refused, since a unit property would split or
reinterpret them; the agent's own paths with a space are quoted. The environment is passed by name
(`--setenv=NAME`), so the extension key never appears on a command line; stopping the plugin also stops the unit.
Creating system units needs root: the packaged unit (`packaging/agent/heimdall-agent.service`) runs the agent as
`heimdall-agent`, so confined plugins are refused there with that reason unless `AllowUnconfinedPlugins` runs them
unconfined; the root unit of the Arch package (`deployment/agent/heimdall-agent.service`) can confine them.

**Windows**: the process is placed in a Job object (kill on close, die on unhandled exception; `strict`: one process
unless `process` is declared, UI restrictions unless `display`); a process the agent cannot place in its Job object
is killed before the failure is reported. A Job object cannot restrict the network or the file
system. So on Windows `standard` is applied only for plugins that declare `network`, and `strict` never: enforcing
those needs the plugin to run under a dedicated low-privilege account (ACLs on its directories, a firewall rule for
the account) or in an AppContainer (no `internetClient` capability, explicit ACL grants for its SID), which the agent
does not set up yet (`docs/TODO/agent.TODO.md`).

**Fail closed.** A plugin whose declared confinement this host cannot apply (Linux agent not running as root, no
systemd, the Windows cases above, another OS) is not installed and not started; the reason is in the install result
and the plugin's status. `AllowUnconfinedPlugins: true` in the agent's `agent.json` (a remote configuration update
cannot turn it on) runs such plugins, and `none` plugins, with whatever can be applied; the status then says
`unconfinedByPolicy` and lists what is not enforced. The applied confinement is part of a process plugin's status
(`confinement: { level, mechanism, applied, unconfinedByPolicy, account, properties | job, notEnforced, refusal }`): a
service plugin's as its runtime reports it, a command plugin's as its executions are planned; built-in plugins run
inside the agent and report none.

**Review.** `POST /api/v1/plugin/inspect` (`PluginManagement`) reads a package without registering it and returns the
manifest, its problems, the effective capabilities and the confinement summary (level, network, paths, what that
implies); `POST /api/v1/plugin/signed` validates the manifest before countersigning and repeats the summary.

Not verified on a real host: the confined start itself. The development machine has no root, so the systemd unit was
never started, and the Job object code was not executed (Linux). The level and capability mapping and the
`systemd-run` command line are unit-tested (`PluginConfinementTests`).

## 4. Lifecycle, versioning, rollback

* **Persistence**: installed bundles live in `<state>/plugins/<id>/versions/<version>.json` (as received,
  signatures included, atomic writes) with `plugin.json` naming the current and previous version. Both are written
  with `RestrictedFile`: mode 0600 on Linux; on Windows an explicit ACL for SYSTEM, Administrators and the service
  account with inheritance removed. Files an older agent wrote are restricted when the store loads them.
* **Load at start**: each stored bundle is re-verified - the double signature against the trusted CAs as of
  its countersignature time (so a later certificate expiry does not uninstall it), or dev mode for unsigned
  ones - and loaded as signed (manifest and files from the signed package). A bundle that no longer verifies (e.g.
  the CA was removed from `TrustedCaCertificatesPem`) is not loaded. A plugin stored in more than one directory is
  loaded once, from the one installed last (the others are named in the log); an uninstall deletes them all.
* **Upgrade**: installing a higher version replaces the current one and keeps it as the previous version.
  The same version re-installs in place. A **lower version is refused** (a replayed old, vulnerable but
  validly signed bundle cannot downgrade a plugin); use rollback or uninstall first.
* **Rollback** (`PLUGIN_CONTROL rollback`, `POST /api/plugins/{id}/rollback`): swaps current and previous, so a
  rollback can itself be undone. Only two versions are kept on disk.
* **Uninstall**: stops a running service plugin, deletes the stored versions and the sandbox.

### Supervision of service plugins

`SupervisedPlugin` runs one plugin; options come from the manifest's `service` section and `agent.json`:

| Setting | Default |
| --- | --- |
| Restart delay | `PluginRestartBackoffSeconds` (2 s), doubling per consecutive failure up to `PluginRestartBackoffMaxSeconds` (300 s) |
| Failure count reset | after a run of 60 s |
| Crash-loop limit | `PluginMaxConsecutiveFailures` (0 = keep retrying at the maximum delay); then `Failed` until started again |
| Health check | `service.healthCheckIntervalSeconds` (30 s; 0 to 86,400), `service.unhealthyThreshold` (3; 0 to 1,000) failures in a row = hang: the instance is stopped as below and restarted |
| Restart policy | `OnFailure`: a clean exit (code 0) is final; `Always`: every exit restarts; `Never` |
| Stop | see below |

**What a stop does** (operator stop, restart, configuration or version change, disable, uninstall, a revoked
capability, a hang, agent shutdown): the run is cancelled.

* **Process plugins get no grace period.** The cancellation kills the process tree at once (`TerminateProcess` on
  Windows, `SIGKILL` on Linux); a confined Linux plugin's transient unit is then stopped with
  `systemctl stop`. A plugin cannot flush buffers or close sessions on a stop: write data as it goes.
* **Built-in plugins** (the kiosk browser closes its browser, which is killed after 5 s) get `StopTimeout` (15 s) to
  end; a run still going then is killed and gets `KillTimeout` (5 s) more.
* A run that still lives after that stays `Stopping` and is never started a second time next to itself (a restart or
  a changed version waits); it becomes `Stopped` once it has ended.

**Command plugins** run once per `EXECUTE_PLUGIN` with `PluginExecutionTimeoutSeconds`; the timeout kills the process
tree. One execution per plugin runs at a time (a second is refused while the first runs). Each output stream keeps its
first 64 Ki characters (the rest is read and discarded; the kept text says how much was cut).

A runtime that cannot even be created (invalid configuration, missing capability) is `Failed` immediately
and not retried in a loop; it is started again when its version or configuration changes. A plugin blocked by a
disable, a revoked capability, an incompatibility or a missing dependency is started again (as a new plugin) as soon
as that is lifted. An operator stop (`stop`) sticks until `start` / `restart` (it is not persisted across agent
restarts).

States: `Installed` (command plugin or service not started), `Disabled`, `Starting`, `Running`,
`BackingOff` (with `nextRestartUtc`), `Stopping`, `Stopped`, `Delegated` (the visible part runs elsewhere,
see §6), `Failed` (with the reason).

## 5. Configuration, control and status

**Settings** live in `agent.json`:

```json
"Plugins": {
  "spindle-vibration":     { "Enabled": true, "Configuration": { "endpoint": "opc.tcp://plc:4840", "sampleRateHz": 2000 } },
  "heimdall.kiosk-browser": { "Enabled": true, "Configuration": { "mode": "Headless", "baseUrl": "https://heimdall.plant.local", "stationId": "OP10-LOAD" } }
}
```

`Enabled` defaults to on for installed plugins and off for built-ins. Values are validated against the schema
(changes through the APIs are refused with the reason; a hand-edited invalid value makes the plugin `Failed`
with the reason). Secret values (`secret: true`, or a name containing token / secret / password / key) are
returned as `***` by every API and never logged. A built-in plugin can refuse a configuration its schema cannot rule
out (`IBuiltInPlugin.ValidateConfiguration`, given the effective values with the defaults applied): the change is
refused with its reasons before anything is saved; enabling or disabling alone is not checked, so a plugin can always
be switched off. The kiosk browser checks this way what it would refuse at its start: `baseUrl`, `stationId`, the
modes, `extraArguments`, `devToolsPort`, `dock`, and a `browserPath` outside the standard locations (a standard location
without a browser is left to the start, like `userDataDir`, which needs the plugin's data directory).

A process plugin reads its effective configuration, secret values included in clear text, from the file named by
`HEIMDALL_PLUGIN_CONFIG_FILE` (`<state>/plugins/<id>/data/config.json`, rewritten at every start). It is written with
`RestrictedFile`: mode 0600 on Linux, handed to the `heimdall-plugin` account for a confined plugin; on Windows an
explicit ACL for SYSTEM, Administrators and the service account with inheritance removed. The plugin's own data files
and the staged copies of its code are not restricted file by file: they take the permissions of their directories.
On Windows the state directory is closed to ordinary users only where the installer restricted
`%ProgramData%\Heimdall` (`install-service.ps1`, the MSI); the staged code lies in `<install dir>\sandboxes`, which
keeps the Program Files permissions (readable by local users; the code is not secret). On Linux the tarball install
makes `/var/lib/heimdall-agent` 0750 for the service account; the Arch package's root unit leaves systemd's 0755, and a
confined plugin's data directory is 0700 for the `heimdall-plugin` account.

**Control:**

| Where | What |
| --- | --- |
| Backend | `POST api/v1/AgentCommand/{clientPcId}/plugin-control` (EndpointConfigManagement) queues the signed `PLUGIN_CONTROL` command: `{ "pluginId", "operation": "start" \| "stop" \| "restart" \| "rollback" \| "configure" \| "action", "enabled", "configuration", "actionName", "arguments" }`. The command result carries the plugin status. Install / uninstall / execute stay `INSTALL_PLUGIN` / `UNINSTALL_PLUGIN` / `EXECUTE_PLUGIN`. |
| Local API (open reads) | `GET /api/plugins`, `GET /api/plugins/{id}` (status, manifest, redacted configuration), `GET /api/kiosk`. |
| Local API (`X-Heimdall-Local-Key`) | `POST /api/plugins/{id}/start\|stop\|restart\|rollback`, `PUT /api/plugins/{id}/settings` `{ enabled, configuration }` (values merge; `null` removes one), `POST /api/plugins/{id}/actions/{action}`, `GET /api/kiosk/screenshot`. |

**Pushing from the web app.** *Agent Plugins* (`/dashboard/plugins`, `PluginManagement`: engineering roles and
platform administrators, not the plant director) has a *Push* action per registered plugin. It lists the client
PCs (filter by name, host or operating system; online, never reported; what each agent already reports for the
plugin), shows the plugin's declared confinement, and after a confirmation calls
`POST api/v1/plugin/{id}/push/agent/{clientPcId}` once per chosen client PC. The answer `{ message, commandId }` names
the queued command (the same id as in `GET api/v1/AgentCommand/{clientPcId}`, where its summary reads
`Install plugin <id> <version>` and `createdBy` is the pushing user). The result is worded by what is known:

| Shown | Meaning |
| --- | --- |
| Queued | The server stored a signed `INSTALL_PLUGIN` command; the agent has not fetched it yet (an offline agent gets it with its next report). |
| Delivered | The agent fetched the command (`GET api/v1/AgentCommand/{clientPcId}`) and has not reported its outcome yet (an agent too old to report outcomes never does). This does not say the plugin is installed. |
| Run by the agent | The agent reported that it ran the install command (status `completed`), with its message. |
| Failed | The agent reported that the install command failed or was rejected (status `failed`), with its reason, e.g. a signature or clock rejection. |
| Expired | The command expired before the agent fetched it (status `failed`, result `expired`). |
| Not queued | The server refused (no signing key: 503; unknown plugin or a client PC that never reported a machine identifier: 404), with its reason. |
| Agent reports *version* installed | The agent's own report (`plugin:<id>`) shows the pushed version, and did not before the push. Only this says "installed". |
| Agent refused it | The agent reports the pushed version with a confinement refusal. |

Before pushing, a target is marked *Will refuse* where the rules above already decide it (a `none` plugin
anywhere; on Windows a `strict` plugin, or a `standard` one without the `network` capability) or where the agent
has reported that it could not confine another plugin; *Runs unconfined* when such an agent has shown that it
sets `AllowUnconfinedPlugins`. For every other target the server cannot know (a Linux agent that does not run as
root refuses, and says so in its next report), and the dialog says that instead of promising. Each result links
to the client PC's page, *Software* tab, where the reported plugins and their applied confinement are.
Each result row follows the command the push answered (`commandId`), names its short id and who queued it
(`createdBy`), and links to the client PC's *Commands & events* tab, where the command is listed as
`Install plugin <id> <version>`. Only against a backend that answers no `commandId` does the dialog take the
first `INSTALL_PLUGIN` command created since the push instead, and the row then says it was matched by time
(two overlapping pushes to one client PC cannot be told apart that way).

**Status reporting**: every installed plugin and every enabled built-in is reported in the regular agent report
as an inventory component `plugin:<id>` (technology `HeimdallPlugin`, type `Plugin`, data =
`PluginStatusReport`: version, previous version, kind, state, health, restarts, consecutive failures, last
exit code / error, capabilities, plugin-specific extra fields). The backend stores it with the client PC's
components (no schema change). `GET /api/status` lists the plugins in short form.

## 6. Kiosk browser (`heimdall.kiosk-browser`)

The station terminal page `/terminal/machine/<station>` (the page `Start-HeimdallTerminal.ps1` opens) in a
Chromium-family browser that the agent launches, controls over the Chrome DevTools Protocol and supervises.

### Modes

| `mode` | Browser | Use |
| --- | --- | --- |
| `Headless` (default) | `--headless=new`, 1920x1080, no window | Unattended clients: keeps the terminal session warm, screenshots / remote view for support, monitoring. **A headless browser shows nothing on the screen.** Operators who need to see the terminal need `Kiosk` or `App`. |
| `Kiosk` | `--kiosk` (Edge: `--edge-kiosk-type=fullscreen`), full terminal view | IPC without an HMI, dedicated terminal screen. |
| `App` | `--app=<url>`, overlay layout (`?overlay=1`), 420x700 docked right (`dock`, `windowX/Y`, `windowWidth/Height`), always on top (`topmost`, tray runner on Windows) | Next to / over the machine HMI, as today's tray script. |

### Where the browser runs

A Windows service runs in **session 0**, which has no access to the operator's desktop: a window the service
opened would be invisible. Therefore:

* `Headless` always runs directly under the agent (service).
* `Kiosk` / `App` with `visibleLaunch: "Auto"` (default) run under the agent only when it can show windows
  (Windows: interactive, not a service; Linux: `DISPLAY` / `WAYLAND_DISPLAY` set - e.g. an agent started in
  the desktop session). Otherwise the plugin is **`Delegated`**: the tray runner (`HeimdallTrayRunner.ps1`,
  started in the user's session at logon) asks `GET /api/kiosk/launch-spec` and opens the window through
  `Start-HeimdallTerminal.ps1`, with the DevTools port in the spec. Nothing authenticates the agent to the tray, so
  the tray uses the spec only while the `HeimdallAgent` service alone listens on the agent's port
  (`Get-NetTCPConnection` -> owning process -> the service's process id; `-AgentServiceName` for another service
  name), and starts only `msedge.exe` / `chrome.exe` under Program Files or a browser from its own list. The agent
  sends the token to that window only while the process listening on the DevTools port is `msedge.exe` /
  `chrome.exe` from Program Files in an interactive session (owner of the listening socket; a Windows check, so an
  agent elsewhere never delivers it in this mode). Each new window showing the terminal URL without a token (or a
  blank page) is navigated to the token URL once and remembered; other pages are never touched. The agent then monitors that browser over
  the loopback DevTools port (health in the status, `reload` / `navigate` / `screenshot` work), and the tray
  re-opens the window when it is gone (every 15 s check, back-off up to 5 min). `visibleLaunch: "Tray"` /
  `"Agent"` force either side.

### Launch, control, supervision

1. Locate the browser: Edge, Chrome, Chromium in their standard locations
   (Windows: Program Files (x86) / Program Files / LocalAppData; Linux: `/usr/bin/microsoft-edge*`,
   `/opt/microsoft/msedge/msedge`, `/usr/bin/google-chrome*`, `/opt/google/chrome/chrome`, `/usr/bin/chromium*`,
   `/snap/bin/chromium`, then `microsoft-edge` / `google-chrome` / `chromium*` on `PATH`); `browser` picks the
   preferred family. `browserPath` selects one of exactly these locations: any other path is refused (a remote
   `PLUGIN_CONTROL configure` can set it, and the agent must not start a program of the sender's choice). On
   Linux a browser elsewhere can be linked as `/usr/local/bin/chromium`.
2. Close a browser of an earlier run that still holds the profile (orphan from a crashed agent): the profile's
   `DevToolsActivePort` names its port and browser id, and only an endpoint answering with that id is closed (the
   start is refused while it does not go). Whatever else answers on some port is left alone.
3. Start with a dedicated profile (`userDataDir`, default `<state>/plugins/heimdall.kiosk-browser/data/browser-profile`),
   `--remote-debugging-port=0` (loopback; the browser picks a free port and writes it with its browser id into
   `DevToolsActivePort` in the profile), first-run / translate / crash-bubble suppression and the terminal URL without the token
   (not `about:blank`: Edge opens `--app=about:blank` as an ordinary tabbed window).
4. Wait until `GET http://127.0.0.1:<port>/json/version` on the port named in `DevToolsActivePort` answers with that
   browser id (a process that holds a port is never taken for the kiosk's browser), then `Page.navigate` to the
   terminal URL with the token. DevTools commands never follow a WebSocket URL to another port.
5. Health every 15 s: `/json/version` answers and a page target exists; 3 failures = hung, restart.
   A browser exit (any code) is restarted with back-off (`restartPolicy: Always`).
6. Stop: `Browser.close` over DevTools, then kill after 5 s.

Actions (`POST /api/plugins/heimdall.kiosk-browser/actions/{action}` or `PLUGIN_CONTROL action`): `reload`
(`{ "ignoreCache": true }`), `navigate` (`{ "url": ... }`, same origin as `baseUrl` only; without a URL: back
to the terminal page), `screenshot` (PNG; `GET /api/kiosk/screenshot`), `status`.

### Token handling

The workstation token comes from the plugin configuration (`token`, a secret) or `HEIMDALL_TERMINAL_TOKEN` in
the agent's environment (capability `secret:terminal-token`). It is

* **never on the browser command line** when the agent launches the browser (it is navigated to over
  DevTools; the command line is visible to every local user in the process list),
* **never logged** (URLs and arguments are logged with `token=***`; the status shows the redacted URL),
* **never returned** by the open APIs: `GET /api/kiosk/launch-spec` never carries it (the tray sends no local
  API key there); when the agent holds a token it navigates the tray's window to the token URL over DevTools
  (`agentNavigates` in the spec),
* **never added by the tray**: `Start-HeimdallTerminal.ps1` puts no token of its own on the browser's command
  line when it starts the agent's spec (a token only in the operator's session is not used; configure it for the
  agent).

DevTools caveat: any process on the machine can connect to the loopback DevTools port and thereby control the
browser (and read the page URL including the token). That is acceptable on a single-purpose IPC; on shared
machines use a firewall rule / dedicated account, or wait for the pipe transport (`docs/TODO/agent.TODO.md`).

### Linux notes

Headless needs no display server. The packaged unit (`packaging/agent/heimdall-agent.service`) runs the
agent as the unprivileged `heimdall-agent` user with `NoNewPrivileges` and `ProtectHome=read-only`; Chrome's
sandbox then relies on unprivileged user namespaces (restricted by AppArmor on Ubuntu 24.04+). Where it cannot
start, set `noSandbox: true` (the browser only loads the Heimdall site) or allow user namespaces for the
browser. An agent running as root gets `--no-sandbox` automatically (Chrome refuses to start as root without
it), with a warning in the log. Verified with Chrome as a normal user (`KioskBrowserRealChromeTests`), not yet
under the packaged unit (`agent.TODO.md`).

### Configuration reference

| Key | Default | |
| --- | --- | --- |
| `mode` | `Headless` | `Headless`, `Kiosk`, `App` |
| `baseUrl` | `HEIMDALL_WEB_URL` | Heimdall web front end (http/https) |
| `stationId` | `HEIMDALL_STATION_ID` | Machine id or custom identifier |
| `token` | `HEIMDALL_TERMINAL_TOKEN` | Workstation token (secret) |
| `overlay` | App: true, else false | `?overlay=1` |
| `browserPath`, `browser` | auto, `Auto` | One of the standard browser locations (step 1; any other path is refused) / preferred family (`Edge`, `Chrome`, `Chromium`) |
| `userDataDir` | plugin data dir | Dedicated profile; must lie inside `<state>/plugins/heimdall.kiosk-browser/data` (the agent creates it and, for a LocalService browser, grants LocalService modify rights on it), anything else is refused |
| `devToolsPort` | 9230 | Loopback DevTools port of the window the tray opens (0 = 9230); a browser the agent starts picks its own port |
| `windowWidth`, `windowHeight`, `windowX`, `windowY`, `dock`, `topmost` | per mode | App window geometry |
| `visibleLaunch` | `Auto` | `Auto`, `Agent`, `Tray` |
| `trayAutoLaunch` | true | Tray opens / re-opens the window |
| `noSandbox` | false | `--no-sandbox` (added automatically when running as root on Linux) |
| `extraArguments` | none | Additional switches from a fixed list: `--disable-gpu`, `--force-device-scale-factor=<n>`, `--lang=<tag>`, `--accept-lang=<tags>`, `--autoplay-policy=<policy>`, `--kiosk-printing`, `--start-maximized`, `--start-fullscreen`, `--disable-notifications`, `--disable-smooth-scrolling`, `--force-dark-mode`, `--hide-scrollbars`, `--mute-audio` (values: letters, digits, `. , _ -`). Anything else is refused: Chromium has switches that start other programs or load code |

Example (enable the headless kiosk on a client PC):

```json
"Plugins": {
  "heimdall.kiosk-browser": {
    "Enabled": true,
    "Configuration": { "mode": "Headless", "baseUrl": "https://heimdall.plant.local", "stationId": "OP10-LOAD" }
  }
}
```

or remotely: `POST api/v1/AgentCommand/{clientPcId}/plugin-control` with
`{ "pluginId": "heimdall.kiosk-browser", "operation": "configure", "enabled": true, "configuration": { ... } }`.

## 7. Lua plugins

A Lua plugin is an installed, double-signed bundle whose manifest says `"runtimeType": "Lua"` and whose entrypoint is a
`.lua` file of the package. The agent does not start a process for it: `LuaPluginEngine`
(`src/agent/Heimdall.Agent.Daemon/Infrastructure/Plugins/Lua/`) runs the script in-process, in the hardened MoonSharp sandbox
the backend's automation scripts use (`src/shared/lua-sandbox`, project `Heimdall.Lua.Sandbox`, shared by `Heimdall.Shared.Lua` and
the agent), and gives it a native API whose every privileged function checks the plugin's granted capabilities. The
complete API, with arguments, results, capabilities and failure behaviour, is [`docs/api/LUA_AGENT_API.md`](../api/LUA_AGENT_API.md),
the agent chapter of the [Lua reference](../api/LUA_REFERENCE.md) (design guide and reviewer checklist: its section 7);
this section is the model.

**Why.** Plant-specific logic on the edge (derived values from PLC points, local plausibility checks, small
integrations) no longer needs an interpreter on the client PC, a process per plugin or the local HTTP API: the script
calls the agent's functions directly, the agent bounds its time and memory per call, and the capability policy applies
function by function. The local REST API (`/api/plugins`, the extension API) and the backend REST API stay as they are,
for process plugins and custom reporting.

### Manifest

| Field | Lua plugin |
| --- | --- |
| `runtimeType` | `Lua` (case-insensitive). Any other value, or none, is a process plugin: every existing manifest keeps its meaning. |
| `entrypoint` | A relative `.lua` path inside the package, without `..` (`main.lua`). Other modules are `require`d from the package. |
| `kind` | `Command` (one run per `EXECUTE_PLUGIN`) or `Service` (supervised, event handlers). |
| `capabilities` | As for every plugin (section 3). `process` and `display` are refused for a Lua plugin (no Lua function uses them); file scopes must be absolute without `..` at every confinement level. |
| `lua` | Optional budgets: `tickIntervalMs`, `callBudgetMs`, `memoryMb` (section 2). |
| `confinement` | Not used: no OS confinement applies to a script inside the agent; the Lua sandbox does. The status says so (`mechanism: "lua-sandbox"`). |

`PluginManifestRules.Validate` checks these at registration (`POST /api/v1/plugin/signed`, `/inspect`) and at install;
`PluginConfinementSummary` describes a Lua plugin's network and file access for the reviewer before countersigning.

### Lifecycle

* **Install, upgrade, rollback, uninstall, settings, dependencies, compatibility**: exactly as every installed plugin
  (sections 4 and 5). The OS confinement check is skipped for Lua plugins; an agent without the Lua runtime refuses them.
* **Command plugins**: `EXECUTE_PLUGIN` loads the entrypoint, calls `main(args)` when it is defined and returns the
  print output plus the JSON of the return value. One run per plugin at a time; budget `PluginExecutionTimeoutSeconds`.
* **Service plugins**: `PluginHost` supervises them like process and built-in service plugins (`SupervisedPlugin`:
  restart policy, back-off, crash-loop limit, health checks, stop on disable / uninstall / revoked capability / agent
  shutdown). `LuaServicePluginRuntime` runs the top-level code, `on_start()`, then `on_tick(dt)` every
  `lua.tickIntervalMs`, `on_telemetry(sample)` for changed PLC points (`plc.read`), `on_action(name, args)` for plugin
  actions (`POST /api/plugins/{id}/actions/{action}`, `PLUGIN_CONTROL action`), and `on_stop()` (at most 2 s) when it is
  stopped. Calls never overlap.
* **Failures**: an error while loading or in `on_start`, and every budget overrun (time, memory, a host call that does
  not return within the budget plus 2 s), end the run as a crash: back-off and restart, then `Failed` as a crash loop
  after `PluginMaxConsecutiveFailures`. The health check reports a dead or stuck instance as unhealthy. A Lua error in
  `on_tick`, `on_telemetry` or `on_action` is reported and the plugin keeps running.
* **Stop**: a stop cancels a running call at its next instruction check (every 1,024 instructions); a call blocked in a
  host call (an HTTP request) ends with its own timeout, which never exceeds the call budget. A run that does not end is
  abandoned after the stop timeout (`Kill`): its instance is dead and nothing runs on it again.

### Security

* **Only signed code.** A Lua plugin comes from a verified bundle; its script is the signed package's file (section 2,
  "The signed manifest is authoritative"), loaded from memory, not from the sandbox directory. An unsigned bundle runs
  only in plugin dev mode of a dev build, as a process plugin would; release builds contain no other path that runs Lua
  (no "run this snippet" endpoint).
* **Sandbox** (shared with the backend): no `os`, `io`, `debug`, `package`, `load*`, `dofile`, `coroutine`, `pcall`,
  metatables, raw access, `collectgarbage`, `string.dump`; no CLR object reaches the script (plain values and fresh
  tables only); precompiled bytecode refused; time, allocation and callback-depth budget per call (`LuaSandboxGuard`),
  bounded `string.rep`. `require` loads only the plugin's own package files.
* **Capabilities, per function.** `plc.*` needs `plc.read` (`plc.write` for `plc.write` / `plc.command`, which write only into the
  command inbox of the Heimdall bridge block of an ADS driver, are audited, rate-limited and refused without an audit path);
  `telemetry.emit`, `telemetry.latest`, `events.emit` need `localapi` (they take the extension API's path: its bounded
  queues and MQTT forwarding) and are rate-limited per plugin; `http.request` needs `network` (any host) or
  `network.loopback` / `localapi` (the local host, checked on the resolved address at connect, no redirects);
  `agent.secret(name)` needs `secret:<name>` and reads `HEIMDALL_PLUGIN_SECRET_<NAME>` (the agent's own `HEIMDALL_*`
  secrets, the kiosk token included, are out of its reach). A missing capability answers `nil, reason` and is logged once; nothing
  raises. `agent`, `log`, `time`, `json`, `kv`, `system` and the plugin's own data directory need none.
* **Files.** A Lua plugin runs with the agent's rights and no OS confinement, so it is narrower than a process plugin:
  only **scoped** `fs.read:<dir>` / `fs.write:<dir>` grants open paths beyond its data directory (the unscoped forms open
  nothing), and each scope must be named by a scoped entry of `AllowedPluginCapabilities` (`*` and the unscoped
  default entries do not cover it). The agent's configuration, state, spool and install directories stay closed
  whatever a scope covers; the operating system's directories (`/etc`, `/proc`, `/sys`, `/dev`, `/usr`, `/root`,
  `/home`, ...; `C:\Windows`, `Program Files`, `C:\Users`, `C:\TwinCAT`, ...) stay closed unless the policy names a
  directory inside them; no link is followed (outside the data directory: none from the volume root on). The plugin's
  status reports `confinement.applied: false` and lists its file scopes under `notEnforced`
  ([LUA_AGENT_API.md 4.10](../api/LUA_AGENT_API.md#410-fs)).
* **What a script cannot do**: start a process, open a socket other than through `http.request`, load native code, use
  reflection, read another plugin's data or the agent's keys, write a PLC value outside the bridge block's command inbox.
* **Bounds on shared resources**: log lines (20/s, burst 200), telemetry points (50/s, burst 500), events (5/s, burst
  50), PLC writes (5/s, burst 20), `kv` (1,024 keys, 1 MiB), files (1 MiB per read / write, 16 MiB per appended file), HTTP bodies (1 MiB), JSON
  (1 MiB).

### Status

The status of a Lua plugin (local API `/api/plugins`, inventory component `plugin:<id>`) has `runtime: "lua"` (process
plugins `process`, built-ins `builtin`) and `extra = { runtime, confinement: { mechanism: "lua-sandbox", ... }, lua: {
calls, errors, budgetOverruns, ticks, telemetrySamples, droppedSamples, droppedLogLines, deniedCalls, lastError,
lastErrorUtc, lastTickUtc, lastRunUtc, lastCallMs } }`. The counters survive restarts of the plugin (not of the agent).

### Not done yet

PLC writes other than into the ADS bridge block's command inbox (by design: the owner restricted writes to the bridge
block), and that path is not verified against a TwinCAT runtime; a debugger or step-through for Lua plugins; the web UI shows `runtime` only through the
manifest's `runtimeType` and treats `extra.confinement` like a process plugin's (the push dialog may mark a Lua plugin
"Will refuse" on Windows for its declared level, although no OS confinement applies); `docs/TODO/agent.TODO.md`.
