# Lua API of the edge agent (Lua plugins)

The agent chapter of the [Heimdall Lua reference](LUA_REFERENCE.md). The edge agent (`src/agent/Heimdall.Agent.Daemon`) runs
**Lua plugins**: signed plugin packages whose entrypoint is a Lua script. The script runs inside the agent, in the same
hardened MoonSharp sandbox as the backend's automation scripts (`src/shared/lua-sandbox`), and reaches the agent's
native functions (PLC values, telemetry, events, system metrics, its own state, files, HTTP) through the tables below.
Every privileged function is gated by the plugin's **capabilities**: declared in its signed manifest and allowed by the
agent's `AllowedPluginCapabilities`.

This page is the complete reference of that API. The other chapters of the reference cover what is shared: which
interface to pick, the three runtimes side by side, the conventions, the plugin design guide, the cookbook (agent
recipes [8.9 to 8.12](LUA_REFERENCE.md#89-agent-plugin-a-metric-derived-from-two-plc-symbols)) and the
[index of every function](LUA_REFERENCE.md#9-function-index). The plugin model (manifest, lifecycle, supervision,
security) is in [`architecture/AGENT_PLUGINS.md` section 7](../architecture/AGENT_PLUGINS.md#7-lua-plugins). The agent's
local REST API and the backend REST API stay as they are ([API Reference](API_REFERENCE.md) sections 6 and 1).

Code: `src/agent/Heimdall.Agent.Daemon/Infrastructure/Plugins/Lua/` (engine, instance, service runtime, `Apis/`), tests:
`tests/backend/Heimdall.Backend.Tests/LuaAgentPluginTests.cs`, sample: `samples/agent-plugins/spindle-power/`.

## 1. Conventions

The conventions of all three runtimes are in [reference section 3](LUA_REFERENCE.md#3-conventions-shared-by-all-apis);
for the agent:

* **Lua dialect**: Lua 5.2 as MoonSharp implements it (the backend's dialect): no `//` integer division, no bitwise
  operators (use `bit32`), no `<const>` ([reference 2.1](LUA_REFERENCE.md#21-dialect-differences-that-bite)).
* **Nothing raises.** A refused or failed call answers `nil, "<reason>"` (two return values): a missing capability
  (`capability 'plc.read' is not granted`), a bad argument, an unknown symbol, a full queue, an I/O error. Scripts that
  only look at the first value see `nil`, as in the backend API. Only the script's own errors (`error()`, calling `nil`),
  `require` of a file that is not in the package and budget overruns raise.
* **A missing capability is logged once** per function and capability **name** in the agent log (category
  `Plugin.<id>`), without the scope the script asked for (a path, a secret name), within the plugin's log rate limit
  and at most 64 distinct lines per plugin instance; every refusal is counted in the status (`extra.lua.deniedCalls`).
  It never ends the plugin. Use `agent.has(capability)` to branch
  without the log line.
* **Fields are snake_case**, dates are ISO 8601 UTC strings (`2026-11-23T08:15:00.0000000+00:00`), durations are
  seconds unless the name says otherwise (`timeout_ms`).
* **Never invented data**: a value the agent cannot read is `nil` (a PLC point never read or with bad quality, a CPU
  load before the second reading), never a placeholder.
* **Agent only / same as backend**: the agent API is a separate surface from the backend's. Two helpers have the same
  name and result as the backend on purpose (`telemetry.moving_average`, `telemetry.detect_spike`), so a calculation
  can move between the two. Everything else exists only on the agent; where a name exists in both with a different
  signature this page says so (`telemetry.emit`, `events`).

Tables below: **Function** (signature, optional arguments in brackets), **Arguments**, **Returns**, **`nil, reason`
when** and **Capability** ("none" = always available).

## 2. What a script has

| Global | Capability | Section |
| --- | --- | --- |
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
as plain Lua values and fresh tables only. A Lua plugin may not declare the capabilities `process` and `display` (no
Lua function uses them).

## 3. Sandbox and budgets

| Limit | Value | When exceeded |
| --- | --- | --- |
| Time per call (service: loading the script, each handler) | manifest `lua.callBudgetMs`, default 1,000 ms, 10 to 30,000 | the call fails, the instance is dead (overrun) |
| Time per command run (load + `main`) | the agent's `PluginExecutionTimeoutSeconds` (default 30 s) | the run fails |
| Memory per call (bytes allocated on the executing thread) | manifest `lua.memoryMb`, default 32 MiB, at most 256 | as time |
| A host call that does not return | budget + 2 s, then the call is abandoned | as time |
| Callback nesting (`table.sort` comparators, `string.gsub` functions, `require`) | 8 | as time |
| `string.rep` result, `table.concat` result and number of values joined | 1,000,000 characters / values | the call raises a Lua error before it allocates |
| Growth of a `string.gsub` result beyond its subject | 1,000,000 characters | the call raises a Lua error |
| Values returned by one `unpack` / `table.unpack` / `string.byte` | 100,000 | the call raises a Lua error |
| Pattern matching (`string.find`, `match`, `gmatch`, `gsub`) | the time budget, checked inside the match every 1,024 steps | as time; an abandoned match stops at its next check |
| Script file (entrypoint and each module) | 256 KiB; precompiled bytecode refused | the plugin does not load |
| `string.format` result (estimated before it runs: format, argument texts, 99 per conversion) | 1,000,000 characters | the call raises a Lua error |
| One `print` line | 1,000,000 characters, cut before it is built (then the sink's own limits) | cut with ` [cut]` |
| A value turned into JSON (`json.encode`, `kv.set`, `events.emit` payload, a command's return value, an action's result), counted (strings, keys, scalars) before any text is built | `json.encode`, return values, action results: 1 MiB; `kv.set`: 64 Ki; `events.emit`: 64 Ki | `nil, "... larger than ..."`; a command run or action fails |
| Print output of a command run | 500 lines, 64 KiB | cut with `[output truncated]` |

The time limit is checked every 1,024 VM instructions; a stop (agent shutdown, operator stop) cancels a running call at
its next check. A call that overran its budget leaves the instance **dead**: a service plugin then counts as crashed
(restart with back-off, crash-loop limit), a command run fails. Overruns are counted in `extra.lua.budgetOverruns`.

**`require(name)`** loads another `.lua` file of the plugin's **own signed package**, once (later calls return the
cached value): `require('lib.filters')` runs `lib/filters.lua` and returns what it returns (`true` when it returns
nothing). There is no search path, no file system access and no C module; a name with `..`, a backslash or a leading
`/`, or one that is not a file of the package, raises.

**`print(...)`**: a command run's output (returned as the command result); in a service plugin a log line at level
Information (rate-limited like `log.info`).

## 4. Reference

### 4.1 `agent`

| Function | Arguments | Returns | `nil, reason` when | Capability |
| --- | --- | --- | --- | --- |
| `agent.info()` | | `{ id, hostname, version, os, os_description, architecture, environment, plugin = { id, version, kind, runtime }, clock = { utc, unix, uptime_s } }` | never | none |
| `agent.config([key])` | `key`: a configuration property name (case-insensitive) | the plugin's effective configuration value for `key` (schema defaults merged with `Plugins.<id>.Configuration`), or the whole table without a key | `key` is not a string; `'<key>' is not set` | none |
| `agent.secret(name)` | `name`, e.g. `api-token` (letters, digits, `-`, `_`, `.`; at most 64 characters) | the named plugin secret: `HEIMDALL_PLUGIN_SECRET_<NAME>` from the agent's environment (upper case, dashes and dots as underscores) | not granted; not set on this agent (or not a valid name) | `secret:<name>` |
| `agent.capabilities()` | | array of the granted capabilities (declared and allowed), sorted | never | none |
| `agent.has(capability)` | | `true` when the granted capabilities cover `capability` (a scoped one included); never logs | never (`false`) | none |

* `id` is the machine identifier the agent reports to the backend (`nil` while it is not known); `os` is `Windows`,
  `Linux`, `MacOS` or `Unknown`; `architecture` e.g. `x64`, `arm64`; `environment` the agent's `Environment`
  (`Production` ...); `clock.unix` Unix seconds with milliseconds; `uptime_s` seconds since the agent process started
  (`nil` when the platform does not say).
* `agent.secret` reads the **plugin secrets' own namespace** `HEIMDALL_PLUGIN_SECRET_*`, never the agent's own
  `HEIMDALL_*` variables (agent key, encryption key, local API and extension keys, the kiosk terminal token
  `HEIMDALL_TERMINAL_TOKEN`): `agent.secret('terminal-token')` reads `HEIMDALL_PLUGIN_SECRET_TERMINAL_TOKEN`. Set a
  secret for Lua plugins in the agent's service environment under that prefix. (Until security review r8 F7 it read
  `HEIMDALL_<NAME>`, which let any plugin granted `secret:terminal-token`, a default policy entry, read the kiosk token.)
* `agent.config` includes secret configuration values (a property with `secret: true`): the plugin's own settings are
  its own, exactly as a process plugin reads them from `HEIMDALL_PLUGIN_CONFIG_FILE`. Do not log them.

```lua
local info = agent.info()
log.info('running on ' .. info.hostname .. ' (agent ' .. info.version .. ')')
local limit = agent.config('limitKw') or 15
if agent.has('localapi') then telemetry.emit('alive', 1) end
```

### 4.2 `log`

| Function | Arguments | Returns | `nil, reason` when | Capability |
| --- | --- | --- | --- | --- |
| `log.debug(...)`, `log.info(...)`, `log.warn(...)`, `log.error(...)` | any values | nothing | never | none |

The arguments are converted with `tostring` and joined with a tab, written to the agent log under the category
`Plugin.<id>` as `[lua:<id>] <text>` (so the agent's log configuration, journald / Windows Event Log, applies). Each
line is cut to 4,000 characters, control characters become spaces. **Rate limit** per plugin: 20 lines per second,
bursts of 200; lines beyond are dropped and counted in `extra.lua.droppedLogLines`. A level the agent's log
configuration filters out costs nothing.

### 4.3 `time`

| Function | Arguments | Returns | `nil, reason` when | Capability |
| --- | --- | --- | --- | --- |
| `time.now()` | | the current UTC time, ISO 8601 | never | none |
| `time.unix()` | | Unix seconds (with milliseconds) | never | none |
| `time.monotonic()` | | milliseconds since the plugin instance was created; never jumps with the wall clock (use it for intervals) | never | none |
| `time.parse(iso)` | ISO 8601 text; no offset = UTC | Unix seconds | not a string; not a date | none |
| `time.iso(unix)` | Unix seconds | ISO 8601 UTC text | not a finite number in the representable range | none |

There is no `sleep`: a plugin is driven by its events (`on_tick`), and a busy wait only spends its budget.

### 4.4 `json`

| Function | Arguments | Returns | `nil, reason` when | Capability |
| --- | --- | --- | --- | --- |
| `json.encode(value)` | any value | JSON text; functions become `"<function>"`, non-finite numbers `null`; a table with only keys 1..n is an array, an empty table `{}` | no argument; longer than 1 MiB | none |
| `json.decode(text)` | JSON text, at most 1 MiB, nesting 32 | the Lua value (objects and arrays become tables, `null` becomes `nil`) | not a string; too long; `invalid JSON: ...` | none |

Agent only (the backend sandbox has no `json`).

### 4.5 `kv`

Persistent plugin state.

| Function | Arguments | Returns | `nil, reason` when | Capability |
| --- | --- | --- | --- | --- |
| `kv.get(key)` | `key`: 1 to 128 characters, no control characters | the stored value, or `nil` (one value) when the key is not set | invalid key | none |
| `kv.set(key, value)` | `value`: nil, boolean, finite number, string or a table of those; `nil` removes the key | `true` | invalid key; a function or other non-data value; a non-finite number; the value is larger than 64 Ki JSON characters; 1,024 keys already; the store would exceed 1 MiB | none |
| `kv.delete(key)` | | `true` when the key existed, `false` when not | invalid key | none |
| `kv.keys()` | | array of the keys, sorted | never | none |

Values are stored as JSON: a table comes back as a new table, functions inside become `"<function>"`. The store is
`<data dir>/lua-kv.json`, written atomically on every change (previous file kept as `.bak`, mode 0600 on Linux), and
survives restarts, upgrades and rollbacks; an uninstall deletes it. A damaged file is set aside as
`lua-kv.json.corrupt-<time>` and the store starts empty. Writes are synchronous: keep frequently changing values in Lua
variables and store them now and then.

```lua
local starts = (kv.get('starts') or 0) + 1
kv.set('starts', starts)
```

### 4.6 `plc`

PLC values. The agent's PLC drivers (`AgentConfig.PlcDrivers`: OPC UA, Modbus TCP, ADS, OPC UA PubSub; Edge Agent
Guide) read their configured points continuously; the `plc` table reads the **latest value each driver holds**. It does
not start reads of its own (except `plc.command`, which reads the bridge block's two request ids before it writes) and
cannot address points that are not configured. A **symbol** of a read is `<driver name>/<field>`
(`Line1/SpindleRpm`), or the field alone when exactly one driver has it (writes: see below).

| Function | Arguments | Returns | `nil, reason` when | Capability |
| --- | --- | --- | --- | --- |
| `plc.read(symbol)` | | the value (number, string or boolean, after the point's scale and offset) | unknown or ambiguous symbol; never read; the last reading has bad quality | `plc.read` |
| `plc.sample(symbol)` | | sample `{ symbol, driver, field, kind, value, good, timestamp }`, also for a bad reading (`good = false`, `value` = the last value the driver holds, `timestamp` = its source or read time) | unknown or ambiguous symbol | `plc.read` |
| `plc.read_many(symbols)` | array of symbols (at most 1,000 are read) | two tables: `values[symbol] = value` for each readable symbol, `missing[symbol] = reason` for the others | not a table | `plc.read` |
| `plc.symbols()` | | array of samples (as `plc.sample`) of every point the running drivers have read at least once (at most 1,000) | not granted | `plc.read` |
| `plc.drivers()` | | array of `{ name, kind, endpoint, state, connected, last_read_at, last_error, points_configured, points_good }` | not granted | `plc.read` |
| `plc.write(symbol, value)` | `symbol` = `<driver>/<member path inside stCommand>` other than the command's own members (`cx-1/nMode` for a member a site added to its `ST_HeimdallBridgeCommand`); `value` a number or a boolean | `true` | see below | `plc.write` |
| `plc.command(driver, command[, params])` | `driver` the ADS driver's name; `command` a whole number 0..4294967295 (UDINT); `params` an array of at most 4 numbers (missing ones are sent as 0) | the request id (number) | see below | `plc.write` |

#### Writes: only into the bridge block

A Lua plugin never writes an arbitrary PLC symbol. The only writable place is the **command inbox** of the Heimdall
bridge function block on a TwinCAT PLC (`FB_HeimdallTelemetryBridge`, `docs/plc/FB_HeimdallTelemetryBridge.TcPOU`):
the scalar members of its `stCommand` (`nRequestId`, `nCommand`, `fParam[0..3]`). The block only hands a received
command to the PLC application; **what a command does, and which parameters are acceptable, is decided and checked by
the PLC program**, not by the agent.

A write is made only when all of these hold; otherwise the call answers `nil, reason` and nothing is written:

* the plugin holds `plc.write` (never in the default `AllowedPluginCapabilities`);
* the agent can audit the write durably (it has its audit path and knows its machine identity; see "Audit" below);
* the plugin is within its **rate limit**: 5 PLC writes per second, bursts of 20 (`plc.write` and `plc.command` share
  it; each call counts once, whatever its outcome);
* the driver exists and is an **ADS** driver with `Ads.BridgeInstance` set in `agent.json` (e.g. `MAIN.fbBridge`).
  OPC UA, Modbus TCP and OPC UA PubSub drivers answer `PLC writes are not supported by the agent's <kind> driver`;
* the driver is connected and the PLC runtime is in `Run`;
* on the PLC, the instance exists, its type is `FB_HeimdallTelemetryBridge` (a library-qualified name is accepted) and
  its `stCommand` is a `ST_HeimdallBridgeCommand`; anything else is refused (fail closed);
* the member path is identifiers joined by `.`, each with at most one decimal index (`fParam[0]`): no `..`, `^`,
  whitespace, negative or hexadecimal index;
* the PLC's symbol table resolves `<instance>.stCommand.<member>` to exactly that instance path, below `stCommand`, as a
  writable primitive (not a pointer, reference, property, array or structure); an index outside the array's bounds is
  not found;
* the value fits the member's type **without loss**: whole numbers within the range for integer types (`nCommand = 1.5`
  or `-1` is refused, never truncated or wrapped), any finite number for LREAL, only values a 32-bit float holds
  exactly for REAL, `true` / `false` only for BOOL; NaN and infinities are always refused;
* for `plc.write`: the member is **not** one of the command hand-over (`nRequestId`, `nCommand`, `fParam` and its
  elements, in any letter case): those are written only by `plc.command`, as one command; and the block has taken the
  last command (`nAckRequestId` equals `stCommand.nRequestId`), so no write changes a command that is still pending;
* the call's time budget is not spent (a write waits at most 10 s, less when the call's budget ends sooner).

`plc.command(driver, command, params)` is the safe way to send a command. Every one of its targets is checked first, so
a refusal writes nothing. It refuses while the block has not taken the previous command (`<instance>.nAckRequestId`
differs from `stCommand.nRequestId`: the block is not called, is disabled, or has not run a cycle since), because new
parameters could otherwise reach the block under the previous request id. It then writes `fParam[0..3]`, then
`nCommand`, then `nRequestId` (the previous id + 1; after 4294967295 it continues at 1, never 0) **as six separate ADS
writes, not one ADS sum command**. That is safe because the block hands a command over only when `nRequestId` changes,
and `nRequestId` is written last; a write that fails before it leaves `nRequestId` unchanged, so the block hands nothing
new over (the reason says so). Writes of one driver are serialised, and no write of either function reaches the inbox
while a command is pending, so two plugins cannot interleave their commands on one driver. (Two driver entries for the
same PLC and bridge instance have separate locks: configure one.) **A command is only ever sent whole**: `plc.write`
refuses `nRequestId`, `nCommand` and `fParam[i]` (security review r8 F4: written piecewise, one plugin could hand
over its command code with the parameters another plugin had just sent, or replay the last command by moving
`nRequestId` on). `plc.write` remains for members a site adds to `ST_HeimdallBridgeCommand` beyond the standard
ones; they are not part of a command hand-over, hold whatever was written last by any writer, and the PLC program
must not take them as belonging to a particular command.

The block acknowledges **receipt**, not execution: `nAckRequestId` becomes the request id when it handed the command
over. To see it from Lua, configure it as a normal point of the driver (e.g. field `BridgeAckId`, address
`MAIN.fbBridge.nAckRequestId`) and read it with `plc.read('cx-1/BridgeAckId')`; expose a result variable of the PLC
program the same way if the plugin needs to know what the command did.

```lua
local id, why = plc.command('cx-1', 3, { 1250.0 })   -- e.g. "set spindle speed": the meaning is the PLC program's
if not id then log.warn('command refused: ' .. why) return end
-- later (next tick): has the block taken it?
if plc.read('cx-1/BridgeAckId') == id then log.info('PLC took request ' .. id) end
```

**Audit.** Every call that passed the capability check is audited, accepted or refused: plugin id,
function, driver, symbol, value, outcome (`accepted`, `refused`, or `failed` when the PLC or the connection answered an
error after something was sent), reason, the PLC instance path and, for `plc.command`, the request id. The record goes
to the agent log and to a durable outbox on disk (`<state>/audit-outbox`, 4 MiB; a full outbox refuses new records,
none is dropped) that the
agent publishes on its MQTT `events` topic as source `AgentPlcWrite` (level `Info` for accepted, `Warning` otherwise)
once the broker is reachable, after the lifecycle events. Accepted and failed writes always get their own record;
**refusals are coalesced**: at most one refusal record per second per plugin, and the same reason again at most once a
minute; the refusals in between are counted, and the count (`suppressedRefusals`) is in the plugin's next record (a
plugin that stops without another write loses that count; the agent log has no line per counted refusal either).
Refusals are not stored once the audit outbox is half full, so they can never push an accepted write's record out. The backend stores it as an agent event (`agent_events`:
source, level, time, message); the message text holds every field, the structured JSON payload
(`heimdall.plc-write/1`) is sent but not stored by the backend. Calls refused by the rate limit are audited at most once
per second; the others are counted and the count is in the next record. A call refused because the capability is
missing is only logged (once per function), as for every capability. When the agent cannot audit durably (no audit
path, no machine identity yet, or the audit outbox has less than 16 KiB left, e.g. while the broker is unreachable for
long), writes are refused (security review r8 F9: before, a full outbox dropped records while the writes went on). The record is written after the PLC answered: if the agent
crashes between the write and the record, or the disk refuses the record, the write is in the PLC but its record only
in the agent log (or nowhere, after a crash). An unexpected error of the driver or the ADS library is recorded as
`failed`.

The type check is by name: an instance whose type is called `FB_HeimdallTelemetryBridge` (in any library namespace)
is accepted; the agent cannot tell that it is Heimdall's block and not another with the same name.

Not verified against a TwinCAT runtime (none is available to the test suite): the symbol lookup of members and array
elements, the write itself (`IValueSymbol.WriteValueAsync` of Beckhoff.TwinCAT.Ads) and the block's behaviour are
covered by tests against a fake ADS connection only.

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

| Function | Arguments | Returns | `nil, reason` when | Capability |
| --- | --- | --- | --- | --- |
| `telemetry.emit(key, value[, meta])` | `key` 1 to 200 characters without control characters; `value` a finite number (`true` / `false` are sent as 1 / 0); `meta.unit` (longer than 32 characters is cut), `meta.timestamp` (Unix seconds or ISO 8601; default now) | `true` | not granted; no key; not a finite number; a bad timestamp; `rate limit: ...`; the queue refused it | `localapi` |
| `telemetry.latest(key)` | a bare key = the plugin's own metric; `<plugin id>:<key>` another Lua plugin's | `{ key, source, value, unit, timestamp }` (the unit as cut by `telemetry.emit`: line breaks removed, at most 32 characters) of the latest value a Lua plugin emitted since the agent started | not granted; nothing emitted under that key | `localapi` |
| `telemetry.moving_average(values[, window])` | array of numbers or of `{ value = n }`; `window` nil or 0 or less = all | the mean of the last `window` numbers | `nil` (one value) for an empty array | none |
| `telemetry.detect_spike(current, history[, sensitivity])` | `sensitivity` in standard deviations, nil or 0 or less = 2.5 | `{ is_spike, deviation, mean, std_dev }`: `deviation` = distance from the mean of `history` in standard deviations, `is_spike` when it reaches `sensitivity`; fewer than 3 values: `{ is_spike = false, deviation = 0, mean = current }` | never | none |

* `telemetry.emit`: the point goes the way of the local extension API (`POST /api/v1/extensions/telemetry`, API
  Reference 6.1): queued in the agent's bounded extension queue (10,000 points / 4 MiB, the oldest dropped first while
  the broker is unreachable; it is **not** written to the disk spool) and forwarded on the device's MQTT `telemetry`
  topic as metric `Extension:<plugin id>:<key>`; the backend stores it as `dp.<key>` of the controller's station.
  **Rate limit** per plugin: 50 points per second, bursts of 500.
* Unlike the backend's `telemetry.emit(machine_id, metric, value, metadata)` there is no machine argument: the agent is
  the machine.
* `telemetry.latest(key)`: in memory only (forgotten when the agent restarts), at most 10,000 keys in all and 1,000
  per plugin. A new key beyond its plugin's 1,000 replaces that plugin's least recently written key; beyond 10,000 in
  all, the least recently written key of the plugin holding the most. The order is the agent's receipt, never
  `meta.timestamp`, so no plugin can push another's values out.
* `moving_average` and `detect_spike` give the backend's result for arrays of numbers (and of `{ value = n }`). With
  other entries mixed in, the agent skips them before taking the window, the backend counts the window over array
  positions. The agent's `window` and `sensitivity` are optional; the backend's must be passed (`0` for the default).

### 4.8 `events`

| Function | Arguments | Returns | `nil, reason` when | Capability |
| --- | --- | --- | --- | --- |
| `events.emit(level, message[, payload])` | `level`: `Info`, `Warning`, `High` or `Critical` (case-insensitive); `message` 1 to 4,000 characters; `payload` any data value (sent as JSON, at most 64 Ki characters) | `true` | not granted; no level or message; an unknown level; a message too long; the payload is larger than 64 Ki characters; `rate limit: ...` | `localapi` |

The event is queued like `POST /api/v1/extensions/events` (1,000 events / 4 MiB) and forwarded on the device's `events`
topic with source `Extension.<plugin id>`. **Rate limit**: 5 events per second, bursts of 50. The backend's `events`
table (`events.on`, `events.trigger`) is a script-internal event bus; the agent's sends events to the backend.

### 4.9 `system`

| Function | Arguments | Returns | `nil, reason` when | Capability |
| --- | --- | --- | --- | --- |
| `system.metrics()` | | `{ cpu_percent, memory = { total_bytes, available_bytes, used_percent }, disk = { path, total_bytes, free_bytes, used_percent }, uptime_s, agent_process = { working_set_bytes } }` | never | none |

Linux reads `/proc/stat` and `/proc/meminfo`, Windows `GetSystemTimes` and `GlobalMemoryStatusEx`; `disk` is the volume
holding the plugin's data directory; `uptime_s` the host's uptime. `cpu_percent` is the busy share of all CPUs between
two readings: the first call answers `nil`, and calls less than 250 ms apart repeat the last value (the readings are
shared by all Lua plugins). Every value the platform does not provide is `nil`.

### 4.10 `fs`

Files.

| Function | Arguments | Returns | `nil, reason` when | Capability |
| --- | --- | --- | --- | --- |
| `fs.read(path)` | | the file's text (UTF-8, at most 1 MiB) | no such file; larger than 1 MiB (at most 1 MiB + 1 byte is read, whatever size the file reports); not a regular file (a FIFO, socket or terminal; Linux opens non-blocking, so nothing can hold the call); refused path; I/O error | own data directory: none; else `fs.read:<dir>` or `fs.write:<dir>` covering it |
| `fs.write(path, text)` | `text`: a string (a number is written as its text), at most 1 MiB | `true` (replaces the file, creates missing directories) | not a string; too large; a directory; not a regular file (a FIFO, socket or device; Linux opens non-blocking); an executable file (Linux: any execute bit); refused path; I/O error | own data directory: none; else `fs.write:<dir>` |
| `fs.append(path, text)` | as `fs.write` | `true` (the file may grow to 16 MiB) | as `fs.write`; the file would grow beyond 16 MiB | as `fs.write` |
| `fs.exists(path)` | | `true` / `false` (file or directory) | refused path | as `fs.read` |
| `fs.list([dir])` | default: the data directory | array of `{ name, type = "file" \| "dir" \| "link", size, modified }`, sorted, at most 1,000 (of a larger directory, the first 1,000 the file system returns, sorted; the rest is not read) (`size` nil for directories and links) | no such directory; refused path | as `fs.read` |
| `fs.remove(path)` | | `true`; `false` when there was no file (files only) | refused path; I/O error | as `fs.write` |

* A **relative path** is inside the plugin's own data directory (`<state>/plugins/<id>/data`), which is always allowed;
  a relative path that leaves it (`../`) is refused.
* An **absolute path** must lie below the path of a **scoped** grant: `fs.read:/var/lib/recipes` reads below it,
  `fs.write:/var/lib/recipes` reads and writes. The unscoped `fs.read` / `fs.write` (for a process plugin: anywhere the
  confined account may) open **nothing** beyond the data directory for a Lua plugin: it runs inside the agent with the
  agent's rights (root / SYSTEM) and no OS confinement.
* **The agent's policy must name the scope.** A Lua plugin's `fs.read:<dir>` / `fs.write:<dir>` is granted only when
  `AllowedPluginCapabilities` holds a **scoped** entry of the same name that covers it (`fs.write:/var/lib/recipes`
  covers `fs.write:/var/lib/recipes/out`); `*` and the unscoped `fs.read` / `fs.write` of the default policy do not.
  Without such an entry the plugin is not installed (`Capabilities not allowed on this agent`), or, already
  installed, not started. `fs.write:<dir>` in the policy does not cover a declared `fs.read:<dir>`: list both when the
  plugin declares both.
* **System directories stay closed** even inside a granted scope. The rule (security review r10 A2): a directory is
  closed when the system or a privileged service runs, loads or reads as configuration what lies in it without an
  execute bit being needed (crontabs, launchd plists, PHP pages, package scripts, DLLs found through `PATH`), or when it
  holds other users' or processes' secrets.
  * **Every Unix-like host** (Linux, FreeBSD / TwinCAT/BSD, macOS) gets one list, the union of all three (a directory
    one of them lacks costs nothing to close): `/etc`, `/proc`, `/sys`, `/dev`, `/boot`, `/efi`, `/root`, `/home`,
    `/usr` (with `/usr/local/etc`, the TwinCAT/BSD configuration), `/bin`, `/sbin`, `/lib*`, `/run`, `/opt`, `/srv`,
    `/snap`; under `/var`: `run`, `spool`, `lib`, `log`, `cache`, `mail`, `www`, `backups`, `opt`, `cron` (root's
    crontab on FreeBSD), `at`, `db`, `audit`, `yp`, `root`; FreeBSD `/rescue`, `/libexec`, `/compat`; macOS
    `/private` (the real `/etc`, `/var`, `/tmp`), `/Library` (`LaunchDaemons`), `/System`, `/Applications`, `/Users`,
    `/Volumes`, `/Network`, `/cores`. On macOS the comparison ignores case (`/LIBRARY` is `/Library` on its default
    file systems). Other `/var` directories (`/var/tmp`, a plant's own `/var/recipes`) stay open to a scope.
  * **Windows:** the Windows directory, `Program Files` (both), **all of** `ProgramData` (Microsoft, Beckhoff's TwinCAT
    3.1.4026 boot project and configuration, and every other vendor's tree: OPC, Siemens, Rockwell), `<system
    drive>\Users`, `\TwinCAT`, `\inetpub`, `\PerfLogs`, `\System Volume Information`, `\$Recycle.Bin`, `\Recovery`,
    `\Boot`, and every absolute directory on the agent's `PATH` that is not a volume root (a DLL or EXE planted there
    is loaded by SYSTEM services).

  A path in one of them is open only below a directory **inside** it that the policy itself names
  (`fs.read:/etc/recipes` in `AllowedPluginCapabilities` opens `/etc/recipes`; a wider grant such as `fs.read:/` never
  opens `/etc`, and neither does an entry naming the system directory itself, `fs.read:/proc`). Example:
  `fs.write:/var/lib/recipes` in both the policy and the manifest opens `/var/lib/recipes`;
  `fs.write:C:\ProgramData\Vendor\recipes` opens that directory of `ProgramData`.
* The agent's own directories stay closed whatever a scope or the policy covers: its configuration directory
  (`agent.json`), its state directory (keys, identity, other plugins' data), the spool and the install directory.
* **Windows path forms** that name a file other than they read are refused before any check (security review r8 F8):
  a `:` after the drive (alternate data streams, `Heimdall::$INDEX_ALLOCATION`), a segment that looks like an 8.3
  short name (`PROGRA~3`, any `~` followed by a digit), device and extended-length paths (`\\?\`, `\\.\`, `\??\`),
  reserved device names (`NUL`, `COM1.txt`, `CONOUT$`), a segment ending in a dot or a space (Windows drops it), and a
  UNC path to this machine (`\\localhost\C$\...`, `\\127.0.0.1\...`, `\\<own machine name>\...`; r9 N8). A
  `subst` or mapped drive letter for a local folder is not detected: do not name one in a scope.
  Use the long, plain name. (A real file whose name contains `~` and a digit cannot be addressed.)
* No **link** is followed: below the data directory, no component below it may be a link; for any other path, no
  component from the volume root on (`/srv/recipes` that is itself a link to `/etc` is refused). Configure the real
  path. On **Linux** the open itself follows no link (security review r9 N5): `fs.read`, `fs.write`, `fs.append` and
  `fs.remove` open each directory relative to the one above it with `O_NOFOLLOW` (`openat`), create missing
  directories the same way (`mkdirat`) and open the file with `O_NOFOLLOW`, so a directory swapped for a link
  between the check and the open (by a local user or a process plugin writing in the same scope) is refused, not
  followed. On **Windows** (security review r10 A1; an unprivileged user can create a junction, or an object-manager
  link under `\RPC Control`, in any directory they can write) every directory from the root is opened with
  `FILE_FLAG_OPEN_REPARSE_POINT` and held open without delete sharing (so it cannot be renamed or replaced), a reparse
  point is refused, and the file's handle is accepted only when its final path (`GetFinalPathNameByHandle`) is the
  checked path; nothing is written or truncated before that, and a file created at a redirected place is deleted
  again. `fs.write` / `fs.append` also refuse programs, libraries and scripts Windows runs (`.exe`, `.dll`, `.sys`,
  `.ps1`, `.bat`, `.cmd`, `.vbs`, `.js`, `.msi`, `.lnk`, `.reg`, `.inf`, ...), the analogue of the Linux execute-bit
  refusal. **The Windows path has not been run on Windows yet** (written against the documented Win32 API; its
  decision logic is unit-tested on Linux). **What remains:** on macOS and FreeBSD the path is checked and then opened
  by path, so that race stays open there (a local user who can write in a granted scope can redirect one write); on
  Windows an empty directory created at a redirected place is not removed; `fs.exists` and `fs.list`
  check by path on every system (they read names and sizes, never contents); a hard link to another file placed in a
  scope is not detected (Linux `fs.protected_hardlinks`, on by default in the common distributions, stops a user
  linking a file they do not own).
* The reason of an I/O error is the system's message.

### 4.11 `http`

| Function | Arguments | Returns | `nil, reason` when | Capability |
| --- | --- | --- | --- | --- |
| `http.request(options)` or `http.request(url)` | `url` (absolute `http://` or `https://`), `method` (`GET` default, `POST`, `PUT`, `PATCH`, `DELETE`, `HEAD`), `headers` (table of strings; no CR / LF), `body` (string, at most 1 MiB; `Content-Type` from `headers`, default `text/plain`), `timeout_ms` (default 5,000, at most 30,000, and never longer than what is left of the call's budget) | `{ status, ok, headers, body, truncated }` | not granted; a bad option; a header refused; the budget is spent; `timed out after <n> ms`; connection or TLS errors; with the loopback-only grant, a host that is not a loopback address | `network`: any host; `network.loopback` or `localapi`: the local host only |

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
| --- | --- |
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
(`LuaAgentPluginTests.TheSamplePlugin_DerivesTheSpindlePower_FromTwoPlcSymbols`). Design advice and the reviewer's
checklist: [reference section 7](LUA_REFERENCE.md#72-an-agent-lua-plugin).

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

The index of every Lua function of the three runtimes, with a link to its table, is
[reference section 9](LUA_REFERENCE.md#9-function-index). This chapter has 40 functions in 11 tables, plus `require`
and `print`.
