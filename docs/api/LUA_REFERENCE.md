# Heimdall Lua reference

Lua is Heimdall's scripting interface in three places: **server scripts** in the backend (automation rules, scheduled
jobs, KPIs, UI extension handlers), **client scripts** in the viewer's browser (UI extension badges and buttons) and
**Lua plugins** on the edge agent (PLC-derived values, local integrations). This page is the single entry point: which
interface to pick, how the three runtimes differ, the conventions they share, the complete server and browser API, the
plugin design guide, a cookbook and an index of every function. The agent's API has its own chapter,
[Lua API of the edge agent](LUA_AGENT_API.md), in the same format; the [index](#9-function-index) covers all three.

Everything here is derived from the code (`src/shared/lua/`, `src/shared/lua-sandbox/`,
`src/backend/Heimdall.Backend.Api/Services/LuaAutomationService.cs`, `src/backend/Heimdall.Infrastructure/Services/DbPlantDataProvider.cs`,
`src/frontend/web/app/utils/lua/browser/`, `src/agent/Heimdall.Agent.Daemon/Infrastructure/Plugins/Lua/`). The design
intent behind the scripting platform is in [`src/shared/lua/spec.md`](../../src/shared/lua/spec.md). The REST endpoints
that manage scripts, schedules and access requests are in [API Reference 1.14](API_REFERENCE.md#114-lua-automation-apiv1lua).

**Contents:**

1. [Which interface to use](#1-which-interface-to-use)
2. [The three runtimes](#2-the-three-runtimes)
3. [Conventions shared by all APIs](#3-conventions-shared-by-all-apis)
4. [Server scripts](#4-server-scripts)
5. [Browser client scripts](#5-browser-client-scripts)
6. [Agent Lua plugins](#6-agent-lua-plugins)
7. [Plugin design guide](#7-plugin-design-guide)
8. [Cookbook](#8-cookbook)
9. [Function index](#9-function-index)
10. [Known limitations and open items](#10-known-limitations-and-open-items)

---

## 1. Which interface to use

| I want to ... | Use | Where it runs |
| --- | --- | --- |
| Open a ticket when a station metric crosses a limit | server script, trigger `TelemetryChange` ([4.1](#41-triggers-and-context-variables)) | backend, on every ingested station metric |
| Run a check every hour / every night (overdue tasks, preventive maintenance, handover summary) | server script, trigger `Scheduled` with a schedule ([4.4](#44-schedules-and-run-history)) | backend, `LuaScheduleRunner` |
| Compute a KPI (OEE, scrap rate) and look at it in the editor | server script, trigger `Manual`, "New KPI" wizard ([8.7](#87-kpi-scrap-rate-of-a-station)) | backend, test run (dry) |
| Add a button to the station page that changes plant data | UI extension with a server handler (`ui.register_action{ handler = ... }`, [4.13](#413-ui)) | backend, on click |
| Show a badge or a hint computed from what the user is looking at | UI extension with a `client_script` ([5](#5-browser-client-scripts)) | the viewer's browser, read-only |
| Derive a value from PLC points, check plausibility at the machine, talk to a local service | agent Lua plugin ([6](#6-agent-lua-plugins), [LUA_AGENT_API.md](LUA_AGENT_API.md)) | edge agent, in-process |
| Feed a BI tool, a dashboard or an export; let another system create or read tickets and tasks | **REST API** ([API Reference](API_REFERENCE.md), [Integration Guide](../guide/INTEGRATION_GUIDE.md), [BI integration](../architecture/BI_INTEGRATION_AND_EXPORTS.md)) | the other system |
| Report from a BI tool with logic only a script has | REST call of a stored read-only script: `POST /api/v1/lua/scripts/{id}/run?dryRun=true`, the result is `returnValue` | backend, dry run |

**The REST API stays the interface for external systems and custom reporting.** Lua runs inside Heimdall, as the
script's run-as user, bounded in time and memory, and returns one result per run; it is the right tool for rules that
react to plant events and act on plant data. Anything that pulls data out (Grafana, Excel / PowerQuery, Power BI,
a data warehouse load), anything that runs on its own schedule outside Heimdall and anything that needs paging over
large data sets uses REST with a session or an automation key: [API Reference](API_REFERENCE.md),
[Integration Guide](../guide/INTEGRATION_GUIDE.md) section 1 ("Choose the right door") and
[BI Integration and Exports](../architecture/BI_INTEGRATION_AND_EXPORTS.md). The agent's local REST API
([API Reference 6.1](API_REFERENCE.md#61-edge-extension-rest-api-local-daemon-interface)) also stays, for process plugins and
local tools that are not Lua.

### Worked example: overdue tasks per person, as Lua and as REST

The same report, "who has overdue open tasks", both ways. Both read `GET /api/v1/tasks/overview` semantics
([API Reference 1.16](API_REFERENCE.md#116-task-tracking-linked-tasks-task-board-tracker-connections)); the counts are
identical when the script's run-as user and the REST caller are the same person in the same organisation.

Lua (a `Manual` or `Scheduled` server script; runs as the script's run-as user in its organisation):

```lua
local o = tasks.overview({ scope = 'organization', group_by = 'assignee' })
if o == nil then return 'overview not available' end
local rows = {}
for _, g in ipairs(o.groups) do
  if g.counts.overdue > 0 then
    rows[#rows + 1] = { who = g.label, overdue = g.counts.overdue, open = g.counts.open }
    print(string.format('%-30s %3d overdue of %3d open', g.label, g.counts.overdue, g.counts.open))
  end
end
return { generated_at = o.generated_at, rows = rows }
```

REST (a reporting job outside Heimdall; runs as the user whose session token it sends):

```bash
curl -s "https://<heimdall>/api/v1/tasks/overview?scope=organization&groupBy=assignee" \
     -H "Authorization: Bearer $TOKEN" -H "X-Organization-Id: $ORG" |
  jq '{ generated_at: .generatedAt,
        rows: [ .groups[] | select(.counts.overdue > 0) | { who: .label, overdue: .counts.overdue, open: .counts.open } ] }'
```

Differences that decide: the Lua version can act on what it finds in the same run (comment on the tasks, raise their
priority, see [8.3](#83-overdue-task-escalation-with-blockers-and-mentions)) and runs on Heimdall's schedule; the REST
version runs where the report lives, pages and stores the data as it likes, and needs no script author. Field names are
snake_case in Lua and camelCase in JSON.

---

## 2. The three runtimes

| | Server scripts | Browser client scripts | Agent Lua plugins |
| --- | --- | --- | --- |
| Engine, dialect | MoonSharp 2.0, **Lua 5.2** dialect | wasmoon 1.16 (C Lua compiled to WebAssembly), **Lua 5.4** | MoonSharp 2.0, **Lua 5.2** dialect (the same sandbox as the server: `src/shared/lua-sandbox`) |
| Where | backend process (`LuaScriptEngine`) | the viewer's browser, lazily loaded | edge agent process (`LuaPluginEngine`) |
| Code comes from | `backend.lua_scripts` (scripts page, `POST /api/v1/lua/scripts`), or ad-hoc test runs (`POST /api/v1/lua/execute`) | `props.client_script` of a UI extension a server script registered | a signed plugin package (manifest `runtimeType: "Lua"`) |
| Identity | the script's run-as user (its last editor; the system user for seeded scripts; a schedule's last editor for its runs) ([4.3](#43-identity-scope-rights-and-access-requests)) | the signed-in viewer, but it can only read what the page passes in | the agent; privileges come from the plugin's granted capabilities |
| Scope | the script's organisation (a global script: all organisations to read, rows without an organisation to write); a scheduled run with targets: only those stations | the page in view (`ctx`) | the agent's machine |
| May write | machines, machine and personnel groups, tickets, tasks, through the API, each write checked against the REST right ([4.3](#43-identity-scope-rights-and-access-requests)) | nothing (toasts and badges on the page only) | its `kv` store and data directory; telemetry, events, files, HTTP per capability |
| Time | 5 s per run (`LuaSandboxOptions.MaxExecutionTime`); a schedule sets 1 to 300 s (default 30) | 250 ms per run | per call: `lua.callBudgetMs` (default 1 s, 10 ms to 30 s); a command run: `PluginExecutionTimeoutSeconds` |
| Memory | 128 MiB allocated per run (on the executing thread) | 4 MiB above the fresh state | `lua.memoryMb` per call (default 32 MiB, at most 256) |
| Instruction check | deadline and cancellation every 1,024 VM instructions; allocation and stack depth every instruction | wasmoon's hook every 1,000 instructions | as the server |
| Bounds inside one built-in call | `string.rep`, `table.concat`: 1,000,000 characters (and values joined); `string.gsub`: result at most 1,000,000 characters longer than its subject; `unpack` / `table.unpack` / `string.byte`: 100,000 values; pattern matching checks the time budget every 1,024 steps, so a backtracking pattern ends at the budget (`LuaSandboxOptions`, `LuaPatterns`) | none beyond the memory cap | as the server |
| Script size | 65,536 characters | part of the registering server script | 256 KiB per file |
| Output | `print`: 500 lines, 100,000 characters | `print`: 100 lines, 1,000 characters each | command run: 500 lines, 64 KiB; service: `print` is a log line |
| Libraries | `string`, `table`, `math`, `bit32`, base (`assert`, `error`, `ipairs`, `pairs`, `next`, `select`, `tonumber`, `tostring`, `type`, `unpack`, `print`) | `string`, `table`, `math`, `utf8`, base (with `pcall`, `error`, `setmetatable`, `getmetatable`) | as the server, plus `require` (own package) and the agent tables |
| Removed | `os`, `io`, `debug`, `package`, `require`, `load`, `loadstring`, `loadfile`, `dofile`, `coroutine`, `pcall`, `xpcall`, `getmetatable`, `setmetatable`, `rawget`, `rawset`, `rawequal`, `rawlen`, `collectgarbage`, `string.dump`, `_MOONSHARP`, `json` | `os`, `io`, `debug`, `package`, `coroutine` (never loaded), `load`, `loadstring`, `loadfile`, `dofile`, `require`, `collectgarbage`, `rawget`, `rawset`, `rawequal`, `rawlen` | as the server (`require` replaced by the package loader, `json` by the agent's) |
| Errors surface as | the run's `error` (`Lua error: ...`, `Script execution timed out ...`, `Execution error: ...`), the script's last-execution status, the run history of scheduled runs | an action's error as its toast; a failing badge script leaves the badge as registered; `success: false` in the editor's console | `extra.lua.lastError` in the plugin status, the agent log, the action's answer, a crash for budget overruns |

There is **no clock on the server**: `os` is removed and no API returns "now" except as a field of a result
(`tasks.overview().generated_at`, `telemetry.process_change().timestamp`) or the context of a scheduled run
(`context_scheduled_for`). Use the computed fields instead (`is_overdue`, `tickets.check_sla`, `escalation.next.minutes_until_due`).
The browser has `ctx.now`; the agent has the `time` table.

### 2.1 Dialect differences that bite

Checked against the runtimes (MoonSharp behaviour from the backend tests and the interpreter; Lua 5.4 by running
wasmoon 1.16 under Node, 2026-11-23):

| Code | Server and agent (MoonSharp, 5.2) | Browser (Lua 5.4) |
| --- | --- | --- |
| `7 // 2` | syntax error | `3` |
| `3 & 5`, `1 << 4`, `~x` | syntax error; use `bit32.band(3, 5)`, `bit32.lshift(1, 4)`, `bit32.bnot(x)` | `1`, `16`, ... ; `bit32` does not exist |
| `local x <const> = 1`, `<close>` | syntax error | allowed |
| `tostring(10 / 2)`, `tostring(#t)` | one number type (double): integral values print without a fraction (`5`, `1`) | `10 / 2` is a float: `5.0`; `#t` and integer literals are integers: `1` |
| `math.type(1)`, `math.tointeger`, `utf8.*` | do not exist | exist |
| `goto continue` / `::continue::` | supported | supported |
| `string.format('%d', 3.5)` | (not verified) | error: number has no integer representation |
| `pcall`, `setmetatable` | removed | available |

The editor's lint (`utils/lua/browser/lint.ts`) flags `//`, bitwise operators and `<const>` / `<close>` for server
scripts; the syntax check itself runs on Lua 5.4, so other differences (number formatting, `math.type`) show only when
the server runs the script. Format numbers explicitly (`string.format('%.1f', x)`) when the text matters.

---

## 3. Conventions shared by all APIs

### 3.1 Names and option tables

Functions and fields are snake_case (`get_latest`, `machine_id`, `is_overdue`). Optional arguments come last; several
options go into one table (`tasks.list({ status = 'ToDo', limit = 20 })`). A few server functions also accept the
camelCase spelling of a filter key (`machineType`, `groupId`, `machineId`), listed at the function.

### 3.2 Refusals: nil, false, empty, and `nil, reason` on the agent

| Runtime | A refused or impossible call answers | The reason is |
| --- | --- | --- |
| Server | `nil` for a function that returns a record, `false` for one that returns a boolean, an empty table for a list, `0` for a count | not returned; an access refusal adds an `[access] ...` line to the run's output and log ([4.3](#43-identity-scope-rights-and-access-requests)) |
| Agent | `nil, "<reason>"` (two values) | the second value, e.g. `capability 'plc.read' is not granted` |
| Browser | `false` from `ui.toast` / `ui.badge` beyond the per-run limit; `''` from a `fmt.*` helper given a value it cannot format | not returned |

A script that only looks at the first value behaves the same on the server and the agent. **Nothing raises** for
unknown ids, invisible rows, values outside a scale or refused writes, with these exceptions, which end the run with an
error:

* `tickets.create` (and `tickets.trigger_preventive_maintenance`, `tickets.create_from_analytics`) when the write is
  refused: there is no "refused" ticket to return ([4.9](#49-tickets)).
* `ui.register_*` with an id that is not 1 to 64 characters of `[A-Za-z0-9_.:-]`, and the 51st extension of a script.
* `string.rep` beyond 1,000,000 characters; budget overruns (time, memory, callback depth) on every runtime.
* A write outside the run's write scope that the access checks do not catch first (`tickets.create`, machine-group writes of a script without a run-as user; [4.3](#43-identity-scope-rights-and-access-requests)).
* On the agent: `require` of a name that is not a file of the package.
* Calling a function with an argument of the wrong Lua type (a table where an id string is expected, a string that is
  not a number where a number is expected) is outside the conventions; pass the documented types. The optional numeric
  arguments of the server functions (`get_history`'s count, `moving_average`'s window, `detect_spike`'s sensitivity,
  `check_sla`'s hours) may be left out or nil: that is the default, as on the agent.

### 3.3 Ids, keys and numbers

| Entity | Accepted as | Notes |
| --- | --- | --- |
| Machine (station) | id (GUID), custom identifier (`L01-CNC-01`) or name | `machines.*`, `groupings.*` members, `tickets.list{ machine_id }`, `tickets.create{ machine_id }`, `telemetry.*` (resolved to the id, [4.8](#48-telemetry)). |
| Ticket | id (GUID) | `tickets.get`, `update_status`, `escalate`, `escalation`, `check_sla`. The ticket number (`TKT-000042`) is accepted by the task functions (`tasks.links`, `tasks.link`, `tasks.list{ ticket_id }`, `tasks.create{ ticket_id }`). |
| Task | id (GUID) or key (`TASK-000012`) | every `tasks.*` function except `tasks.mention('task', id)`, which takes the id |
| Machine group, personnel group | id (GUID) or name | `groupings.*` |
| User | the user id (`auth.user.id`) | `groupings` personnel members, `tasks.mention('user', id)`; `tasks.assign` also takes an e-mail |

Ids are returned as strings. Numbers are Lua numbers; the server converts every number to a double.

### 3.4 Dates and times

Every date a server function returns is an ISO 8601 string with offset, round-trip format
(`2026-11-23T08:15:00.0000000+00:00`). Dates passed in (`tasks.create{ due_at }`, `tasks.update`) are ISO 8601 (a date
alone is midnight UTC; no offset = UTC) or Unix seconds. Compare dates with the computed fields (`is_overdue`,
`is_due_soon`, `minutes_until_due`, `remaining_minutes`) rather than by parsing: the server has no clock and no date
library. Durations are minutes or hours as the field name says.

### 3.5 Limits instead of paging

Lua lists are not paged: they are capped. `machines.list`, `tickets.list`, the personnel-group list and each member list return at
most 1,000 rows (the machine-group list is not capped); `tasks.list` at most 1,000 (`limit` 1 to 1,000); `telemetry.get_history` at most 1,000 points of
which the buffer holds 200 ([4.8](#48-telemetry)); `tasks.overview` reads at most 10,000 tasks and says `truncated`.
A report over more rows than that belongs to REST, which pages ([1](#1-which-interface-to-use)).

### 3.6 Dry runs

A **dry run** executes the script against live reads and records its writes instead of applying them. Test runs from
the editor and `POST /api/v1/lua/execute` are dry unless `dryRun: false`; `POST /api/v1/lua/scripts/{id}/run?dryRun=true`
dry-runs a stored script; the UI extension registry runs extension scripts dry when it registers them. The script sees
the global `context_dry_run = true`. A dry run has the access of the real run: a stored script's dry run admits its
run-as user like a real run (a refused admission refuses the dry run with `Run refused: ...`), and editor code runs
with the caller's own rights, dry or real. A recorded write answers what the real one would answer: its target exists
(checked by a read) and the run's access allows it (rights, grants, schedule targets, tenant scope, the same checks as
the real write); a write the real run would refuse is recorded with `wouldSucceed = false` and the refusal in `reason`,
and the run's output lists it as an `[access]` note. A refused `tickets.create`, which ends a real run, is only recorded
in a dry run. `tasks.overview` `mine` / `team` answer for the run-as user (the caller for editor code). The UI extension
registry's dry run (to collect the registrations) admits no user. A ticket created in a dry run has no `ticket_number` (`''`). Reads do not see recorded writes, except that a ticket or task
created in the run can be read back by its id (a task also by its placeholder key `TASK-DRYRUN-<n>`), and a task write
answers the changed task as a copy.

Recorded operations (the `operation` of each entry of `recordedWrites`; at most 500 per run, the rest counted in
`droppedWrites`): `machines.update_status`, `machines.set_property`, `groupings.add_member`, `groupings.remove_member`,
`telemetry.emit`, `tickets.create` (also for `trigger_preventive_maintenance` and `create_from_analytics`),
`tickets.update_status`, `tickets.escalate`, `tasks.create`, `tasks.update` (also for `tasks.assign`), `tasks.move`,
`tasks.link`, `tasks.block`, `tasks.unblock`, `tasks.comment`. Everything else is a read or stays inside the run
(`events.*`, `telemetry.on_change` / `process_change`, `groupings.define_rule` / `evaluate_rule`, `ui.*`). The column
"Dry run" in the tables below says which entry a write records. Browser scripts and agent plugins have no dry run (the
browser cannot write; agent plugins are tested in plugin dev mode or the unit-test harness, [6](#6-agent-lua-plugins)).

---

## 4. Server scripts

A server script is a row of `backend.lua_scripts`: name, description, trigger, code, active flag, owner organisation
(null = global, platform-owned) and run-as user. Writing scripts needs `EngineeringAdministration`; reading and running
them `RemoteExecution` (REST: [API Reference 1.14](API_REFERENCE.md#114-lua-automation-apiv1lua)). The web app's
scripts page (`/dashboard/scripts`) has the editor with syntax check and lint, the in-app API reference (the same
functions as below, `src/frontend/web/app/utils/lua/luaApiReference.ts`), dry test runs with recorded writes, the
schedule editor, the run history and the access requests.

### 4.1 Triggers and context variables

A run receives its context as **global variables**, by convention named `context_*` (every key of a caller's context
becomes a global; it cannot shadow an API table or a standard global). What each trigger passes:

| Trigger | Runs when | Context globals |
| --- | --- | --- |
| `Manual` | `POST /api/v1/lua/scripts/{id}/run` (API), test runs | whatever the caller sends as the JSON body; the scripts page's test run and "Run for real" (both `POST /api/v1/lua/execute` with the editor's code; "Run for real" runs with the caller's own rights, not the script's run-as user) send `context_test_mode = true`, `context_simulated_time` (ISO) and `context_machine_id` (the picked test station) |
| `TelemetryChange` | every numeric station metric the backend ingests: global scripts and the station's organisation's scripts; `POST /api/v1/lua/telemetry/evaluate`: global scripts and those of the caller's organisation | `context_machine_id` (ingestion: the station's id; the endpoint: the `machineId` as sent), `context_metric`, `context_value` |
| `Scheduled` | its schedule ([4.4](#44-schedules-and-run-history)), "Run now" | `context_trigger = "Scheduled"`, `context_run_trigger` (`Schedule`, `CatchUp`, `RunNow`), `context_run_id`, `context_scheduled_for` (ISO; nil for run now), `context_schedule_time_zone`, `context_target_station_ids`, `context_target_machine_group_ids` (arrays, empty = the script decides) |
| `UiExtension` | registration: when the script is saved and when the registry is first built after a start (dry); an action: `POST /api/v1/lua/ui-extensions/{id}/invoke` | none as globals; an action's handler receives the request's context as its argument ([4.13](#413-ui)) |
| `SlaPreventiveCheck` | every `Lua:Scheduling:SlaCheckIntervalSeconds` (default 300; one backend instance per interval, `0` = off), run by the scheduled-script runner; and `POST /api/v1/lua/sla/evaluate`. Each active script runs in its owner's scope as its run-as user | none |
| `MachineStateChange` | never: no code path fires it ([10](#10-known-limitations-and-open-items)) | |

Every dry run adds `context_dry_run = true`. A telemetry trigger runs every active `TelemetryChange` script for every
ingested metric of a station: start such a script with a cheap filter on `context_metric` and return early.

Ingested telemetry does not run the scripts inside ingestion. Ingestion feeds the ring buffer ([4.8](#48-telemetry))
at once and puts the sample in a queue; two background workers, shared by all organisations, run the scripts shortly
after, still once per metric. While a script waits, newer samples may already be in the ring buffer, so
`telemetry.get_latest` can return a newer value than `context_value`. The queue holds 1,024 samples: when the scripts
fall that far behind (a slow or looping script holds a worker for its whole time budget), the runs of further samples
are dropped and counted, and the backend logs a warning. Their points still reach the ring buffer. A trigger run
writes the script's last-execution fields when its outcome (success, error text) changes and otherwise at most every
30 seconds. `POST /api/v1/lua/telemetry/evaluate` is not queued: it runs the scripts and answers with their results.

### 4.2 What a run returns

A run's result (`LuaExecutionResult`, the answer of the run endpoints) is `{ success, returnValue, output, error,
duration, logs, dryRun, recordedWrites, droppedWrites }`:

* `returnValue`: the chunk's return value converted to JSON data (tables become objects or arrays, at most 10,000
  values, nesting 32, cycles cut; functions become `"<function>"`). A table with only keys 1..n is an array.
* `output` / `logs`: the `print` lines (arguments joined with a tab), at most 500 lines and 100,000 characters, then
  `[output truncated]`; followed by up to 20 distinct `[access] ...` lines for writes the run's access refused (dry runs
  included).
* `error`: `Lua error: <message with line>` for a script error (`error('...')`, calling nil), `Script execution timed
  out after exceeding 5.0s limit.`, `Script exceeded the memory allocation budget of 128 MB.`, `Script exceeded the
  maximum nested callback depth of 8.`, `Lua error: stack overflow (recursion too deep).`, `Run refused: ...` (the
  run-as user may not run it, [4.3](#43-identity-scope-rights-and-access-requests)) `Script exceeded the maximum call nesting depth.`, `Script execution was cancelled.`, the refusal of a script
  longer than 65,536 characters or of precompiled bytecode, or `Execution error: <message>` (a
  host refusal such as a refused `tickets.create`, or a write outside the owner's scope).

The script row keeps `lastExecutedAt`, `lastExecutionSuccess` and `lastExecutionError` of real runs (dry runs leave them).
A KPI script returns `{ kpi, station, value, unit, target, status, details }`, which the scripts page renders as a KPI
card ([8.7](#87-kpi-scrap-rate-of-a-station)).

### 4.3 Identity, scope, rights and access requests

* **Run-as user.** A script runs as its last editor (`runAsUserId`, set by the server on every save by a signed-in
  account, never taken from a request); a schedule's runs as the schedule's last editor; seeded scripts as the built-in
  system user `system:lua` (rights: `RemoteExecution`, `PlantWideAccess`, `MaintenanceOperations`). The user is
  resolved when the run starts: a deleted or suspended user, a role without `RemoteExecution`, or a user who left the
  script's organisation (a global script needs plant-wide access) fails the run with `Run refused: ...`. Trigger runs
  reuse a resolved user for up to 15 s. A script without a run-as user (saved before identities existed, or by a caller
  without an account) runs restricted: machine-group writes only on groups without an organisation, other writes as
  before.
* **Scope.** Trigger runs without a calling user (ingestion) and scheduled runs execute in the script owner's scope:
  they read the owner's rows and shared rows (a global script: every organisation) and write only rows of that scope;
  a trigger run started by an organisation user's request runs in that user's organisation. Manual runs
  (`scripts/{id}/run`, dry or real), test runs (`lua/execute`) and UI actions run in the calling user's scope; when the
  caller belongs to an organisation the run also writes only that organisation's rows, whatever the script's owner and
  its run-as user's rights (security review r9 D-2: a global script runs as a plant-wide user, and a tenant's UI action
  must not use that to change shared rows). Only a platform administrator's run writes rows of any scope. A write the
  run's access checks see outside the write scope (`machines.update_status` / `set_property`, `tickets.update_status` /
  `escalate`, personnel-group members, machine-group members of a script with a run-as user, task writes) is refused like
  a missing right: it answers `false` (`nil` for tasks), the run goes on and its output carries an `[access]` note
  (`... outside this run's write scope`); a dry run records it as failing. Any other write outside the scope
  (`tickets.create` in another scope, machine-group writes of a script without a run-as user) ends the run
  (`Execution error: ... outside the write scope ...`). `POST /api/v1/lua/telemetry/evaluate` by an organisation user
  takes samples only of its own organisation's stations (a shared station's buffer is read by global scripts).
* **Rights per write**, the same the REST API asks for the same write, in the row's organisation:

  | Right | Needed by | REST policy |
  | --- | --- | --- |
  | `machines.write` | `machines.update_status`, `machines.set_property` | `EndpointConfigManagement` |
  | `machine_groups.write` | `groupings.add_member` / `remove_member` on machine groups | `EndpointConfigManagement` (groups without organisation: `EngineeringAdministration` too) |
  | `personnel_groups.write` | `groupings.add_member` / `remove_member` on personnel groups | `DelegationManagement` |
  | `tickets.write` | `tickets.create`, `update_status`, `escalate`, `trigger_preventive_maintenance`, `create_from_analytics` | `MaintenanceOperations` |
  | `tasks.write` | `tasks.create`, `update`, `move`, `assign`, `link`, `block`, `unblock`, `comment` | `MaintenanceOperations` |

  A refused write answers `false` / `nil` (`tickets.create`: ends the run) and adds `[access] <right> refused for ...:
  run-as user '<name>' (role <role>) lacks it and the script has no grant. File an access request.` to the output.
* **Access requests.** When the run-as user lacks a right, an engineer files a request for the script
  (`POST /api/v1/lua/scripts/{id}/access-requests { right, reason }`, scripts page "Request access"); a manager of the script's
  organisation or a platform administrator approves it; the approver must hold the right in that scope and may be
  neither the requester nor the script's run-as user. The grant applies to writes in the script's own scope, for the
  exact source it was approved for (SHA-256): saving other code invalidates it. Endpoints and states:
  [API Reference 1.14](API_REFERENCE.md#114-lua-automation-apiv1lua).
* **Schedule targets.** A scheduled run whose schedule names target stations or machine groups is **confined**: it sees
  only those stations (and the members of the target groups) and their tickets: other stations and their tickets read
  as unknown (`nil`, left out of lists), and writes to them or to groups other than the targets answer `false` with an
  `[access] ... outside the schedule's targets` line (`tickets.create` ends the run). Group reads (`groupings.*`, so
  `get_members` can name stations outside the targets), `tickets.escalation` and the task board are not confined.

### 4.4 Schedules and run history

A script with the trigger `Scheduled` gets one schedule: a 5-field cron expression (Cronos; `@hourly`, `@daily`,
`@weekly`, `@monthly`, `@yearly`) in an IANA time zone (default: the organisation's zone, else
`Lua:Scheduling:DefaultTimeZone`, UTC), or a fixed interval of at least 60 s aligned to the window start or the Unix
epoch; an optional window; a time limit of 1 to 300 s (default 30); a missed-run policy (`Skip`: one `Skipped` run;
`RunOnce`: one `CatchUp` run); targets. Cron follows local time across DST changes. A due schedule is claimed with a
lease, so several backend instances never run an occurrence twice and runs of one script never overlap. Every run is
recorded in `lua_script_runs`: trigger, occurrence, status (`Succeeded`, `Failed`, `TimedOut`, `Skipped`), duration,
output (8,000 characters), error (4,000), writes applied, run-as user; kept 200 per script and 30 days, announced with
the SignalR event `LuaScriptRunFinished`. REST, payloads and the runner's semantics:
[API Reference 1.14, "Scheduled scripts"](API_REFERENCE.md#114-lua-automation-apiv1lua).

### 4.5 Reading the function tables

Each section lists every function of one global. Columns: **Function** (signature, optional arguments in brackets),
**Arguments** (types, defaults), **Returns**, **nil / false when** (refusals; see [3.2](#32-refusals-nil-false-empty-and-nil-reason-on-the-agent)),
**Right** (the write right, [4.3](#43-identity-scope-rights-and-access-requests); "read" = visible rows only) and
**Dry run** (the recorded operation, or "-" for a read). Record shapes follow each table.

### 4.6 `machines`

| Function | Arguments | Returns | nil / false when | Right | Dry run |
| --- | --- | --- | --- | --- | --- |
| `machines.get(id)` | `id`: id, custom identifier or name | machine record | unknown, not visible, outside a confined run's targets | read | - |
| `machines.list([filter])` | `filter.status` (exact, e.g. `'active'`), `filter.machine_type` (alias `machineType`, exact), `filter.line_group_id` (alias `groupId`: a GUID matches the line or sub-line group, other text the machine's `group_id`) | array of machine records, ordered by name, at most 1,000 | empty array | read | - |
| `machines.is_operational(id)` | `id` as `get` | `true` when `status` is `active` or `operational_state` is `Running` (case-insensitive) | `false` for unknown | read | - |
| `machines.get_property(id, key)` | `key`: custom field name | the stored value (string, number, boolean or table) | `nil`: unknown machine or key | read | - |
| `machines.set_property(id, key, value)` | `key` 1 to 64 characters; `value` any data value (tables cut to 256 values), at most 8,192 JSON characters | `true` | `false`: unknown machine, key empty or too long, value too large, 100 fields already and `key` is new, refused | `machines.write` | `machines.set_property` |
| `machines.update_status(id, status[, reason])` | `status`: text, stored as both `status` and `operational_state` (not validated); `reason`: stored as the decommission reason when `status` is `decommissioned` | `true` | `false`: unknown, refused | `machines.write` | `machines.update_status` |

**Machine record**: `{ id, name, display_name, custom_identifier, machine_type, status, operational_state, criticality,
spoc, spoc_user_id, owner, group_id, cell_type, technologies }`; `display_name` falls back to `name`; `machine_type`,
`spoc`, `spoc_user_id`, `owner`, `group_id`, `cell_type` are `''` when not set; `criticality` e.g. `Tier2_Major`;
`technologies` an array of strings. Custom fields set by scripts live in the machine's metadata under `luaCustomFields`
(at most 100 per machine).

```lua
for _, m in ipairs(machines.list({ status = 'active', machine_type = 'Milling' })) do
  local hours = machines.get_property(m.id, 'spindle_hours_at_last_overhaul')
  print(m.custom_identifier .. ': ' .. tostring(hours))
end
```

### 4.7 `groupings`

Group types: `'machine'` (machine groups; the default when the type is nil or `''`) and `'user'` (alias `'personnel'`:
personnel groups). Any other type has no store: lists are empty, reads `nil`, writes `false`.

| Function | Arguments | Returns | nil / false when | Right | Dry run |
| --- | --- | --- | --- | --- | --- |
| `groupings.get(id[, group_type])` | `id`: id or name | machine group: `{ id, name, description, color, parent_id, group_type = 'machine' }` (`''` when not set); personnel group: `{ id, name, description, group_type = 'user' }` | `nil`: unknown, other type | read | - |
| `groupings.list([group_type])` | | machine groups: array of `{ id, name, group_type }` (all of them); personnel groups: `{ id, name, description, group_type }` by name, at most 1,000 | empty array | read | - |
| `groupings.get_members(group_id[, group_type])` | | array of member ids: for a machine group the machines placed in it by the hierarchy (line, sub-line, project or business-unit group) and its explicit members, without duplicates (at most 1,000 of each); for a personnel group the user ids | empty array | read | - |
| `groupings.is_member(group_id, member_id[, group_type])` | `member_id`: a machine id, custom identifier or name; a user id | boolean | `false` | read | - |
| `groupings.add_member(group_id, member_id[, group_type])` | as `is_member` (user id at most 128 characters) | `true` (also when the user was already a member) | `false`: unknown group or machine, refused | `machine_groups.write` / `personnel_groups.write` | `groupings.add_member` |
| `groupings.remove_member(group_id, member_id[, group_type])` | as `is_member` | `true` | `false`: not a member, unknown, refused | as `add_member` | `groupings.remove_member` |
| `groupings.define_rule(name, group_type, predicate)` | `predicate`: `function(m) return <boolean> end`; `group_type` nil = `'machine'` | `true` (a name may be redefined) | `false`: empty name, no function, 100 rules already | - | - (lives in this run only) |
| `groupings.evaluate_rule(name)` | | array of the ids of the visible machines (at most 1,000) for which the predicate returned `true` (the result is read as a boolean: return `true` / `false`, not a string or table); the predicate gets `{ id, name, status, machine_type }` | empty array: unknown rule, or a rule whose type is not `'machine'`. A predicate that raises a Lua error counts as no match | read | - |

Machine-group writes with a run-as user follow the REST rule (`machine_groups.write` in the group's organisation); a
script without a run-as user changes only groups without an organisation; a confined scheduled run only its target
groups. Adding a machine writes both member stores, like the REST API.

```lua
groupings.define_rule('milling_or_welding', 'machine', function(m)
  return m.machine_type == 'Milling' or m.machine_type == 'Welding'
end)
local ids = groupings.evaluate_rule('milling_or_welding')
local responders = groupings.get_members('Tier-1 responders', 'user')
return { stations = #ids, responders = #responders }
```

### 4.8 `telemetry`

The server's telemetry functions read a **process-local ring buffer**: the newest 200 points per station and metric
(at most 200 metrics per station, 10,000 stations), fed by the backend's station telemetry ingestion (every numeric
metric, before the `TelemetryChange` scripts are queued), by `POST /api/v1/lua/telemetry/evaluate` and by `telemetry.emit`.
It is not the stored minute history: it starts empty after a restart and each backend instance has its own. The buffer
is keyed by the **machine id**; `machine_id` may be the id, the custom identifier or the name of a station, which is
resolved to its id after the visibility check, so `telemetry.get_latest('L01-CNC-01', 'temperature')` reads the series
ingestion wrote. A run in an organisation's scope (or a confined scheduled run) reads and writes only series of machines
it can see; an unscoped run may also use a key that names no known station (a series only scripts write).

| Function | Arguments | Returns | nil / false when | Right | Dry run |
| --- | --- | --- | --- | --- | --- |
| `telemetry.get_latest(machine_id, metric)` | | the newest value (number) | `nil`: no point, machine not visible | read | - |
| `telemetry.get_history(machine_id, metric[, count])` | `count`: left out, nil, 0 or less = 20, at most 1,000; the buffer holds 200 | array of `{ value, timestamp }`, **oldest first** (the newest is `h[#h]`) | empty array | read | - |
| `telemetry.emit(machine_id, metric, value[, metadata])` | `machine_id`, `metric` at most 128 characters; `metadata` is accepted and not stored | `true` | `false`: empty `machine_id` or `metric`. Answers `true` also when the point is dropped (machine not visible, too long, buffer full) | none | `telemetry.emit` |
| `telemetry.moving_average(values[, window])` | `values`: array of numbers or of `{ value = n }` (as `get_history` returns); `window` left out, nil, 0 or less = all | the mean of the numbers among the last `window` entries | `nil`: empty array or no number in the window | - | - |
| `telemetry.detect_spike(current, history[, sensitivity])` | `history` as `values` above; `sensitivity` in standard deviations, left out, nil, 0 or less = 2.5 | `{ is_spike, deviation, mean, std_dev }`: `deviation` = distance of `current` from the mean of `history` in (population) standard deviations, 0 when the standard deviation is 0.0001 or less (a flat history never spikes); `is_spike` when it reaches `sensitivity`. Fewer than 3 numbers: `{ is_spike = false, deviation = 0, mean = current }` (no `std_dev`) | - | - | - |
| `telemetry.on_change(metric, handler)` | `handler(event)`; `metric` `'*'` = runs for every metric, after the metric's own handlers | `true` | `false`: empty metric, no function, 100 handlers already | - | - (this run only) |
| `telemetry.process_change(machine_id, metric, old_value, new_value)` | | the event `{ machine_id, metric, old_value, new_value, delta, timestamp }` after calling the handlers of `metric`, then those of `'*'` (as `events.trigger`); a handler's Lua error is skipped | `nil`: no handler for `metric` or `'*'` | - | - |

`telemetry.emit` puts a point into the buffer only: Lua reads on the same backend instance see it; dashboards, the minute
history, alert rules and `TelemetryChange` scripts do not. `on_change` handlers are not called by the telemetry trigger:
the script calls `process_change` itself. The helpers `moving_average` and `detect_spike` exist with the same name and
result on the agent ([LUA_AGENT_API.md 4.7](LUA_AGENT_API.md#47-telemetry)).

```lua
local id = context_machine_id
local history = telemetry.get_history(id, 'spindle_vibration', 30)
if #history < 10 then return 'not enough data' end
local current = history[#history].value
local spike = telemetry.detect_spike(current, history, 3.0)
return { current = current, avg10 = telemetry.moving_average(history, 10), spike = spike.is_spike }
```

### 4.9 `tickets`

| Function | Arguments | Returns | nil / false when | Right | Dry run |
| --- | --- | --- | --- | --- | --- |
| `tickets.get(id)` | `id`: the ticket id (GUID) | ticket record | `nil`: not a GUID, unknown, not visible, outside a confined run's targets | read | - |
| `tickets.list([filter])` | `filter.status` (exact: `Open`, `InProgress`, `Pending`, `Resolved`, `Closed`), `filter.machine_id` (alias `machineId`; id, custom identifier or name; unknown = empty list), `filter.priority` (exact: `Low`, `Medium`, `High`, `Critical`), `filter.is_escalated` (boolean) | array of ticket records, newest first, at most 1,000 | empty array | read | - |
| `tickets.create(opts)` | `title` (default `Automated Maintenance Ticket`), `description` (default `Automated ticket generated via Lua rule. Alarm: <alarm_code or N/A>`), `machine_id` (alias `machineId`; a GUID is stored as given, a custom identifier or name that does not resolve leaves the ticket without a machine), `priority` (default `Medium`), `issue_type` (default `Maintenance`), `is_line_stop` (default false), `alarm_code`, `error_number`, `catalog_version` (numbers: the reported error and catalog revision, resolved like every ticket's), `assigned_to` (default `Unassigned`; otherwise a user id, name or e-mail of a member of the ticket's organisation, the rule of `POST /api/v1/tickets`); `sla_hours` raises (the due time follows the priority) | the new ticket record: status `Open`, originator `MachineAutomatic`, organisation = the run's scope | `nil` when `opts` is nil. **Raises** (the run fails) when refused: no `tickets.write`, a confined run and the machine is not a target, or an `assigned_to` who is not a user of the ticket's organisation | `tickets.write` | `tickets.create` |
| `tickets.update_status(id, status[, notes])` | `status`: one of `Open`, `InProgress`, `Pending`, `Resolved`, `Closed` (any case, stored in that spelling), the rule of `PATCH /api/v1/tickets/{id}/status` (a script may set `Resolved` directly; a person resolves with a closing note); the change is recorded in the ticket's history with the run-as user (`LuaAutomation` without one); with `Resolved` or `Closed`, `notes` become the ticket's closing note as free text only (structured fields empty, source `Manual`) unless it has a note already, otherwise (and for the other statuses) they are appended to the description as `[Status Updated to <status>]: <notes>`; a script status change never acknowledges an escalation; `Closed` / `Resolved` set the resolution time, `InProgress` the start and reaction time; open boards get `StatusChanged` and `TicketUpdated` as for the REST route | `true` | `false`: not a GUID, `status` not a ticket status, unknown, outside targets, refused, and `Closed` while blocking linked tasks are open (closure gate) | `tickets.write` | `tickets.update_status` |
| `tickets.escalate(id, reason[, escalated_by[, target]])` | `escalated_by` default `LuaAutomation`; `target` nil = one matrix level up, `DedicatedEngineer` / `Management` = that level, other text = an external target; history source `Lua`; open boards get `TicketUpdated` as for `POST /api/v1/tickets/{id}/escalate` | `true` | `false`: not a GUID, `reason` nil or blank, unknown, refused, the escalation service refused; outside the targets of a confined run | `tickets.write` | `tickets.escalate` |
| `tickets.escalation(id)` | | escalation state (below) | `nil`: not a GUID, unknown, not visible | read | - |
| `tickets.check_sla(id[, max_hours])` | `max_hours` greater than 0 overrides; left out, nil or 0 = by priority: Critical 2, High 4, Medium 8, Low 24, other 8 hours | `{ is_breached, elapsed_minutes, remaining_minutes, allowed_hours, priority, status }`: minutes since creation, rounded to 0.1; `is_breached` is false for `Resolved` / `Closed` | for an unknown ticket `{ is_breached = false, elapsed_minutes = 0, remaining_minutes = 0 }` without `allowed_hours` (test `allowed_hours` to tell) | read | - |
| `tickets.trigger_preventive_maintenance(machine_id, reason[, opts])` | `opts.title` (default `[SLA-PM] Preventive Maintenance: <reason>`), `opts.priority` (default `Medium`), `opts.assigned_group` (alias `assigned_to`: a user of the organisation, as for `create`; default unassigned) | a ticket as `create` with the description `Preventive maintenance triggered via SLA rule. Reason: <reason>` | as `create` | `tickets.write` | `tickets.create` |
| `tickets.create_from_analytics(data)` | `machine_id`, `anomaly_type` (default `Anomaly Detected`), `confidence` (default 0.85), `recommended_action` (default `Inspect component`), `severity` (default `High`, becomes the priority) | a ticket `[ANALYTICS] <anomaly_type> on <machine_id>` whose description states the confidence in percent and the recommended action | `nil` when `data` is nil; raises as `create` | `tickets.write` | `tickets.create` |

**Ticket record**: `{ id, ticket_number, title, description, status, priority, issue_type, is_line_stop, is_escalated,
escalation_reason, alarm_code, error_resolution, error_definition_id, error_definition_version, assigned_to, machine_id,
created_at, sla_due_at, sla_hours }`; strings are `''` when not set, `error_definition_version` is nil without one.
`sla_due_at` is the stored resolution due time (ISO 8601: creation time plus the target of the ticket's priority in the
SLA policy, set by the backend on create and on a priority change) and `sla_hours` that window in hours; both are nil
for a ticket without a due time (stored before due times existed, or created in a dry run). A script cannot choose the
due time: `sla_hours` in the options of `create` / `trigger_preventive_maintenance` raises an error.
`tickets.check_sla` applies its own hours by priority (above), not the SLA policy.

**Escalation state** (`tickets.escalation`): `{ ticket_id, is_escalated, level, level_name, level_reached_at, target,
handover, source, row, resolved, suspended, matrix_version, next, ladder, history }`. `next` is
`{ level, name, due_at, target, minutes_until_due }` or nil at the top of the ladder; each `ladder` step
`{ level, name, enabled, threshold_minutes, due_at, reached, reached_at, current, target, handover }`; each `history`
entry `{ action, source, level, level_name, target, handover, reason, actor, threshold_minutes, at }`. Model:
[Escalation matrix guide](../guide/ESCALATION_MATRIX.md); REST: [API Reference 1.17](API_REFERENCE.md#117-escalation-matrix-and-ticket-escalations-apiv1escalations).

```lua
-- One ticket per alarm: look for an unresolved one first (idempotent creation)
local function open_ticket_for(machine_id, alarm)
  for _, t in ipairs(tickets.list({ machine_id = machine_id })) do
    if t.alarm_code == alarm and t.status ~= 'Resolved' and t.status ~= 'Closed' then return t end
  end
  return nil
end
local t = open_ticket_for(context_machine_id, 'ALM-VIB-092') or tickets.create({
  title = 'Spindle vibration above limit', machine_id = context_machine_id,
  priority = 'High', alarm_code = 'ALM-VIB-092' })
local sla = tickets.check_sla(t.id, 0)
print(t.ticket_number .. ': ' .. sla.remaining_minutes .. ' min left')
```

### 4.10 `escalation`

| Function | Arguments | Returns | nil / false when | Right | Dry run |
| --- | --- | --- | --- | --- | --- |
| `escalation.matrix()` | | the escalation matrix in force for the script's scope (an organisation's own, else the inherited platform default) | never nil | read | - |

**Matrix**: `{ version, inherited, suspend_while_pending, levels, rows }`. `levels` is an array of
`{ level, id, name, description }`; `rows` is keyed by the row key (e.g. `rows.Critical`, `rows.LineStop`), each
`{ key, enabled, cells }` with `cells[level] = { level, enabled, threshold_minutes, target_kind, target_value,
target_label, handover }`. A level without a cell leaves a hole in `cells`: iterate with `for i = 1, #m.levels` and
test `cells[i]`, not with `ipairs`.

```lua
local m = escalation.matrix()
local row = m.rows.Critical
for i = 1, #m.levels do
  local c = row and row.cells[i]
  if c and c.enabled then print(m.levels[i].name .. ' after ' .. c.threshold_minutes .. ' min: ' .. c.target_label) end
end
```

### 4.11 `tasks`

The built-in task board and the links between tickets and tasks (board tasks, Jira issues, generic tracker issues).
The backend wires it to the same service as the REST API, so a move to Done updates linked tickets and auto-closes a
Resolved ticket exactly like the board, and every change is announced as `TaskBoardChanged`. Tasks and tickets of
other organisations are invisible. Writes need `tasks.write` in the run's scope and record their dry-run operation.
Scales: status `ToDo`, `InProgress`, `Done`; priority (urgency) `Low`, `Medium`, `High`, `Critical`; severity (impact)
`Minor`, `Moderate`, `Major`, `Critical`; all case-insensitive on input.

| Function | Arguments | Returns | nil / false when | Right | Dry run |
| --- | --- | --- | --- | --- | --- |
| `tasks.list([filter])` | `status`, `priority`, `severity` (scales above), `assignee` (display text), `assignee_user_id`, `ticket_id` (id or number), `linked` (boolean), `blocked` (boolean: with / without an open blocker), `mentions` (`'kind:id'`, e.g. `'machine:<id>'`), `text`, `sort` (`manual` default, `priority`, `severity`, `status` / `state`, `due`, `created`, `key`, `title`), `desc` (boolean; default: the key's natural direction), `limit` (1 to 1,000) | array of task records. Ties: `priority` / `severity` / `status` sorts fall back to the other ranks and the due date, `due` to the priority, `manual` is column then board order; always creation last | empty array: a value outside a scale, an unknown sort, a malformed `mentions`, a ticket number without links | read | - |
| `tasks.get(id_or_key)` | | task record | `nil`: unknown, not visible | read | - |
| `tasks.create(opts)` | `title` (required), `description`, `priority` (default `Medium`, or the ticket's), `severity` (default `Moderate`; `Critical` for a line-stop ticket), `assignee`, `due_at` (ISO or Unix seconds), `status` (default `ToDo`), `ticket_id` (id or number: links the task, which then belongs to the ticket's organisation), `blocks_closure` (default true) | the new task record; mentions in `description` are resolved | `nil`: no title, a bad date, unknown ticket, a value outside a scale, refused | `tasks.write` | `tasks.create` |
| `tasks.update(id_or_key, fields)` | fields as `create` without `ticket_id`; `assignee = false` or `''` unassigns; `due_at = false` or `''` clears; a new `description` rewrites its mentions | the changed task | `nil`: unknown, bad value, a move to Done while a blocker is open, refused | `tasks.write` | `tasks.update` |
| `tasks.move(id_or_key, status)` | | the moved task (end of the new column) | `nil`: unknown status or task, `Done` while a blocker is not Done, refused | `tasks.write` | `tasks.move` |
| `tasks.assign(id_or_key[, assignee])` | `assignee`: a user id or e-mail of a member of the task's organisation is stored as that user (`assignee_user_id` set), other text as free text; nil or `''` unassigns | the task | `nil`: unknown, refused | `tasks.write` | `tasks.update` |
| `tasks.links(ticket)` | `ticket`: id or number | array of link records of the ticket (board tasks, Jira, generic trackers) | `nil`: unknown ticket | read | - |
| `tasks.link(ticket, task[, opts])` | `opts.blocks_closure` default true | the new link record | `nil`: unknown ticket or task, another organisation, already linked, refused | `tasks.write` | `tasks.link` |
| `tasks.block(id, blocker)` | ids or keys: `id` waits for `blocker` | the blocked task | `nil`: unknown, the task itself, another organisation, already there, a cycle, 100 blockers already, refused | `tasks.write` | `tasks.block` (a refusal records `refusal` = `Self`, `OtherOrganization`, `Duplicate` or `Cycle`) |
| `tasks.unblock(id, blocker)` | | the task without that blocker | `nil`: the dependency did not exist, refused | `tasks.write` | `tasks.unblock` |
| `tasks.blockers(id)` | | array of the tasks `id` waits for (Done ones included) as task refs | `nil`: unknown task | read | - |
| `tasks.comment(id, body)` | `body` 1 to 10,000 characters; mentions are resolved | comment record; the author is `Lua script` (`Lua script (<run-as user>)` with a run-as user) | `nil`: unknown task, empty or too long, refused | `tasks.write` | `tasks.comment` |
| `tasks.comments(id)` | | array of comment records, oldest first | `nil`: unknown task | read | - |
| `tasks.mention(kind, id[, label])` | `kind`: `user`, `ticket`, `machine` (alias `station`), `part`, `task`, `client`, `machine-group`, `personnel-group` (and the REST aliases); `id`: the target's id (a GUID; the user id for users), not a key | the token `@[label](kind:id)` for a description or comment; without `label` the target's name is looked up (with a label nothing is checked: the server resolves the token when the text is saved) | `nil`: an unknown kind or an id that is not well-formed; without `label` also an unknown or invisible target, a target of another organisation (a script without organisation resolves only targets without one) | read | - |
| `tasks.overview([opts])` | `scope`: `organization` (default), `mine`, `team` (need a run-as user, in a dry run too; nil for the system user and scripts without a run-as user); `group_by`: `assignee` (default), `personnel_group`, `status`; `due_soon_days` 1 to 90 (default 3); `open_tasks` per group 0 to 100 (default 10) | overview (below), as REST `GET /api/v1/tasks/overview` | `nil`: unknown value, `mine` / `team` without a person | read | - |

**Task record**: `{ id, key, title, description, status, priority, priority_rank (1-4), severity, severity_rank (1-4),
assignee, assignee_user_id, due_at, is_overdue, sort_order, created_by, created_at, updated_at, completed_at, url,
tickets, blocked_by, blocks, is_blocked, mentions, comment_count }`. `assignee`, `assignee_user_id`, `due_at`,
`completed_at` are nil when not set; `is_overdue` is false for Done tasks; `url` is the board link
(`/dashboard/tasks?task=<key>`); `tickets` is an array of `{ id, number, title, status, blocks_closure }`; `blocked_by`
and `blocks` are arrays of **task refs** `{ id, key, title, status, assignee, is_done }`; `mentions` an array of
`{ kind, id, label, url }` (`url` nil except for tasks).

**Link record**: `{ id, ticket_id, provider, key, external_id, title, status, status_category, is_done, assignee, url,
blocks_closure, last_synced_at, last_sync_error }`.

**Comment record**: `{ id, task_id, author, author_user_id, body, created_at, edited_at, mentions }`.

**Overview**: `{ scope, group_by, generated_at, due_soon_days, truncated, people, totals, groups }`; `people` is an array
of `{ user_id, name }` (whose tasks `mine` / `team` count), `totals` and each group's `counts` are
`{ total, to_do, in_progress, done, open, overdue, due_soon, blocked, unassigned }`, each group is
`{ key, label, counts, open_tasks, open_tasks_truncated }` with `open_tasks` entries `{ id, key, title, status, priority,
severity, assignee, assignee_user_id, due_at, is_overdue, is_due_soon, is_blocked }`. The team rule, the grouping keys
and the mention grammar: [API Reference 1.16](API_REFERENCE.md#116-task-tracking-linked-tasks-task-board-tracker-connections).

No notification reaches a mentioned user or a new assignee: Heimdall has no per-user notification channel yet
([10](#10-known-limitations-and-open-items)).

```lua
-- The spare part has to arrive before the repair can be closed
local repair = tasks.create({ title = 'Replace spindle bearing', severity = 'Major', ticket_id = ticket_id })
local order = tasks.create({ title = 'Order spindle bearing', priority = 'High' })
if repair and order then
  tasks.block(repair.id, order.id)
  tasks.comment(repair.id, 'Waiting for ' .. (tasks.mention('task', order.id) or order.key))
end
```

### 4.12 `events`

A script-internal event bus: listeners live only for the run (nothing is delivered to other scripts or later runs).

| Function | Arguments | Returns | nil / false when | Right | Dry run |
| --- | --- | --- | --- | --- | --- |
| `events.on(name, handler)` | `handler(payload)`; `name` `'*'` receives every event | `true` | `false`: empty name, no function, 100 listeners already | - | - |
| `events.trigger(name[, payload])` | `payload`: a table, passed to every handler as is | the number of handlers that ran without a Lua error (those of `name` and of `'*'`) | `0`: empty name or no handler | - | - |

```lua
events.on('overheat', function(p) print('overheat on ' .. p.station .. ': ' .. p.value) end)
events.trigger('overheat', { station = 'L01-CNC-01', value = 82.5 })
```

### 4.13 `ui`

UI extensions add action buttons, badges and banners to the web app without changing it ("UI is extended, never
replaced"). A script with the trigger `UiExtension` declares them; the backend runs it **dry** to collect the
declarations when it is saved and when the registry is first built after a start, and keeps them in memory (extension
ids are per organisation, compared without case: two organisations may use the same id, and a caller reaches its own
organisation's extension under an id first, then the global one; a platform administrator reaches the global one, or
the single organisation's extension when no global one has the id). Clicking an action button runs
`POST /api/v1/lua/ui-extensions/{id}/invoke` (`MaintenanceOperations`): the backend runs the whole owning script again
as its run-as user to rebuild the handler, with the **top level's writes recorded and dropped** (as when the script is
registered), and then calls the handler with the request's context; only the **handler's writes are applied**. Keep
writes inside handlers: a top-level write never takes effect, and its reads run on every click. An extension with a `client_script` property
runs that script in the browser instead ([5](#5-browser-client-scripts)).

| Function | Arguments | Returns | nil / false when | Right | Dry run |
| --- | --- | --- | --- | --- | --- |
| `ui.register_action(def)` | `id` (1 to 64 of `[A-Za-z0-9_.:-]`; default random), `title` (at most 200, default `Custom Action`), `description` (at most 1,000), `target` (default `machine`), `icon` (`i-<set>-<name>`, default `i-lucide-sparkles`), `color` (a lowercase colour name, optionally `-NNN`: `indigo`, `red-500`), `handler` (`function(ctx) ... end`), `props` | `true` | `false`: `def` nil, unknown `target`. Raises: unsafe id, more than 50 extensions | - | - |
| `ui.register_badge(def)` | `id`, `title` (default `Status`), `target` (default `machine`), `icon`, `color` (default `blue`), `props` | `true` | as above | - | - |
| `ui.register_banner(def)` | `id`, `message` (the text, at most 200; else `title`, else `Notice`), `level` (the colour, default `amber`; `color` is ignored), `target` (default `dashboard`), `icon`, `props` | `true` | as above | - | - |
| `ui.get_extensions([target])` | | array of `{ id, title, type, icon, color }` declared in this run for that zone (no target: the `machine` zone); `type` `ActionButton`, `Badge` or `BannerAlert` | empty array (also for an unknown target) | - | - |
| `ui.invoke_action(id[, ctx])` | | the return value of the handler `id` declared in this run | `nil`: unknown id or no handler | - | - |

**Targets** (zones) and where the web app shows them: `machine` / `machines` (`MachineDetails`: the station page and
the station workbench; context `{ machine_id }`), `ticket` / `tickets` (`TicketDetails`: the ticket page; context
`{ ticket_id, machine_id }`, the ticket reaches browser scripts as `ctx.ticket`), `telemetry` (`LiveTelemetry`: the
telemetry page; context `{ machine_id }` of the selected station, else empty), `dashboard` / `overview`
(`DashboardOverview`: the operations dashboard; empty context), `sidebar` / `nav` (`SidebarMenu`: the sidebar, hidden
while it is collapsed to icons; empty context). Any other target is refused: the `register_*` call answers `false` and
registers nothing. Action buttons of every zone are also commands of the launcher (context `{ source = 'launcher' }`).

**`props`**: at most 32 keys of plain data, returned as the extension's `properties`. `props.client_script` (a string)
makes the web app run that script in the browser sandbox. An invalid icon becomes the default; an invalid colour becomes none for an action, `blue` for a badge, `amber` for a banner.

**The handler** gets one table: the context the web app sends, `{ machine_id = <station id or custom identifier> }` on
the station page. Its return value is the action's result; the web app shows a returned string, or the `status` field of
a returned table, as the toast.

```lua
ui.register_action({
  id = 'acme.request_inspection', title = 'Request inspection', target = 'machine', icon = 'i-lucide-clipboard-check',
  handler = function(ctx)
    local m = ctx and machines.get(ctx.machine_id)
    if m == nil then return { status = 'No station' } end
    local t = tickets.create({ title = 'Inspection requested for ' .. m.display_name, machine_id = m.id, priority = 'Low' })
    return { status = 'Ticket ' .. t.ticket_number .. ' opened' }
  end
})
```

### 4.14 `print`, the standard library and context

`print(...)` writes one output line (arguments converted like `tostring`, joined with a tab). The standard library is
[the server column of section 2](#2-the-three-runtimes): `string` (with a bounded `string.rep`), `table` (sorting with
a comparator counts against the callback depth), `math` (including `math.random`), `bit32` and the base functions;
there are no metatables, coroutines, `pcall` or modules, so a script is one chunk with local functions. `error('text')`
ends the run with `Lua error: ...`. Context globals: [4.1](#41-triggers-and-context-variables).

---

## 5. Browser client scripts

A UI extension registered with `props = { client_script = [[ ... ]] }` runs that script in the viewer's browser: an
action button on click (instead of the server handler), a badge whenever it is shown. The runtime is wasmoon (Lua 5.4),
loaded with a dynamic import on the client only, the first time the editor or such an extension needs it (server
rendering and the initial bundle never contain it; without it the editor falls back to its lint rules and browser
scripts report the runtime as unavailable). Each run gets a fresh Lua state. Code:
`src/frontend/web/app/utils/lua/browser/sandbox.ts`.

| Global | Contents |
| --- | --- |
| `ctx.route` | `{ path, name, params, query }` of the page (strings; arrays reduced to their first value; at most 32 keys) |
| `ctx.zone` | the extension's zone, e.g. `MachineDetails` |
| `ctx.now` | the current time, ISO 8601 UTC |
| `ctx.station` | the station in view, when there is one: `id`, `name`, `displayName`, `customIdentifier`, `machineType`, `status`, `operationalState`, `criticality`, `location`, `lineName` (only the fields that are set; primitives only) |
| `ctx.ticket` | the ticket in view, when there is one: `id`, `ticketNumber`, `title`, `status`, `priority`, `machineId`, `stationName`, `assignedTo`, `isEscalated`, `createdAt`, `dueAt`, `slaDeadline` |
| `print(...)` | output lines (at most 100, each cut to 1,000 characters) |

| Function | Arguments | Returns | false / `''` when |
| --- | --- | --- | --- |
| `ui.toast(message[, level])` | `level`: `info` (default), `success`, `warning`, `error`; the message is cut to 300 characters | `true` | `false` after 3 toasts in the run |
| `ui.badge(label[, color])` | `color`: `gray`, `blue` (default), `green`, `amber`, `red`, `indigo`, `purple`; label cut to 60 characters | `true` | `false` after 8 badges in the run |
| `fmt.number(n[, decimals])` | `decimals` 0 to 6, default 0 | `n` with thousands separators (`en-US`) | `''` for a non-number |
| `fmt.percent(n[, decimals])` | default 1 decimal | `'42.5%'` | `''` |
| `fmt.duration(seconds)` | | the two largest units, e.g. `'2h 5m'`, `'45s'` | `''` |
| `fmt.datetime(iso)` | | `'2026-11-23 08:15'` (UTC) | `''` for an invalid date |
| `fmt.relative(iso)` | | `'in 5 minutes'`, `'2 hours ago'` | `''` |

**Return value**: a badge's client script returning `false` hides the badge, a string (or `{ label = '...' }`) replaces
its label; an action's returned string (or `{ status = '...' }`) is the toast text. `ui.badge` adds badges next to it.

**Limits**: 250 ms per run (checked every 1,000 instructions: one long `string.rep` / `table.concat` inside the memory
cap is not interrupted), 4 MiB of memory, the effects above. **Nothing else**: no network, no DOM, no storage, no server
API tables; JS values cross as plain copies, so a script cannot reach `window` or `fetch`. A client script that calls
`machines`, `tickets` ... is flagged by the lint and fails at run time: anything that needs plant data or writes is a
server handler. The scripts page's **Run in browser** runs the editor code in this sandbox with the test station as
`ctx.station`.

```lua
-- props.client_script of a badge on the station page: shows the state, hides itself for running stations
if ctx.station == nil then return false end
if ctx.station.operationalState == 'Running' then return false end
ui.badge('since ' .. fmt.datetime(ctx.now), 'gray')
return ctx.station.operationalState or 'unknown'
```

---

## 6. Agent Lua plugins

A Lua plugin is a signed plugin package whose manifest says `"runtimeType": "Lua"`; the agent runs its script in the
same MoonSharp sandbox as the backend and gives it the agent's native functions: PLC values (`plc`), telemetry and events
to the backend (`telemetry`, `events`), system metrics, its own persistent state (`kv`), files, HTTP, configuration and
secrets. Every privileged function is gated by a **capability** the manifest declares and the agent allows. The complete
API, entry points (`main` for command plugins; `on_start`, `on_tick`, `on_telemetry`, `on_action`, `on_stop` for
service plugins), budgets, status and a walk-through are in **[Lua API of the edge agent](LUA_AGENT_API.md)**; the
plugin model (manifest, lifecycle, supervision, security) is
[Agent plugins, section 7](../architecture/AGENT_PLUGINS.md#7-lua-plugins).

What differs from server scripts, in short:

| | Server script | Agent Lua plugin |
| --- | --- | --- |
| Refusals | `nil` / `false` | `nil, reason` |
| `telemetry.emit` | `(machine_id, metric, value[, metadata])`, into the backend's Lua buffer only | `(key, value[, meta])`: the agent is the machine; queued to the backend over MQTT as metric `Extension:<plugin id>:<key>`, stored as `dp.<key>` |
| `events` | `on` / `trigger`: in-run bus | `emit(level, message[, payload])`: an event to the backend |
| Same name and result | `telemetry.moving_average`, `telemetry.detect_spike` | the same (for arrays of numbers) |
| Clock | none | `time.now()`, `time.unix()`, `time.monotonic()` |
| JSON, files, HTTP, state | none | `json`, `fs`, `http`, `kv` |
| Modules | one chunk | `require('lib.x')` loads `lib/x.lua` of the package |
| Lifetime | one run per trigger | a service plugin lives until stopped; globals persist between handler calls |

The backend REST API keeps doing what it does for plugins: registration and countersigning (`POST /api/v1/plugin/signed`,
`/inspect`), pushing to agents, status in the inventory ([API Reference 6.2 and 6.3](API_REFERENCE.md#63-lua-plugins-and-the-plugin-status-contract)).

---

## 7. Plugin design guide

"Plugin" here means either a server-side extension (one or more scripts plus their trigger, schedule, UI extensions and
grants) or an agent Lua plugin (a signed package). Both are code that runs unattended with someone's rights: design
them like a small service.

### 7.1 A server-side extension

1. **Pick the trigger by the event, not by habit.** React to station data with `TelemetryChange`; anything periodic
   with `Scheduled` (its own cron or interval, targets and run history; `SlaPreventiveCheck` runs on the plant-wide SLA
   interval without targets or run history; not `MachineStateChange`, [10](#10-known-limitations-and-open-items));
   user-initiated work with a UI action; ad-hoc analysis with `Manual`.
2. **Split read from write.** A report script that only reads can be called by anyone with `RemoteExecution`, dry, and
   from BI over REST (`?dryRun=true`). A script that writes gets one clear purpose, a name that says what it changes and
   a comment header: trigger, effects, idempotency (the demo scripts in `seed_data/demo/lua/` follow this).
3. **Know who it runs as.** It runs as its last editor: the person who saves it vouches for it. If that person lacks a
   right the script needs, file an access request with a reason (10 to 2,000 characters) instead of having a more
   privileged person re-save it. Grants are bound to the exact source: a changed script needs a new approval.
4. **Narrow the blast radius.** Give a scheduled script targets when it is about specific stations: a confined run
   cannot touch anything else. Filter `TelemetryChange` runs on `context_metric` first: they run for every metric of
   every station.
5. **Make writes idempotent.** A trigger fires again; a schedule catches up. Look for the existing ticket (by machine
   and `alarm_code`) or task (by `text`, `ticket_id`) before creating one; move only what is not already in the target
   state; check the return value of every write (`if tasks.update(...) then`).
6. **UI extensions**: declarations at the top level, writes only inside handlers; stable, namespaced ids
   (`acme.request_inspection`); register for the station zone (the only one rendered today); prefer a `client_script`
   for anything that only formats what the page already shows.
7. **Test dry, then for real.** The editor's test run is dry: read `recordedWrites` and `wouldSucceed`, then use
   "Run for real" once. Read the run history of scheduled scripts (`[access]` lines say what was refused).

### 7.2 An agent Lua plugin

1. **Manifest**: `runtimeType: "Lua"`, `kind` `Service` (long-lived, event handlers) or `Command` (one run per
   `EXECUTE_PLUGIN`), a `.lua` entrypoint, `manifestSchemaVersion: 2`, a `configurationSchema` for everything a site
   changes (symbols, limits, URLs), and `lua` budgets. Format and fields:
   [LUA_AGENT_API.md 7](LUA_AGENT_API.md#7-writing-your-first-lua-plugin), [AGENT_PLUGINS.md 2](../architecture/AGENT_PLUGINS.md#2-manifest-schema-2).
2. **Least privilege**: declare only the capabilities the script calls (`plc.read` for PLC values and
   `on_telemetry`; `localapi` for `telemetry.emit` / `events.emit`; `network.loopback` rather than `network` for a local
   service; scoped `fs.read:<dir>` rather than anything wider, and tell the site to add the same scoped entry to the
   agent's `AllowedPluginCapabilities`, which a Lua file scope needs; `secret:<name>` per secret). `process` and `display` are
   refused for Lua plugins; `plc.write` allows writes only into the command inbox of the Heimdall bridge block of an ADS driver
   (see [agent 4.6](LUA_AGENT_API.md#46-plc)); ask for it only when the plugin sends commands. Use `agent.has(capability)` to degrade gracefully when an
   agent's policy does not allow an optional capability.
3. **Budgets**: `callBudgetMs` must cover the slowest handler including an `http.request` (whose timeout is capped by
   the time left); `tickIntervalMs` as slow as the use allows; `memoryMb` small. Any overrun kills the instance (a
   crash, restarted with back-off).
4. **Events, not polling**: react to changed PLC points in `on_telemetry(sample)` (checked every 500 ms, only changes
   are delivered) instead of reading every symbol in a fast `on_tick`; use `on_tick` for time-based work (aggregation,
   heartbeats) and keep it cheap.
5. **State**: Lua globals survive between handler calls of one instance; `kv` survives restarts, upgrades and rollbacks.
   `kv.set` writes the file synchronously: keep counters in variables and persist them now and then, or on change of a
   meaningful value. Use `kv` for dedup (the last alarm state, the last reported counter).
6. **Packaging and signing**: the package is `{ manifest, files }` with every `.lua` file as text; sign it with your
   user certificate, register it (the backend checks the manifest rules and countersigns), push it to agents, configure
   it per agent. Walk-through: [LUA_AGENT_API.md 7](LUA_AGENT_API.md#7-writing-your-first-lua-plugin).
7. **Rollout**: push to one agent first, watch its status, then widen. A new version replaces the old one in place;
   the agent can roll back to the previous version ([AGENT_PLUGINS.md 4](../architecture/AGENT_PLUGINS.md#4-lifecycle-versioning-rollback)).
8. **Observe**: `GET /api/plugins/{id}` on the agent (or the inventory component `plugin:<id>`) shows `extra.lua`:
   calls, errors, budget overruns, ticks, dropped samples / log lines, denied calls, the last error. Log with `log.*`
   (rate-limited); report state through an `on_action('status')` answer.
9. **Failure modes to design for**: a symbol not configured or with bad quality (`nil, reason`: skip, never substitute
   a value); the backend unreachable (telemetry and events queue in memory and the oldest are dropped first); the local
   service down (`http.request` answers `nil, reason`: count and retry on a later tick); a restart at any moment
   (`on_stop` gets at most 2 s and is skipped after an overrun); a rate limit hit (`nil, "rate limit: ..."`).

### 7.3 Reviewer checklist (countersigning a plugin, approving a grant)

* [ ] The manifest's capabilities are exactly the ones the code uses; no `network` where `network.loopback` does; file
  scopes as narrow as a directory the plugin owns, never a system directory (`/etc`, `/proc`, `C:\Windows`, ...): a Lua
  plugin writes there as root / SYSTEM, so `fs.write:/etc` is code execution on the host; no `plc.write`.
* [ ] Every value sent (`telemetry.emit`, `events.emit`, tickets) comes from a reading; missing data is skipped, never
  replaced by a default or an estimate.
* [ ] Every create is guarded against duplicates (existing ticket / task / `kv` dedup key); triggers and catch-up runs
  cannot multiply writes.
* [ ] Writes check their return value; refusals are logged or printed, not ignored.
* [ ] Handlers are bounded: no unbounded loops over unbounded lists, `http.request` with a `timeout_ms` within the call
  budget, `tickIntervalMs` justified.
* [ ] No secret is logged or printed (`agent.config` includes secret configuration values; `agent.secret` returns the
  secret).
* [ ] Server scripts: the top level of a UI extension script does not write; a scheduled script that is about specific
  stations has targets; the requested right is the narrowest that works and the reason says why.
* [ ] The script has a header comment: purpose, trigger / kind, effects, capabilities or rights, idempotency.
* [ ] Agent plugins: `configurationSchema` covers every site-specific value; defaults are safe.

### 7.4 Patterns and anti-patterns

| Do | Instead of |
| --- | --- |
| `on_telemetry(sample)` for "when this PLC value changes" | reading every symbol in a 100 ms `on_tick` |
| Look up an unresolved ticket by machine and `alarm_code` before `tickets.create` | creating a ticket on every trigger run |
| Remember the last state in `kv` (agent) or in a machine custom field (server) and act on edges | acting on every sample above a limit |
| `if v == nil then return end` when a reading is missing | `local v = plc.read(s) or 0` (an invented value) |
| `history[#history].value` for the newest point (`get_history` is oldest first) | `history[1].value` |
| `m.id` / `context_machine_id` for telemetry | `m.custom_identifier` for telemetry |
| `bit32.band(flags, 4) ~= 0` on server and agent | `flags & 4` (Lua 5.3+) |
| `string.format('%.1f', x)` for text | relying on `tostring` of floats (differs between runtimes) |
| Return a small result table, `print` the detail | returning a whole list of records |
| Scheduled scripts with targets for station-specific jobs | a global script that loops over every machine and writes |
| Writes only inside UI action handlers | writes at the top level of a `UiExtension` script (never applied) |

---

## 8. Cookbook

Complete scripts, each using only functions documented above. Server scripts follow the style of the tested samples
(`tests/backend/Heimdall.Backend.Tests/LuaSampleScripts.cs`, `seed_data/demo/lua/`).

### 8.1 SLA risk report

Trigger `Manual` (or `Scheduled`); read-only, so it can be run dry from BI (`POST /api/v1/lua/scripts/{id}/run?dryRun=true`).

```lua
-- SLA risk report: unresolved tickets past or near their SLA, with the next escalation step.
local AT_RISK_MINUTES = 120
local breached, at_risk = {}, {}

for _, status in ipairs({ 'Open', 'InProgress', 'Pending' }) do
  for _, t in ipairs(tickets.list({ status = status })) do
    local sla = tickets.check_sla(t.id, 0)
    if sla.allowed_hours ~= nil then
      local row = { number = t.ticket_number, title = t.title, priority = t.priority, remaining = sla.remaining_minutes }
      local e = tickets.escalation(t.id)
      if e and e.next then row.next_level = e.next.name; row.next_in = e.next.minutes_until_due end
      if sla.is_breached then breached[#breached + 1] = row
      elseif sla.remaining_minutes <= AT_RISK_MINUTES then at_risk[#at_risk + 1] = row end
    end
  end
end

table.sort(at_risk, function(a, b) return a.remaining < b.remaining end)
for _, r in ipairs(at_risk) do
  print(string.format('%s [%s] %s: %.0f min left%s', r.number, r.priority, r.title, r.remaining,
    r.next_level and (', next level ' .. r.next_level .. ' in ' .. string.format('%.0f', r.next_in) .. ' min') or ''))
end
return { breached = #breached, at_risk = #at_risk, most_urgent = at_risk[1] }
```

### 8.2 Threshold watchdog: one ticket per fault

Trigger `TelemetryChange`. Opens at most one ticket per station and alarm while an unresolved one exists.

```lua
-- Watchdog: protective glass temperature above its limit for 3 consecutive samples.
local RULES = {
  protective_glass_temp_c = { limit = 55.0, samples = 3, alarm = 'ALM-LSR-218', priority = 'High', label = 'Protective glass temperature' },
}
local rule = RULES[context_metric]
if rule == nil then return 'not watched' end            -- every metric of every station triggers this script

local id = context_machine_id
local h = telemetry.get_history(id, context_metric, rule.samples)
if #h < rule.samples then return 'not enough data' end
for i = 1, #h do
  if h[i].value <= rule.limit then return 'ok' end      -- not above the limit throughout
end

for _, t in ipairs(tickets.list({ machine_id = id })) do
  if t.alarm_code == rule.alarm and t.status ~= 'Resolved' and t.status ~= 'Closed' then
    return 'already open: ' .. t.ticket_number
  end
end

local m = machines.get(id)
local t = tickets.create({
  title = rule.label .. ' above ' .. rule.limit .. ' on ' .. (m and m.display_name or id),
  description = string.format('%d consecutive samples above %.1f (latest %.1f).', rule.samples, rule.limit, h[#h].value),
  machine_id = id, priority = rule.priority, alarm_code = rule.alarm, issue_type = 'Maintenance',
})
print('opened ' .. t.ticket_number)
return t.id
```

### 8.3 Overdue task escalation with blockers and mentions

Trigger `Scheduled` (e.g. hourly). Once a day per overdue task: raise its priority one level and comment who it is
waiting for. The dated marker in the comment makes the hourly runs idempotent.

```lua
-- Overdue escalation, at most once per task and day.
local RAISE = { Low = 'Medium', Medium = 'High', High = 'Critical' }
local stamp = context_scheduled_for or (tasks.overview({ open_tasks = 0 }) or {}).generated_at
local today = string.sub(stamp or '', 1, 10)                    -- 'YYYY-MM-DD'; the server has no clock
if today == '' then return 'no date' end
local marker = '[overdue ' .. today .. ']'
local handled = 0

local function marked_today(task_id)
  for _, c in ipairs(tasks.comments(task_id) or {}) do
    if string.find(c.body, marker, 1, true) then return true end   -- plain find: '[' is not a pattern here
  end
  return false
end

for _, t in ipairs(tasks.list({ sort = 'due', limit = 200 })) do
  if t.is_overdue and not marked_today(t.id) then
    local parts = { marker }
    local who = t.assignee_user_id and tasks.mention('user', t.assignee_user_id)
    if who then parts[#parts + 1] = who .. ':' end
    local next_priority = RAISE[t.priority]
    if next_priority and tasks.update(t.id, { priority = next_priority }) then
      parts[#parts + 1] = 'priority ' .. t.priority .. ' -> ' .. next_priority .. '.'
    end
    if t.is_blocked then
      local waiting = {}
      for _, b in ipairs(tasks.blockers(t.id) or {}) do
        if not b.is_done then waiting[#waiting + 1] = tasks.mention('task', b.id) or b.key end
      end
      parts[#parts + 1] = 'Waiting for ' .. table.concat(waiting, ', ') .. '.'
    end
    if tasks.comment(t.id, table.concat(parts, ' ')) then handled = handled + 1 end
  end
end
return 'overdue tasks handled: ' .. handled
```

The mention is stored and shown on the task; it does not notify the user ([10](#10-known-limitations-and-open-items)).

### 8.4 Shift handover summary

Trigger `Scheduled`, cron `45 5,13,21 * * *` in the plant's time zone (`PUT /api/v1/lua/scripts/{id}/schedule
{ "kind": "Cron", "cronExpression": "45 5,13,21 * * *", "timeZone": "Europe/Berlin", "missedRunPolicy": "Skip" }`).
The run history keeps the output for the next shift.

```lua
-- Shift handover: open work per person, the most pressing tasks, and the line stops.
local o = tasks.overview({ scope = 'organization', group_by = 'assignee', due_soon_days = 1, open_tasks = 3 })
if o == nil then return 'no overview' end

print('Handover ' .. (context_scheduled_for or o.generated_at))
print(string.format('Open %d, overdue %d, due today %d, blocked %d, unassigned %d',
  o.totals.open, o.totals.overdue, o.totals.due_soon, o.totals.blocked, o.totals.unassigned))
for _, g in ipairs(o.groups) do
  if g.counts.open > 0 then
    print(string.format('- %s: %d open (%d overdue)', g.label, g.counts.open, g.counts.overdue))
    for _, t in ipairs(g.open_tasks) do
      print(string.format('    %s %s [%s/%s]%s', t.key, t.title, t.priority, t.severity, t.is_overdue and ' OVERDUE' or ''))
    end
  end
end

local stops = 0
for _, t in ipairs(tickets.list({ status = 'Open' })) do
  if t.is_line_stop then stops = stops + 1; print('LINE STOP ' .. t.ticket_number .. ': ' .. t.title) end
end
return { open = o.totals.open, overdue = o.totals.overdue, line_stops = stops }
```

### 8.5 UI extension: state badge in the browser, inspection button on the server

Trigger `UiExtension`. The badge needs no server round trip; the button writes, so it is a server handler.

```lua
-- Station page extensions. Top level: declarations only (it runs again on every click).
ui.register_badge({
  id = 'acme.state_badge', title = 'State', target = 'machine', color = 'gray',
  props = { client_script = [[
    if ctx.station == nil or ctx.station.operationalState == 'Running' then return false end
    return 'Not running: ' .. (ctx.station.operationalState or 'unknown')
  ]] }
})

ui.register_action({
  id = 'acme.request_inspection', title = 'Request inspection', target = 'machine',
  icon = 'i-lucide-clipboard-check', color = 'indigo',
  description = 'Opens a low-priority inspection ticket unless one is open.',
  handler = function(ctx)
    local m = ctx and ctx.machine_id and machines.get(ctx.machine_id)
    if m == nil then return { status = 'Station not found' } end
    for _, t in ipairs(tickets.list({ machine_id = m.id })) do
      if t.alarm_code == 'INSPECTION' and t.status ~= 'Resolved' and t.status ~= 'Closed' then
        return { status = 'Already requested: ' .. t.ticket_number }
      end
    end
    local t = tickets.create({ title = 'Inspection requested: ' .. m.display_name, machine_id = m.id,
      priority = 'Low', alarm_code = 'INSPECTION' })
    return { status = 'Ticket ' .. t.ticket_number .. ' opened' }
  end
})
return true
```

### 8.6 Preventive maintenance by runtime hours

Trigger `Scheduled` (daily), optionally with target stations. Needs `tickets.write` (the system user and maintenance roles have it).

```lua
-- Preventive maintenance: a PM ticket when runtime hours passed the interval since the last overhaul.
local INTERVAL_H = 1500
local created = 0
for _, m in ipairs(machines.list({ status = 'active' })) do
  local hours = telemetry.get_latest(m.id, 'runtime_hours')            -- nil: no reading, nothing to decide
  local last = machines.get_property(m.id, 'pm_last_overhaul_hours') or 0
  if hours ~= nil and hours - last >= INTERVAL_H then
    local open = false
    for _, t in ipairs(tickets.list({ machine_id = m.id })) do
      if string.sub(t.title, 1, 8) == '[SLA-PM]' and t.status ~= 'Resolved' and t.status ~= 'Closed' then open = true end
    end
    if not open then
      local t = tickets.trigger_preventive_maintenance(m.id, string.format('%.0f h since last overhaul', hours - last),
        { priority = 'Medium', assigned_group = 'Mechanical Maintenance' })
      print(m.custom_identifier .. ': ' .. t.ticket_number)
      created = created + 1
    end
  end
end
return 'PM tickets created: ' .. created
```

Whoever closes the overhaul records the new baseline, e.g. a UI action handler calling
`machines.set_property(id, 'pm_last_overhaul_hours', hours)` (needs `machines.write`).

### 8.7 KPI: scrap rate of a station

Trigger `Manual`; the "New KPI" wizard generates scripts of this shape. A test run with a test station passes it as
`context_machine_id`.

```lua
-- KPI: scrap rate (%) over the recent samples. Returns { kpi, station, value, unit, target, status, details }.
local station_id = context_machine_id or '<default station id>'
local station = machines.get(station_id)
if station == nil then error('Station ' .. tostring(station_id) .. ' was not found.') end
local label = station.custom_identifier ~= '' and station.custom_identifier or station.name

local produced = telemetry.get_latest(station.id, 'parts_produced')   -- counters: the newest values
local scrap = telemetry.get_latest(station.id, 'scrap_parts') or 0
if produced == nil or produced <= 0 then
  error('Station ' .. label .. ' reports no produced parts yet, so there is no scrap rate.')
end
local rate = scrap / produced * 100
local target = 2.0
print(label .. ': ' .. scrap .. ' scrapped of ' .. produced .. ' produced')
return {
  kpi = 'Scrap rate', station = label, value = math.floor(rate * 100 + 0.5) / 100, unit = '%', target = target,
  status = rate <= target and 'ok' or 'above_limit', details = { produced = produced, scrap = scrap }
}
```

### 8.8 Line stop: repair task blocked by a parts order

Trigger `Manual`, run with the body `{ "context_ticket_id": "<ticket id>" }` (`POST /api/v1/lua/scripts/{id}/run`).
Needs `tasks.write`.

```lua
-- For a line-stop ticket: a repair task that cannot be closed before the parts order is done.
local ticket = tickets.get(context_ticket_id)
if ticket == nil or not ticket.is_line_stop then return 'not a line-stop ticket' end

for _, link in ipairs(tasks.links(ticket.id) or {}) do
  if link.provider == 'heimdall' then return 'board tasks exist already: ' .. link.key end   -- 'jira', 'generic' for trackers
end

local repair = tasks.create({ title = 'Repair: ' .. ticket.title, ticket_id = ticket.id, severity = 'Critical' })
local parts = tasks.create({ title = 'Order parts for ' .. ticket.ticket_number, ticket_id = ticket.id,
  priority = 'Critical', blocks_closure = false })
if repair == nil or parts == nil then return 'refused (tasks.write?)' end
tasks.block(repair.id, parts.id)
tasks.comment(repair.id, 'Blocked by ' .. (tasks.mention('task', parts.id) or parts.key) ..
  ' on ' .. (tasks.mention('ticket', ticket.id) or ticket.ticket_number))
return { repair = repair.key, parts = parts.key }
```

### 8.9 Agent plugin: a metric derived from two PLC symbols

Service plugin; capabilities `plc.read`, `localapi`. Air consumption per part from a flow totaliser and a part counter;
`kv` keeps the baseline across restarts.

```lua
-- air-per-part: litres of compressed air per produced part, per finished part.
local FLOW = agent.config('flowTotalSymbol') or 'Line1/AirTotalLitres'
local PARTS = agent.config('partCounterSymbol') or 'Line1/PartCounter'

function on_telemetry(sample)
  if sample.symbol ~= PARTS or not sample.good then return end
  local values = plc.read_many({ FLOW, PARTS })
  local litres, parts = values[FLOW], values[PARTS]
  if litres == nil or parts == nil then return end                 -- no reading, no metric
  local last = kv.get('last') or {}
  if last.parts ~= nil and parts > last.parts and litres >= last.litres then
    telemetry.emit('air_per_part_l', (litres - last.litres) / (parts - last.parts), { unit = 'l' })
  end
  if last.parts == nil or parts ~= last.parts then kv.set('last', { parts = parts, litres = litres }) end
end

function on_action(name)
  return kv.get('last') or {}
end
```

### 8.10 Agent plugin: posting values to a local HTTP service

Service plugin; capabilities `plc.read`, `network.loopback`; `lua.tickIntervalMs` 10,000, `callBudgetMs` 2,000.

```lua
-- local-forwarder: every tick, the configured symbols as JSON to a service on this machine.
local URL = agent.config('url') or 'http://127.0.0.1:8080/ingest'
local SYMBOLS = agent.config('symbols') or { 'Line1/SpindleRpm', 'Line1/SpindleTorqueNm' }
local failures = 0

function on_tick(dt)
  local values, missing = plc.read_many(SYMBOLS)
  local body = json.encode({ at = time.now(), host = agent.info().hostname, values = values, missing = missing })
  local r, why = http.request({ url = URL, method = 'POST', body = body,
    headers = { ['Content-Type'] = 'application/json' }, timeout_ms = 1500 })
  if r and r.ok then
    failures = 0
  else
    failures = failures + 1
    if failures == 1 or failures % 30 == 0 then log.warn('forward failed (' .. failures .. 'x): ' .. tostring(why or r.status)) end
  end
end
```

### 8.11 Agent plugin: one event per alarm edge

Service plugin; capabilities `plc.read`, `localapi`. Sends an event when an alarm bit rises, not while it stays set.

```lua
-- alarm-edges: events.emit on the rising edge of configured alarm bits; the last state survives restarts.
local ALARMS = agent.config('alarms') or { ['Line1/DoorOpen'] = 'Warning', ['Line1/EStop'] = 'Critical' }
local state = kv.get('state') or {}

function on_telemetry(sample)
  local level = ALARMS[sample.symbol]
  if level == nil or not sample.good then return end
  local on = sample.value == true or sample.value == 1
  if on and not state[sample.symbol] then
    local ok, why = events.emit(level, sample.symbol .. ' raised', { symbol = sample.symbol, at = sample.timestamp })
    if not ok then log.warn('event not sent: ' .. why) end
  end
  if state[sample.symbol] ~= on then
    state[sample.symbol] = on
    kv.set('state', state)
  end
end
```

### 8.12 Agent command plugin: diagnostics snapshot

Command plugin; capability `plc.read`. The backend's `EXECUTE_PLUGIN` gets the JSON of `main`'s return value.

```lua
function main(args)
  local m = system.metrics()
  local drivers = {}
  for _, d in ipairs(plc.drivers() or {}) do
    drivers[#drivers + 1] = { name = d.name, state = d.state, good = d.points_good, configured = d.points_configured, error = d.last_error }
  end
  return { at = time.now(), cpu = m.cpu_percent, memory_used = m.memory.used_percent, disk_used = m.disk.used_percent, drivers = drivers }
end
```

---

## 9. Function index

Runtime: **S** server script, **B** browser client script, **A** agent Lua plugin. Agent functions link to their
section of [LUA_AGENT_API.md](LUA_AGENT_API.md).

| Function | Runtime | Section |
| --- | --- | --- |
| `agent.capabilities()` | A | [agent 4.1](LUA_AGENT_API.md#41-agent) |
| `agent.config([key])` | A | [agent 4.1](LUA_AGENT_API.md#41-agent) |
| `agent.has(capability)` | A | [agent 4.1](LUA_AGENT_API.md#41-agent) |
| `agent.info()` | A | [agent 4.1](LUA_AGENT_API.md#41-agent) |
| `agent.secret(name)` | A | [agent 4.1](LUA_AGENT_API.md#41-agent) |
| `escalation.matrix()` | S | [4.10](#410-escalation) |
| `events.emit(level, message[, payload])` | A | [agent 4.8](LUA_AGENT_API.md#48-events) |
| `events.on(name, handler)` | S | [4.12](#412-events) |
| `events.trigger(name[, payload])` | S | [4.12](#412-events) |
| `fmt.datetime(iso)` | B | [5](#5-browser-client-scripts) |
| `fmt.duration(seconds)` | B | [5](#5-browser-client-scripts) |
| `fmt.number(n[, decimals])` | B | [5](#5-browser-client-scripts) |
| `fmt.percent(n[, decimals])` | B | [5](#5-browser-client-scripts) |
| `fmt.relative(iso)` | B | [5](#5-browser-client-scripts) |
| `fs.append(path, text)` | A | [agent 4.10](LUA_AGENT_API.md#410-fs) |
| `fs.exists(path)` | A | [agent 4.10](LUA_AGENT_API.md#410-fs) |
| `fs.list([dir])` | A | [agent 4.10](LUA_AGENT_API.md#410-fs) |
| `fs.read(path)` | A | [agent 4.10](LUA_AGENT_API.md#410-fs) |
| `fs.remove(path)` | A | [agent 4.10](LUA_AGENT_API.md#410-fs) |
| `fs.write(path, text)` | A | [agent 4.10](LUA_AGENT_API.md#410-fs) |
| `groupings.add_member(group_id, member_id[, group_type])` | S | [4.7](#47-groupings) |
| `groupings.define_rule(name, group_type, predicate)` | S | [4.7](#47-groupings) |
| `groupings.evaluate_rule(name)` | S | [4.7](#47-groupings) |
| `groupings.get(id[, group_type])` | S | [4.7](#47-groupings) |
| `groupings.get_members(group_id[, group_type])` | S | [4.7](#47-groupings) |
| `groupings.is_member(group_id, member_id[, group_type])` | S | [4.7](#47-groupings) |
| `groupings.list([group_type])` | S | [4.7](#47-groupings) |
| `groupings.remove_member(group_id, member_id[, group_type])` | S | [4.7](#47-groupings) |
| `http.request(options)` | A | [agent 4.11](LUA_AGENT_API.md#411-http) |
| `json.decode(text)` | A | [agent 4.4](LUA_AGENT_API.md#44-json) |
| `json.encode(value)` | A | [agent 4.4](LUA_AGENT_API.md#44-json) |
| `kv.delete(key)` | A | [agent 4.5](LUA_AGENT_API.md#45-kv) |
| `kv.get(key)` | A | [agent 4.5](LUA_AGENT_API.md#45-kv) |
| `kv.keys()` | A | [agent 4.5](LUA_AGENT_API.md#45-kv) |
| `kv.set(key, value)` | A | [agent 4.5](LUA_AGENT_API.md#45-kv) |
| `log.debug(...)`, `log.info(...)`, `log.warn(...)`, `log.error(...)` | A | [agent 4.2](LUA_AGENT_API.md#42-log) |
| `machines.get(id)` | S | [4.6](#46-machines) |
| `machines.get_property(id, key)` | S | [4.6](#46-machines) |
| `machines.is_operational(id)` | S | [4.6](#46-machines) |
| `machines.list([filter])` | S | [4.6](#46-machines) |
| `machines.set_property(id, key, value)` | S | [4.6](#46-machines) |
| `machines.update_status(id, status[, reason])` | S | [4.6](#46-machines) |
| `plc.drivers()` | A | [agent 4.6](LUA_AGENT_API.md#46-plc) |
| `plc.read(symbol)` | A | [agent 4.6](LUA_AGENT_API.md#46-plc) |
| `plc.read_many(symbols)` | A | [agent 4.6](LUA_AGENT_API.md#46-plc) |
| `plc.sample(symbol)` | A | [agent 4.6](LUA_AGENT_API.md#46-plc) |
| `plc.symbols()` | A | [agent 4.6](LUA_AGENT_API.md#46-plc) |
| `plc.write(symbol, value)`, `plc.command(driver, command[, params])` (ADS bridge block only, audited) | A | [agent 4.6](LUA_AGENT_API.md#46-plc) |
| `print(...)` | S, B, A | [4.14](#414-print-the-standard-library-and-context), [5](#5-browser-client-scripts), [agent 3](LUA_AGENT_API.md#3-sandbox-and-budgets) |
| `require(name)` | A | [agent 3](LUA_AGENT_API.md#3-sandbox-and-budgets) |
| `system.metrics()` | A | [agent 4.9](LUA_AGENT_API.md#49-system) |
| `tasks.assign(id[, assignee])` | S | [4.11](#411-tasks) |
| `tasks.block(id, blocker)` | S | [4.11](#411-tasks) |
| `tasks.blockers(id)` | S | [4.11](#411-tasks) |
| `tasks.comment(id, body)` | S | [4.11](#411-tasks) |
| `tasks.comments(id)` | S | [4.11](#411-tasks) |
| `tasks.create(opts)` | S | [4.11](#411-tasks) |
| `tasks.get(id_or_key)` | S | [4.11](#411-tasks) |
| `tasks.link(ticket, task[, opts])` | S | [4.11](#411-tasks) |
| `tasks.links(ticket)` | S | [4.11](#411-tasks) |
| `tasks.list([filter])` | S | [4.11](#411-tasks) |
| `tasks.mention(kind, id[, label])` | S | [4.11](#411-tasks) |
| `tasks.move(id, status)` | S | [4.11](#411-tasks) |
| `tasks.overview([opts])` | S | [4.11](#411-tasks) |
| `tasks.unblock(id, blocker)` | S | [4.11](#411-tasks) |
| `tasks.update(id, fields)` | S | [4.11](#411-tasks) |
| `telemetry.detect_spike(current, history[, sensitivity])` | S, A | [4.8](#48-telemetry), [agent 4.7](LUA_AGENT_API.md#47-telemetry) |
| `telemetry.emit(machine_id, metric, value[, metadata])` | S | [4.8](#48-telemetry) |
| `telemetry.emit(key, value[, meta])` | A | [agent 4.7](LUA_AGENT_API.md#47-telemetry) |
| `telemetry.get_history(machine_id, metric[, count])` | S | [4.8](#48-telemetry) |
| `telemetry.get_latest(machine_id, metric)` | S | [4.8](#48-telemetry) |
| `telemetry.latest(key)` | A | [agent 4.7](LUA_AGENT_API.md#47-telemetry) |
| `telemetry.moving_average(values[, window])` | S, A | [4.8](#48-telemetry), [agent 4.7](LUA_AGENT_API.md#47-telemetry) |
| `telemetry.on_change(metric, handler)` | S | [4.8](#48-telemetry) |
| `telemetry.process_change(machine_id, metric, old_value, new_value)` | S | [4.8](#48-telemetry) |
| `tickets.check_sla(id[, max_hours])` | S | [4.9](#49-tickets) |
| `tickets.create(opts)` | S | [4.9](#49-tickets) |
| `tickets.create_from_analytics(data)` | S | [4.9](#49-tickets) |
| `tickets.escalate(id, reason[, escalated_by[, target]])` | S | [4.9](#49-tickets) |
| `tickets.escalation(id)` | S | [4.9](#49-tickets) |
| `tickets.get(id)` | S | [4.9](#49-tickets) |
| `tickets.list([filter])` | S | [4.9](#49-tickets) |
| `tickets.trigger_preventive_maintenance(machine_id, reason[, opts])` | S | [4.9](#49-tickets) |
| `tickets.update_status(id, status[, notes])` | S | [4.9](#49-tickets) |
| `time.iso(unix)` | A | [agent 4.3](LUA_AGENT_API.md#43-time) |
| `time.monotonic()` | A | [agent 4.3](LUA_AGENT_API.md#43-time) |
| `time.now()` | A | [agent 4.3](LUA_AGENT_API.md#43-time) |
| `time.parse(iso)` | A | [agent 4.3](LUA_AGENT_API.md#43-time) |
| `time.unix()` | A | [agent 4.3](LUA_AGENT_API.md#43-time) |
| `ui.badge(label[, color])` | B | [5](#5-browser-client-scripts) |
| `ui.get_extensions([target])` | S | [4.13](#413-ui) |
| `ui.invoke_action(id[, ctx])` | S | [4.13](#413-ui) |
| `ui.register_action(def)` | S | [4.13](#413-ui) |
| `ui.register_badge(def)` | S | [4.13](#413-ui) |
| `ui.register_banner(def)` | S | [4.13](#413-ui) |
| `ui.toast(message[, level])` | B | [5](#5-browser-client-scripts) |

Agent entry points (globals the plugin defines, not functions it calls): `main(args)`, `on_start()`, `on_tick(dt)`,
`on_telemetry(sample)`, `on_action(name, args)`, `on_stop()`: [agent 5](LUA_AGENT_API.md#5-plugin-entry-points).

Counts (2026-11-23): server 53 functions + `print`; browser 7 + `print`; agent 39 + `require` + `print`.
`tests/frontend/unit/LuaReferenceDocs.test.ts` fails when a function registered in the code is missing from this index
or the agent chapter, or the index names one that does not exist.

---

## 10. Known limitations and open items

Stated as of 2026-11-23. Items found while writing this reference are also in the defects list of that day's work;
the others come from `docs/TODO/`.

**Server scripts:**

* The trigger `MachineStateChange` is offered by the scripts page but nothing fires it: such a script never runs.
* The periodic `SlaPreventiveCheck` runs record no run history (only the script's last-execution status); use
  `Scheduled` when a run history or targets matter.
* The two workers that run queued `TelemetryChange` scripts are shared by all organisations: one organisation's slow
  or looping script delays, and under overload drops, other organisations' trigger runs (no longer ingestion). A script
  that keeps timing out is not paused; its owner sees the time-out in the script's last-execution status.
* The telemetry buffer holds 200 points per series, is per backend instance and starts empty after a restart; there is
  no Lua access to the stored minute history.
* `telemetry.emit` feeds only the Lua buffer (not dashboards, history or alert rules) and its metadata is dropped.
* The server has no clock and no date library; scripts work with computed fields and context values.
* No notification reaches a mentioned user or a new assignee (no per-user notification channel yet,
  `docs/TODO/ticketing.TODO.md`).
* Grants cover the script's own scope only; cross-organisation grants are an open decision (`docs/TODO/TODO.md`).
  Scripts without a run-as user keep the restricted behaviour until saved by an account (open decision whether to
  refuse them in production).
* The editor checks syntax with Lua 5.4; the lint covers `//`, bitwise operators and `<const>` / `<close>`, not number
  formatting differences. A server-side compile check on save would close the gap (`docs/TODO/TODO.md`).

**Browser client scripts:**

* The 250 ms limit is checked every 1,000 VM instructions; a single long `string.rep` / `table.concat` inside the 4 MiB
  memory cap is not interrupted (`docs/TODO/TODO.md`: move browser runs into a Web Worker if scripts get heavier).
* Not verified in a real browser session against the Nuxt dev server (unit tests run the real wasmoon engine under Node).

**Server scripts and agent Lua plugins (the shared sandbox):**

* Pattern matching is the sandbox's own port of Lua 5.2's matcher (`LuaPatterns`), not MoonSharp's, so that it can be
  bounded (security review r8 F2 / F3). Character classes (`%a`, `%l`, `%w`, `%p`, ...) keep MoonSharp's meaning, .NET's
  character categories (`é` is a letter, `=` is not punctuation), unlike C Lua's ASCII classes; a test compares both
  matchers on about 4,300 cases, and a seeded fuzz test over 6,000 random patterns of captures, back references,
  anchors, sets and quantifiers checks that the matcher only ever ends with a Lua error, never a .NET exception
  (`%1` after a position capture `()` does not match, as in Lua 5.2; security review r9 R1).
* A single built-in call is still not interrupted by the per-instruction memory check; it is bounded by the sizes in
  [section 2](#2-the-three-runtimes) instead (`string.rep`, `table.concat`, `string.gsub`, `unpack`, `string.byte`).

**Agent Lua plugins** (`docs/TODO/agent.TODO.md`)

* `plc.write` and `plc.command` write only into `stCommand` of the `FB_HeimdallTelemetryBridge` instance an ADS driver
  names (`Ads.BridgeInstance`); every other symbol and every other driver kind (OPC UA, Modbus TCP, OPC UA PubSub)
  answers `nil` with the reason. Not verified against a real TwinCAT runtime.
* Not verified on a real Windows agent or against real PLC drivers (tests use fake driver values).
* The web UI does not know the Lua runtime yet: it shows `runtimeType` and reads `extra.confinement` like a process
  plugin's (the push dialog may mark a Lua plugin "Will refuse" on Windows).
* No "run this snippet" endpoint on the agent; test with a dev build in plugin dev mode or the unit-test harness.
* No debugger or step-through for Lua plugins.
