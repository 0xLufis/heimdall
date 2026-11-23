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

## Task board API (`tasks`)

Server runtime only (`Apis/TasksLuaApi.cs`); the backend wires it to the same task board service as the REST API
(`TaskBoardService`, `LuaTaskBoardBridge`), so a script's move to Done updates linked tickets and auto-closes a
Resolved ticket exactly like a move on the board. Scripts run in their owner's tenant scope: tasks and tickets of
other organizations are invisible, writes outside the scope are refused. Unknown ids, values outside the scales and
refused writes answer `nil` (lists: an empty table); nothing raises.

| Function | Answer |
|---|---|
| `tasks.list(filter)` | Array of tasks. `filter`: `status` (`ToDo` / `InProgress` / `Done`, case-insensitive), `assignee` (display text), `assignee_user_id`, `priority`, `severity`, `ticket_id` (id or number, e.g. `TKT-000042`), `linked` (bool), `blocked` (bool: with / without a blocker that is not Done), `mentions` (`'kind:id'`, e.g. `'machine:<id>'`: the description or a comment mentions it; a malformed value answers an empty list), `text`, `sort` (`manual` default, `priority`, `severity`, `status` / `state`, `due`, `created`, `key`, `title`), `desc` (bool; default: the key's natural direction, priority / severity / created highest or newest first), `limit` (1..1000). Ties: priority -> severity -> due, then creation. |
| `tasks.get(id_or_key)` | One task (`'TASK-000012'` or its id) or nil. |
| `tasks.create{ title, description, priority, severity, assignee, due_at, status, ticket_id, blocks_closure }` | The new task. With `ticket_id` it is linked to the ticket (blocking unless `blocks_closure = false`), belongs to the ticket's organization and defaults to the ticket's priority (and severity Critical for a line stop). Defaults: Medium / Moderate / ToDo. Mentions in `description` are resolved. |
| `tasks.update(id, fields)` | The changed task. Fields as in create (not ticket_id); `assignee = false` / `''` unassigns, `due_at = false` / `''` clears. A new `description` rewrites its mentions. |
| `tasks.move(id, status)` | The moved task (end of the new column). nil for `Done` while a blocker is not Done (as on the board). |
| `tasks.assign(id, name)` | The task; `nil` / `''` unassigns. A user id or e-mail of a member of the task's organization is stored as that user (`assignee` = the name, `assignee_user_id` set); other text stays free text. |
| `tasks.links(ticket_id)` | All links of a ticket (board tasks, Jira, generic trackers) or nil for an unknown ticket. |
| `tasks.link(ticket_id, task_id_or_key, { blocks_closure = true })` | The new link, nil when the task / ticket is unknown, of another organization or already linked. |
| `tasks.block(id, blocker_id)` | `id` waits for `blocker_id` (ids or keys): the blocked task, or nil when either is unknown or the dependency is refused (the task itself, another organization, already there, a cycle, more than 100 blockers). |
| `tasks.unblock(id, blocker_id)` | The task without that blocker, nil when the dependency did not exist. |
| `tasks.blockers(id)` | Array of the tasks `id` waits for (Done ones included: `{ id, key, title, status, assignee, is_done }`), nil for an unknown task. |
| `tasks.comment(id, body)` | Adds a comment (1..10000 characters; mentions resolved): `{ id, task_id, author, author_user_id, body, created_at, edited_at, mentions }`, nil when refused. The author is `Lua script` (`Lua script (<run-as user>)` when the run has one). |
| `tasks.comments(id)` | The comments, oldest first, nil for an unknown task. |
| `tasks.mention(kind, id[, label])` | The mention token `@[label](kind:id)` to put into a description or comment. Without `label` the target's name is looked up as for a task of the script's scope: nil when the kind is unknown, the target unknown or not visible to the script, or it belongs to another organization (a script without an organization resolves only targets without one). `id` is the target's id (a GUID; `auth.user.id` for users), not a key. Kinds: `user`, `ticket`, `machine` (alias `station`), `part`, `task`, `client`, `machine-group`, `personnel-group`. |
| `tasks.overview{ scope, group_by, due_soon_days, open_tasks }` | Counts and open tasks per group (REST `GET /api/v1/tasks/overview`): `scope` `organization` (default), `mine` or `team` (need the run-as user; nil without one and for the system user), `group_by` `assignee` (default), `personnel_group` or `status`. `{ scope, group_by, generated_at, due_soon_days, truncated, people = { { user_id, name } }, totals = counts, groups = { { key, label, counts, open_tasks = { { id, key, title, status, priority, severity, assignee, assignee_user_id, due_at, is_overdue, is_due_soon, is_blocked } }, open_tasks_truncated } } }`, `counts = { total, to_do, in_progress, done, open, overdue, due_soon, blocked, unassigned }`. |

A task is `{ id, key, title, description, status, priority, priority_rank (1..4), severity, severity_rank (1..4),
assignee, assignee_user_id, due_at, is_overdue, sort_order, created_by, created_at, updated_at, completed_at, url,
tickets = { { id, number, title, status, blocks_closure } }, blocked_by = { refs }, blocks = { refs }, is_blocked,
mentions = { { kind, id, label, url } }, comment_count }` (a ref is `{ id, key, title, status, assignee, is_done }`);
a link is `{ id, ticket_id, provider, key, external_id, title, status, status_category, is_done, assignee, url,
blocks_closure, last_synced_at, last_sync_error }`. Dates are ISO 8601 strings; `due_at` also accepts Unix seconds.
Priority (urgency) uses the ticket scale `Low`, `Medium`, `High`, `Critical`; severity (impact) is `Minor`,
`Moderate`, `Major`, `Critical`.

Mentions follow the grammar `@[label](kind:id)` (label display only, the server stores the target's own name). A
target is resolved when the script can see it and it belongs to the task's organization (or to none); anything else
stays plain text. Rules, grammar and the overview's team rule: `docs/api/API_REFERENCE.md` section 1.16.

Dry runs record `tasks.create`, `tasks.update` (also for `tasks.assign`), `tasks.move`, `tasks.link`, `tasks.block`,
`tasks.unblock` and `tasks.comment` without applying them (a refused `tasks.block` records `refusal` = `Self`,
`OtherOrganization`, `Duplicate` or `Cycle`); a task created in the run can be read back by its id or placeholder key
(`TASK-DRYRUN-1`), and a move to Done of a blocked task answers nil as in a real run. Example: *Overdue Task
Escalation* in the test samples (`tests/backend/App.Backend.Tests/LuaSampleScripts.cs`).

```lua
-- Every open Critical-impact task linked to a ticket, most urgent first
for _, t in ipairs(tasks.list({ severity = 'Critical', linked = true, sort = 'priority' })) do
  if t.status ~= 'Done' and not t.assignee then tasks.assign(t.id, 'Shift lead') end
end

-- The spare part has to arrive before the repair can be closed
local repair = tasks.create({ title = 'Replace spindle bearing',
  description = 'Station ' .. (tasks.mention('station', station_id) or station_id) })
local order = tasks.create({ title = 'Order spindle bearing' })
tasks.block(repair.id, order.id)
tasks.comment(repair.id, 'Waiting for ' .. tasks.mention('task', order.id))

-- Who is overloaded?
for _, g in ipairs(tasks.overview({ group_by = 'assignee' }).groups) do
  if g.counts.overdue > 3 then print(g.label .. ': ' .. g.counts.overdue .. ' overdue') end
end
```

## Escalation API (`tickets.escalation`, `escalation.matrix`)

Read-only, server runtime only (`Apis/TicketsLuaApi.cs`, `Apis/EscalationLuaApi.cs`), in the script's tenant scope;
model and runner: `docs/guide/ESCALATION_MATRIX.md`. Escalating stays `tickets.escalate(id, reason, by, target)`, which
raises the ticket one matrix level (a `DedicatedEngineer` / `Management` target picks that level, other text becomes
an external target; history source `Lua`).

| Function | Answer |
|---|---|
| `tickets.escalation(id)` | `{ level, level_name, is_escalated, level_reached_at, target, handover, source, row, resolved, suspended, matrix_version, next = { level, name, due_at, minutes_until_due, target } \| nil, ladder = { … }, history = { { action, source, level, level_name, target, handover, reason, actor, threshold_minutes, at } } }`, nil for unknown ids. |
| `escalation.matrix()` | `{ version, inherited, suspend_while_pending, levels = { { level, id, name, description } }, rows = { Critical = { key, enabled, cells = { { level, enabled, threshold_minutes, target_kind, target_value, target_label, handover } } }, … } }`. |

```lua
local e = tickets.escalation(ticket_id)
if e and e.next and e.next.minutes_until_due < 10 then
  print('L' .. e.next.level .. ' (' .. e.next.target .. ') in ' .. e.next.minutes_until_due .. ' min')
end
```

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
