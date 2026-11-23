# Lua API of the edge agent (Lua plugins)

The edge agent (`src/agent/App.Agent.Daemon`) runs **Lua plugins**: signed plugin packages whose entrypoint is a Lua
script. The script runs inside the agent, in the same hardened MoonSharp sandbox as the backend's automation scripts
(`src/shared/lua-sandbox`), and reaches the agent's native functions (PLC values, telemetry, events, system metrics,
its own state, files, HTTP) through the tables below. Every privileged function is gated by the plugin's
**capabilities**: declared in its signed manifest and allowed by the agent's `AllowedPluginCapabilities`.

This page is the complete reference of that API. The plugin model (manifest, lifecycle, supervision, security) is in
[`architecture/AGENT_PLUGINS.md` section 7](../architecture/AGENT_PLUGINS.md#7-lua-plugins); the backend's script API
(machines, tickets, tasks, ...) in [`src/shared/lua/spec.md`](../../src/shared/lua/spec.md). The agent's local REST API
and the backend REST API stay as they are ([API Reference](API_REFERENCE.md) sections 6 and 1).

Code: `src/agent/App.Agent.Daemon/Infrastructure/Plugins/Lua/` (engine, instance, service runtime, `Apis/`), tests:
`tests/backend/App.Backend.Tests/LuaAgentPluginTests.cs`, sample: `samples/agent-plugins/spindle-power/`.

## 1. Conventions

* **Lua dialect**: Lua 5.2 as MoonSharp implements it (the backend's dialect): no `//` integer division, no bitwise
  operators (use `bit32`), no `<const>`.
* **Nothing raises.** A refused or failed call answers `nil, "<reason>"` (two return values): a missing capability
  (`capability 'plc.read' is not granted`), a bad argument, an unknown symbol, a full queue, an I/O error. Scripts that
  only look at the first value see `nil`, as in the backend API. Only the script's own errors (`error()`, calling `nil`)
  raise.
* **A missing capability is logged once** per function and capability in the agent log (category `Plugin.<id>`) and
  counted in the status (`extra.lua.deniedCalls`); it never ends the plugin. Use `agent.has(capability)` to branch
  without the log line.
* **Fields are snake_case**, dates are ISO 8601 UTC strings (`2026-11-23T08:15:00.0000000+00:00`), durations are
  seconds unless the name says otherwise (`timeout_ms`).
* **Never invented data**: a value the agent cannot read is `nil` (a PLC point never read or with bad quality, a CPU
  load before the second reading), never a placeholder.
* **Agent only / same as backend**: the agent API is a separate surface from the backend's. Two helpers have the same
  name and result as the backend on purpose (`telemetry.moving_average`, `telemetry.detect_spike`), so a calculation
  can move between the two. Everything else exists only on the agent; where a name exists in both with a different
  signature this page says so (`telemetry.emit`, `events`).

## 2. What a script has

| Global | Capability | Section |
|---|---|---|
| `string`, `table`, `math`, `bit32`, `assert`, `error`, `ipairs`, `pairs`, `next`, `select`, `tonumber`, `tostring`, `type`, `unpack`, `print` | none | Lua standard library as in the sandbox (3) |
| `require(name)` | none | modules of the plugin's own package (3) |
| `agent` | partly | 4.1 |
| `log` | none | 4.2 |
| `time` | none | 4.3 |
| `json` | none | 4.4 |
| `kv` | none (own data directory) | 4.5 |
| `plc` | `plc.read`, `plc.write` | 4.6 |
| `telemetry` | `localapi` (helpers: none) | 4.7 |
| `events` | `localapi` | 4.8 |
| `system` | none | 4.9 |
| `fs` | own data directory: none; elsewhere `fs.read:<path>` / `fs.write:<path>` | 4.10 |
| `http` | `network` (any host) or `network.loopback` / `localapi` (local host) | 4.11 |

Not available: `os`, `io`, `debug`, `package`, `load`, `loadstring`, `loadfile`, `dofile`, `coroutine`, `pcall`,
`xpcall`, `getmetatable` / `setmetatable`, `rawget` / `rawset` / `rawequal` / `rawlen`, `collectgarbage`,
`string.dump`. There is no way to start a process, open a socket, load native code or reach CLR objects: data crosses
as plain Lua values and fresh tables only.

## 3. Sandbox and budgets

| Limit | Value | When exceeded |
|---|---|---|
| Time per call (service: loading the script, each handler) | manifest `lua.callBudgetMs`, default 1,000 ms, 10 to 30,000 | the call fails, the instance is dead (overrun) |
| Time per command run (load + `main`) | the agent's `PluginExecutionTimeoutSeconds` (default 30 s) | the run fails |
| Memory per call (bytes allocated on the executing thread) | manifest `lua.memoryMb`, default 32 MiB, at most 256 | as time |
| A host call that does not return | budget + 2 s, then the call is abandoned | as time |
| Callback nesting (`table.sort` comparators, `string.gsub` functions, `require`) | 8 | as time |
| `string.rep` result | 1,000,000 characters | the call raises a Lua error |
| Script file (entrypoint and each module) | 256 KiB; precompiled bytecode refused | the plugin does not load |
| Print output of a command run | 500 lines, 64 KiB | cut with `[output truncated]` |

The time limit is checked every 1,024 VM instructions; a stop (agent shutdown, operator stop) cancels a running call at
its next check. A call that overran its budget leaves the instance **dead**: a service plugin then counts as crashed
(restart with back-off, crash-loop limit), a command run fails. Overruns are counted in `extra.lua.budgetOverruns`.

**`require(name)`** loads another `.lua` file of the plugin's **own signed package**, once (later calls return the
cached value): `require('lib.filters')` runs `lib/filters.lua` and returns what it returns (`true` when it returns
nothing). There is no search path, no file system access and no C module; a name with `..`, a backslash or a leading
`/` raises.

**`print(...)`**: a command run's output (returned as the command result); in a service plugin a log line at level
Information (rate-limited like `log.info`).

## 4. Reference

### 4.1 `agent`

| Function | Capability | Returns |
|---|---|---|
| `agent.info()` | none | `{ id, hostname, version, os, os_description, architecture, environment, plugin = { id, version, kind, runtime }, clock = { utc, unix, uptime_s } }` |
| `agent.config([key])` | none | the plugin's effective configuration value for `key` (schema defaults merged with `Plugins.<id>.Configuration`), or the whole table without a key; `nil, "'<key>' is not set"` |
| `agent.secret(name)` | `secret:<name>` | the named agent secret (`HEIMDALL_<NAME>` from the agent's environment, e.g. `terminal-token`); `nil, reason` when not granted or not set |
| `agent.capabilities()` | none | array of the granted capabilities (declared and allowed), sorted |
| `agent.has(capability)` | none | `true` when the granted capabilities cover `capability` (a scoped one included); never logs |

* `id` is the machine identifier the agent reports to the backend (`nil` while it is not known); `os` is `Windows`,
  `Linux`, `MacOS` or `Unknown`; `architecture` e.g. `x64`, `arm64`; `environment` the agent's `Environment`
  (`Production` ...); `clock.unix` Unix seconds with milliseconds; `uptime_s` seconds since the agent process started
  (`nil` when the platform does not say).
* `agent.config` includes secret configuration values (a property with `secret: true`): the plugin's own settings are
  its own, exactly as a process plugin reads them from `HEIMDALL_PLUGIN_CONFIG_FILE`. Do not log them.

```lua
local info = agent.info()
log.info('running on ' .. info.hostname .. ' (agent ' .. info.version .. ')')
local limit = agent.config('limitKw') or 15
if agent.has('localapi') then telemetry.emit('alive', 1) end
```

### 4.2 `log`

| Function | Capability | Returns |
|---|---|---|
| `log.debug(...)`, `log.info(...)`, `log.warn(...)`, `log.error(...)` | none | nothing |

The arguments are converted with `tostring` and joined with a tab, written to the agent log under the category
`Plugin.<id>` as `[lua:<id>] <text>` (so the agent's log configuration, journald / Windows Event Log, applies). Each
line is cut to 4,000 characters, control characters become spaces. **Rate limit** per plugin: 20 lines per second,
bursts of 200; lines beyond are dropped and counted in `extra.lua.droppedLogLines`. A level the agent's log
configuration filters out costs nothing.

### 4.3 `time`

| Function | Capability | Returns |
|---|---|---|
| `time.now()` | none | the current UTC time, ISO 8601 |
| `time.unix()` | none | Unix seconds (with milliseconds) |
| `time.monotonic()` | none | milliseconds since the plugin instance was created; never jumps with the wall clock (use it for intervals) |
| `time.parse(iso)` | none | Unix seconds of an ISO 8601 text (no offset = UTC); `nil, reason` |
| `time.iso(unix)` | none | ISO 8601 UTC text of Unix seconds; `nil, reason` |

There is no `sleep`: a plugin is driven by its events (`on_tick`), and a busy wait only spends its budget.

### 4.4 `json`

| Function | Capability | Returns |
|---|---|---|
| `json.encode(value)` | none | JSON text (at most 1 MiB); functions become `"<function>"`, non-finite numbers `null`; a table with only keys 1..n is an array, an empty table `{}` |
| `json.decode(text)` | none | the Lua value (objects and arrays become tables, `null` becomes `nil`); `nil, "invalid JSON: ..."`; at most 1 MiB, nesting 32 |

Agent only (the backend sandbox has no `json`).

### 4.5 `kv`: persistent plugin state

| Function | Capability | Returns |
|---|---|---|
| `kv.get(key)` | none | the stored value, or `nil` when the key is not set |
| `kv.set(key, value)` | none | `true`; `value = nil` removes the key; `nil, reason` when refused |
| `kv.delete(key)` | none | `true` when the key existed, `false` when not |
| `kv.keys()` | none | array of the keys, sorted |

Values: `nil`, booleans, finite numbers, strings and tables of those (stored as JSON: a table comes back as a new
table, functions inside become `"<function>"`). Bounds: keys 1 to 128 characters without control characters, at most
1,024 keys, each value at most 64 Ki JSON characters, 1 MiB in all. The store is `<data dir>/lua-kv.json`, written
atomically on every change (previous file kept as `.bak`, mode 0600 on Linux), and survives restarts, upgrades and
rollbacks; an uninstall deletes it. A damaged file is set aside as `lua-kv.json.corrupt-<time>` and the store starts
empty. Writes are synchronous: keep frequently changing values in Lua variables and store them now and then.

```lua
local starts = (kv.get('starts') or 0) + 1
kv.set('starts', starts)
```

### 4.6 `plc`: PLC values

The agent's PLC drivers (`AgentConfig.PlcDrivers`: OPC UA, Modbus TCP, ADS, OPC UA PubSub; Edge Agent Guide) read
their configured points continuously; the `plc` table reads the **latest value each driver holds**. It does not start
reads of its own and cannot address points that are not configured. A **symbol** is `<driver name>/<field>`
(`Line1/SpindleRpm`), or the field alone when exactly one driver has it.

| Function | Capability | Returns |
|---|---|---|
| `plc.read(symbol)` | `plc.read` | the value (number, string or boolean, after the point's scale and offset); `nil, reason` when the symbol is unknown or ambiguous, the point was never read, or its last reading has bad quality |
| `plc.sample(symbol)` | `plc.read` | `{ symbol, driver, field, kind, value, good, timestamp }`, also for a bad reading (`good = false`, `value` = the last value the driver holds, `timestamp` = its source or read time); `nil, reason` for an unknown symbol |
| `plc.read_many(symbols)` | `plc.read` | two tables: `values[symbol] = value` for each readable symbol, `missing[symbol] = reason` for the others (at most 1,000 symbols) |
| `plc.symbols()` | `plc.read` | array of samples (as `plc.sample`) of every point the running drivers have read at least once (at most 1,000) |
| `plc.drivers()` | `plc.read` | array of `{ name, kind, endpoint, state, connected, last_read_at, last_error, points_configured, points_good }` |
| `plc.write(symbol, value)` | `plc.write` | always `nil, "PLC writes are not supported by the agent's <kind> driver yet"` (after the capability and symbol checks) |

`plc.write` is never in the default `AllowedPluginCapabilities`. No driver writes values yet (agent TODO); the function
exists so that the capability gate and the call shape are fixed.

```lua
local values, missing = plc.read_many({ 'Line1/SpindleRpm', 'Line1/SpindleTorqueNm' })
local rpm, torque = values['Line1/SpindleRpm'], values['Line1/SpindleTorqueNm']
if rpm and torque then
  telemetry.emit('spindle_power_kw', torque * rpm * 2 * math.pi / 60 / 1000, { unit = 'kW' })
else
  for symbol, why in pairs(missing) do log.debug(symbol .. ': ' .. why) end
end
```

### 4.7 `telemetry`

| Function | Capability | Returns |
|---|---|---|
| `telemetry.emit(key, value[, meta])` | `localapi` | `true`; `nil, reason` |
| `telemetry.latest(key)` | `localapi` | `{ key, source, value, unit, timestamp }` of the latest value a Lua plugin emitted since the agent started; `nil, reason` |
| `telemetry.moving_average(values, window)` | none | the mean of the last `window` numbers of `values` (0 or less = all); `nil` for an empty array. Same as the backend |
| `telemetry.detect_spike(current, history, sensitivity)` | none | `{ is_spike, deviation, mean, std_dev }`: `deviation` = distance from the mean of `history` in standard deviations, `is_spike` when it reaches `sensitivity` (0 or less = 2.5); fewer than 3 values: `{ is_spike = false, deviation = 0, mean = current }`. Same as the backend |

* `telemetry.emit`: `key` 1 to 200 characters without control characters; `value` a finite number (`true` / `false` are
  sent as 1 / 0); `meta.unit` (at most 32 characters), `meta.timestamp` (Unix seconds or ISO 8601; default now). The
  point goes the way of the local extension API (`POST /api/v1/extensions/telemetry`, API Reference 6.1): queued in the
  agent's bounded extension queue (10,000 points / 4 MiB, the oldest dropped first while the broker is unreachable; it
  is **not** written to the disk spool) and forwarded on the device's MQTT `telemetry` topic as metric
  `Extension:<plugin id>:<key>`; the backend stores it as `dp.<key>` of the controller's station. **Rate limit** per
  plugin: 50 points per second, bursts of 500 (`nil, "rate limit: ..."` beyond).
* Unlike the backend's `telemetry.emit(machine_id, metric, value, metadata)` there is no machine argument: the agent is
  the machine.
* `telemetry.latest(key)`: a bare key reads the plugin's own metric, `<plugin id>:<key>` another Lua plugin's. In
  memory only (forgotten when the agent restarts), at most 10,000 keys.

### 4.8 `events`

| Function | Capability | Returns |
|---|---|---|
| `events.emit(level, message[, payload])` | `localapi` | `true`; `nil, reason` |

`level` is `Info`, `Warning`, `High` or `Critical` (case-insensitive); `message` 1 to 4,000 characters; `payload` any
data value (sent as JSON). The event is queued like `POST /api/v1/extensions/events` (1,000 events / 4 MiB) and forwarded
on the device's `events` topic with source `Extension.<plugin id>`. **Rate limit**: 5 events per second, bursts of 50.
The backend's `events` table (`events.on`, `events.trigger`) is a script-internal event bus; the agent's sends events to
the backend.

### 4.9 `system`

| Function | Capability | Returns |
|---|---|---|
| `system.metrics()` | none | `{ cpu_percent, memory = { total_bytes, available_bytes, used_percent }, disk = { path, total_bytes, free_bytes, used_percent }, uptime_s, agent_process = { working_set_bytes } }` |

Linux reads `/proc/stat` and `/proc/meminfo`, Windows `GetSystemTimes` and `GlobalMemoryStatusEx`; `disk` is the volume
holding the plugin's data directory; `uptime_s` the host's uptime. `cpu_percent` is the busy share of all CPUs between
two readings: the first call answers `nil`, and calls less than 250 ms apart repeat the last value (the readings are
shared by all Lua plugins). Every value the platform does not provide is `nil`.

### 4.10 `fs`: files

| Function | Capability | Returns |
|---|---|---|
| `fs.read(path)` | own data directory: none; else `fs.read:<dir>` or `fs.write:<dir>` covering it | the file's text (UTF-8, at most 1 MiB) |
| `fs.write(path, text)` | own data directory: none; else `fs.write:<dir>` | `true` (replaces the file, creates missing directories) |
| `fs.append(path, text)` | as `fs.write` | `true` (the file may grow to 16 MiB) |
| `fs.exists(path)` | as `fs.read` | `true` / `false` |
| `fs.list([dir])` | as `fs.read` | array of `{ name, type = "file" \| "dir" \| "link", size, modified }`, sorted, at most 1,000 (default: the data directory) |
| `fs.remove(path)` | as `fs.write` | `true`, `false` when there was no file (files only) |

* A **relative path** is inside the plugin's own data directory (`<state>/plugins/<id>/data`), which is always allowed;
  a relative path that leaves it (`../`) is refused.
* An **absolute path** must lie below the path of a **scoped** grant: `fs.read:/var/lib/recipes` reads below it,
  `fs.write:/var/lib/recipes` reads and writes. The unscoped `fs.read` / `fs.write` (for a process plugin: anywhere the
  confined account may) open **nothing** beyond the data directory for a Lua plugin: it runs inside the agent with the
  agent's rights and no OS confinement.
* The agent's own directories stay closed whatever a scope covers: its configuration directory (`agent.json`), its
  state directory (keys, identity, other plugins' data), the spool and the install directory.
* No **link** below the granted directory is followed (a symbolic link or junction anywhere on the way is refused).
* Content is text: `write` takes a string (a number is written as its text); `nil, reason` for anything else, for files
  over the limits, for I/O errors (the reason is the system's message).

### 4.11 `http`

| Function | Capability | Returns |
|---|---|---|
| `http.request(options)` or `http.request(url)` | `network`: any host; `network.loopback` or `localapi`: the local host only | `{ status, ok, headers, body, truncated }`; `nil, reason` |

`options`: `url` (absolute `http://` or `https://`), `method` (`GET` default, `POST`, `PUT`, `PATCH`, `DELETE`, `HEAD`),
`headers` (table of strings; no CR / LF), `body` (string, at most 1 MiB; `Content-Type` from `headers`, default
`text/plain`), `timeout_ms` (default 5,000, at most 30,000, and never longer than what is left of the call's budget).

* The answer: `status` (number), `ok` (2xx), `headers` (names lower-cased, repeated headers joined with `, `), `body`
  (text, the first 1 MiB; `truncated = true` when it was longer).
* Redirects are **not** followed (a 3xx is the answer), no proxy, no cookies, no decompression.
* The loopback-only check is made on the resolved address when connecting, so a host name that resolves elsewhere is
  refused (`'<host>' is not a loopback address`).
* The request blocks the plugin's call (not the agent): budget it (`lua.callBudgetMs`) accordingly.
* Certificates are validated by the operating system's trust store; there is no option to switch that off.

```lua
local r, why = http.request({ url = 'http://127.0.0.1:8080/api/counter', timeout_ms = 500 })
if r and r.ok then telemetry.emit('counter', tonumber(r.body)) else log.warn('counter: ' .. tostring(why or r.status)) end
```

## 5. Plugin entry points

### 5.1 Command plugins (`kind: "Command"`)

Run once per `EXECUTE_PLUGIN` (signed backend command). The entrypoint's top-level code runs; when it defines
`function main(args)`, `main` is called with the command's arguments (array of strings; the backend sends none today).
The command result is the print output followed, on its own line, by the JSON of `main`'s return value (or of the
chunk's return value when there is no `main`). A Lua error or an overrun fails the command with the error text. One run
per plugin at a time; budget `PluginExecutionTimeoutSeconds` for the whole run.

```lua
function main(args)
  local m = system.metrics()
  return { disk_used_percent = m.disk.used_percent, plc = #plc.symbols() }
end
```

### 5.2 Service plugins (`kind: "Service"`)

Supervised by the agent like every service plugin (restart policy, back-off, crash-loop limit, health,
`AGENT_PLUGINS.md` section 4). All handlers are optional globals:

| Handler | Called |
|---|---|
| top-level code | once per start, defines the handlers |
| `on_start()` | after the top-level code |
| `on_tick(dt)` | every `lua.tickIntervalMs` (default 1,000 ms, 100 ms to one day); `dt` = seconds since the previous tick (or the start) |
| `on_telemetry(sample)` | for each PLC point whose value, quality or timestamp changed (looked at every 500 ms; at most 200 per round, the rest counted in `extra.lua.droppedSamples`); `sample` as `plc.sample`. Needs `plc.read` (without it the handler is never called, logged once) |
| `on_action(name, args)` | for `POST /api/plugins/{id}/actions/{name}` (local API, local key) and `PLUGIN_CONTROL action`; `args` is the request's JSON object; the return value is the action's `data` (a non-table value as `{ result = value }`) |
| `on_stop()` | when the plugin is stopped (operator stop, restart, configuration or version change, disable, uninstall, agent shutdown), with at most 2 s |

Calls never overlap (one at a time, in order). What counts as a crash (restart with back-off): an error in the
top-level code or `on_start`, and **any** budget overrun. A Lua error in `on_tick`, `on_telemetry` or `on_action` is
reported (`extra.lua.lastError`, `errors`, the log, the action's answer) and the plugin keeps running. A stop cancels a
running handler at its next instruction check; `on_stop` runs only when no handler was cut off. State that must
survive a restart belongs in `kv`.

## 6. Status

`GET /api/plugins` and `/api/plugins/{id}` (local API) and the inventory component `plugin:<id>` report a Lua plugin
with `runtime: "lua"` and in `extra`:

```json
{
  "runtime": "lua",
  "confinement": { "level": "standard", "mechanism": "lua-sandbox", "applied": true, "unconfinedByPolicy": false,
                   "notEnforced": ["OS confinement (the Lua plugin runs inside the agent; ...)"] },
  "lua": { "calls": 1204, "errors": 1, "budgetOverruns": 0, "ticks": 1200, "telemetrySamples": 0, "droppedSamples": 0,
           "droppedLogLines": 0, "deniedCalls": 0, "lastError": "on_tick: Lua error: ...", "lastErrorUtc": "...",
           "lastTickUtc": "...", "lastRunUtc": null, "lastCallMs": 0.4 }
}
```

The counters are kept per plugin while the agent runs (across restarts of the plugin); `lastRunUtc` is the last command
run.

## 7. Writing your first Lua plugin

The sample `samples/agent-plugins/spindle-power/` reads two PLC symbols, derives the spindle power, sends it as a metric,
keeps its peak in `kv`, raises a warning above a limit and answers two actions. It is used by the tests
(`LuaAgentPluginTests.TheSamplePlugin_DerivesTheSpindlePower_FromTwoPlcSymbols`).

1. **Manifest** (`manifest.json`): `runtimeType: "Lua"`, a `.lua` entrypoint, schema 2, the capabilities the script
   uses, optional `lua` budgets and a configuration schema.

   ```json
   {
     "pluginId": "spindle-power", "name": "Spindle power", "version": "1.0.0",
     "entrypoint": "main.lua", "runtimeType": "Lua", "targetOs": "Any",
     "manifestSchemaVersion": 2, "kind": "Service",
     "capabilities": ["plc.read", "localapi"],
     "service": { "restartPolicy": "Always", "autoStart": true },
     "lua": { "tickIntervalMs": 1000, "callBudgetMs": 500, "memoryMb": 16 },
     "configurationSchema": { "properties": {
       "speedSymbol":  { "type": "string", "default": "Line1/SpindleRpm" },
       "torqueSymbol": { "type": "string", "default": "Line1/SpindleTorqueNm" },
       "limitKw":      { "type": "number", "default": 15, "minimum": 0 } } }
   }
   ```

2. **Script** (`main.lua`, abridged; the full file is in the sample):

   ```lua
   local cfg = { speed = agent.config('speedSymbol'), torque = agent.config('torqueSymbol'), limit_kw = agent.config('limitKw') }

   function on_tick(dt)
     local values = plc.read_many({ cfg.speed, cfg.torque })
     local speed, torque = values[cfg.speed], values[cfg.torque]
     if speed == nil or torque == nil then return end          -- no reading, no metric
     local kw = torque * speed * 2 * math.pi / 60 / 1000
     telemetry.emit('spindle_power_kw', kw, { unit = 'kW' })
     if kw > (kv.get('peak_kw') or 0) then kv.set('peak_kw', kw) end
   end

   function on_action(name, args)
     if name == 'reset' then kv.set('peak_kw', 0) end
     return { peak_kw = kv.get('peak_kw') or 0 }
   end
   ```

3. **Check it** against the manifest rules before signing: the backend's `POST /api/v1/plugin/inspect`
   (`PluginManagement`) returns the problems and the confinement summary without registering anything. Locally a dev
   build of the agent in the Development environment installs unsigned bundles (plugin dev mode,
   `AGENT_PLUGINS.md` section 4); release builds never run an unsigned plugin.

4. **Package**: the package file is `{ "manifest": ..., "files": { "<path>": "<content>" } }` with every `.lua` file of
   the plugin as text:

   ```bash
   cd samples/agent-plugins/spindle-power
   jq -n --slurpfile m manifest.json --rawfile main main.lua '{ manifest: $m[0], files: { "main.lua": $main } }' > /var/tmp/spindle-power.package.json
   ```

5. **Sign** with your user certificate and **register**; the backend checks your signature and countersigns
   (`SECURITY_AND_COMPLIANCE.md` section 11, API Reference 6.2):

   ```bash
   scripts/sign-plugin.sh /var/tmp/spindle-power.package.json me.key.pem me.chain.pem > /var/tmp/spindle-power.sig.json
   # Windows: scripts/Sign-HeimdallPlugin.ps1
   curl -X POST https://<heimdall>/api/v1/plugin/signed -H "Authorization: Bearer $TOKEN" -H 'Content-Type: application/json' \
        -d "{\"packageBase64\":\"$(base64 -w0 /var/tmp/spindle-power.package.json)\",\"signature\":$(cat /var/tmp/spindle-power.sig.json)}"
   ```

6. **Push** it to a client PC (web app *Agent plugins* -> *Push*, or `POST /api/v1/plugin/{id}/push/agent/{clientPcId}`).
   The agent verifies both signatures, validates the manifest, checks the capabilities against its
   `AllowedPluginCapabilities` (`plc.read` and `localapi` are in the default) and starts the service.

7. **Configure and watch**: `PUT /api/plugins/spindle-power/settings` (local API, `X-Heimdall-Local-Key`) or
   `PLUGIN_CONTROL configure` sets `limitKw`; the plugin restarts with the new value. `GET /api/plugins/spindle-power`
   shows `extra.lua` (ticks, last error, overruns); the agent log shows its `log.*` lines under `Plugin.spindle-power`.
   `POST /api/plugins/spindle-power/actions/peak` answers `{ "peak_kw": ... }`.

## 8. Function index

| Function | Capability | Agent only |
|---|---|---|
| `agent.info()` | none | yes |
| `agent.config([key])` | none | yes |
| `agent.secret(name)` | `secret:<name>` | yes |
| `agent.capabilities()` | none | yes |
| `agent.has(capability)` | none | yes |
| `log.debug/info/warn/error(...)` | none | yes |
| `time.now()`, `time.unix()`, `time.monotonic()`, `time.parse(iso)`, `time.iso(unix)` | none | yes |
| `json.encode(value)`, `json.decode(text)` | none | yes |
| `kv.get(key)`, `kv.set(key, value)`, `kv.delete(key)`, `kv.keys()` | none | yes |
| `plc.read(symbol)`, `plc.sample(symbol)`, `plc.read_many(symbols)`, `plc.symbols()`, `plc.drivers()` | `plc.read` | yes |
| `plc.write(symbol, value)` | `plc.write` (answers "not supported") | yes |
| `telemetry.emit(key, value[, meta])` | `localapi` | name shared, signature differs from the backend |
| `telemetry.latest(key)` | `localapi` | yes |
| `telemetry.moving_average(values, window)` | none | no: same as the backend |
| `telemetry.detect_spike(current, history, sensitivity)` | none | no: same as the backend |
| `events.emit(level, message[, payload])` | `localapi` | yes (the backend's `events` is a script-internal bus) |
| `system.metrics()` | none | yes |
| `fs.read`, `fs.exists`, `fs.list` | data directory: none; else `fs.read:<dir>` / `fs.write:<dir>` | yes |
| `fs.write`, `fs.append`, `fs.remove` | data directory: none; else `fs.write:<dir>` | yes |
| `http.request(options)` | `network`, or `network.loopback` / `localapi` (local host) | yes |
| `require(name)` | none (own package) | yes |
| `print(...)` | none | same name; output goes to the command result / the agent log |
