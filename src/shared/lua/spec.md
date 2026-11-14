As the complexity of the project has become much much higher, defining a rule system for each and every aspect is crazy.
So lua scripting it is.

Feature to expose to the Lua API:
Machines
Groupings(Machines, Users, telemtry and essentially all things that can be grouped)
The telemtry API: allow for custom logic and better handling of changes
Tickets, automatic tickets should have an API too. From analytics or just SLA preventive maintanance

The goal:
Provide a safe scripting platform for plant specific rules and features to easily mold the system to the management structure of the plant at handling
Speed up development with, faster protypin and better separation of user level logic from system logic
Allow users to create their own custom logic where simpler rule-sets don't work well without using the rest API

Notes:
UI should not be replaced by lua only extended
If a feature can be made dynamic it should be

---

## Runtimes

| Runtime | Where | Lua | Used for | Writes |
|---|---|---|---|---|
| MoonSharp sandbox (`Core/LuaScriptEngine.cs`) | backend | 5.2 dialect | every stored script: triggers, schedules, run now, test runs, server UI actions | yes (in the script owner's scope; test runs are dry by default) |
| wasmoon (`src/frontend/web/app/utils/lua/browser/`) | the viewer's browser | 5.4 (C Lua compiled to WebAssembly) | syntax check and lint in the editor, UI extension `client_script`s, "Run in browser" | no |

Server-side execution stays the reference: a browser script that needs to change plant data is a server handler instead.

## Scheduled scripts

A script with the trigger `Scheduled` gets a schedule (`lua_script_schedules`, one per script; editor on the
scripts page when the trigger is Scheduled, overview in its *Schedules* tab):

- **When**: a 5-field cron expression (`minute hour day-of-month month day-of-week`, macros `@hourly` / `@daily` /
  `@weekly` / `@monthly` / `@yearly`), evaluated in an IANA time zone (default `Lua:Scheduling:DefaultTimeZone`,
  UTC), or a fixed interval (at least 60 s, aligned to the window start or the Unix epoch). Optional window
  (`startsAt` / `endsAt`). The UI offers presets (every N minutes, hourly, daily at, weekly on, monthly), describes
  the expression in words and shows the next five runs computed by the backend.
- **DST**: cron follows local time. A daily 02:30 in Europe/Berlin runs at 03:00 local on the spring-forward day
  (02:30 does not exist) and once on the autumn day (02:30 happens twice).
- **Paused / active**; pausing skips occurrences, resuming continues from now.
- **Missed runs** (backend down, script disabled, occurrence noticed more than 90 s late): `Skip` records one
  `Skipped` run; `RunOnce` runs once (trigger `CatchUp`).
- **Time limit** per run (1..300 s, default 30 s): the sandbox's `MaxExecutionTime` for that run; exceeding it is
  `TimedOut`.
- **Targets**: station ids and machine group ids passed as `context_target_station_ids` /
  `context_target_machine_group_ids` (Lua arrays; empty = the script decides).

Context of a scheduled run: `context_trigger = "Scheduled"`, `context_run_trigger` (`Schedule` | `CatchUp` |
`RunNow`), `context_run_id`, `context_scheduled_for` (ISO, nil for run now), `context_schedule_time_zone` and the
target lists.

Execution: the hosted `LuaScheduleRunner` (every 15 s) claims each due schedule by advancing `next_run_at` and taking
a lease in one update guarded by the row's `version` (optimistic concurrency): with several backend instances
exactly one wins, the others see a conflict and move on. The lease (time limit + 60 s) keeps a long run from
overlapping the next occurrence and lapses on its own when the instance dies. Runs go through the same sandbox as
every other script, in the owner's scope (an organisation's script reads that organisation's rows and writes only
its own; a global script writes only rows without an organisation), one at a time per script and at most
`MaxConcurrentRuns` per instance; a failing or timed-out script fails only its own run. Scheduled scripts run
without a user identity, like the other triggers (machine-group writes are limited to platform-managed groups).

Run history (`lua_script_runs`): trigger, occurrence, start / finish, status (`Succeeded`, `Failed`, `TimedOut`,
`Skipped`), duration, output (8000 characters) and error (4000), writes applied. Kept per script (200) and by age
(30 days). Each finished run is announced with the SignalR event `LuaScriptRunFinished`, which updates the run
history panel and the overview live. API: `docs/api/API_REFERENCE.md` 1.14.

## Lua in the browser

The web app loads wasmoon (MIT) with a dynamic import on the client only: the module and its 270 KB WebAssembly
binary are fetched the first time the script editor or a UI extension with a browser script needs them; SSR and
the initial bundle never contain them.

**Editor diagnostics** (`LuaCodeEditor.vue`): the code is compiled (not run) in the browser 250 ms after each
change and the error is shown with its line. When it compiles, lint rules flag libraries the sandbox removes
(`os`, `io`, `debug`, `package`, `coroutine`, `require`, `load*`, `pcall` on the server ...), calls to API functions
that do not exist, assignments to undeclared globals and Lua 5.3+ syntax the MoonSharp server rejects (`//`,
bitwise operators, `<const>`). Without the browser runtime (offline, blocked WebAssembly) the lint rules still run
and the server checks the code on save / test run.

**Client sandbox** (`utils/lua/browser/sandbox.ts`) for UI extensions: an extension registered with
`props = { client_script = [[ ... ]] }` runs that script in the viewer's browser: action buttons on click, badges
when shown (a string return value is the label, `false` hides the badge). Each run gets a fresh Lua state with only
`string`, `table`, `math`, `utf8` and the base library without `load`, `dofile`, `require`, `collectgarbage` and raw
access, 250 ms of time (checked every 1000 instructions) and 4 MB of memory. The script sees:

- `ctx.route` (`path`, `name`, `params`, `query`), `ctx.zone`, `ctx.now`, and allow-listed fields of the station
  (`ctx.station`: id, name, displayName, customIdentifier, machineType, status, operationalState, criticality,
  location, lineName) and ticket in view (`ctx.ticket`: id, ticketNumber, title, status, priority, machineId,
  stationName, assignedTo, isEscalated, createdAt, dueAt, slaDeadline); values are copied, primitive only;
- `ui.toast(message, level)` (`info` | `success` | `warning` | `error`, 3 per run), `ui.badge(label, color)`
  (`gray` | `blue` | `green` | `amber` | `red` | `indigo` | `purple`, 8 per run);
- `fmt.number(n, decimals)`, `fmt.percent(n, decimals)`, `fmt.duration(seconds)`, `fmt.datetime(iso)`,
  `fmt.relative(iso)`; `print(...)`.

Nothing else: no network, no DOM, no storage, no access to the server API tables (`machines`, `tickets`, ...). JS
values cross as plain copies (no proxies), so a script cannot reach `window`. Extensions without a client script,
and everything that writes, keep running on the server (`POST /api/v1/lua/ui-extensions/{id}/invoke`). The scripts
page's **Run in browser** runs the editor code in this sandbox (station = the test station).
