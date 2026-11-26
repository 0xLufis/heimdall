# Escalation matrix

The escalation matrix decides when an unresolved maintenance ticket escalates, to whom, and how. It replaces the old
free-text escalation targets: every escalation, automatic or manual, now lands on a **level** of the matrix, is
recorded in the ticket's escalation history, and is shown on the ticket page, the ticket list / kanban (`L2` badges)
and the escalations overview.

Pages (sidebar *Maintenance → Escalations*):

| Page | What it is for |
| --- | --- |
| `/dashboard/escalations` | Escalated tickets in one lane per level, each with station, time at level, target, handover, automatic / manual source and the live countdown to its next level; KPIs (escalated now, next level within 1 h, levels reached and closed in 7 days, mean time to de-escalate); a per-day × level table of the last 7 days. Refreshes every minute. |
| `/dashboard/escalations/matrix` | The visual editor (below). Read-only for everyone without the editing right. |
| Ticket page | *Escalation* panel: the ladder of the ticket's row to scale with "now", levels reached with their times, the current level, the next level with a countdown, who each level resolves to, the history, *Escalate* (choose a level, optionally another target) and *De-escalate*. |

## The model

* **Rows** are ticket classes: **Line stop** (any priority while the line is stopped; it overrides the priority rows
  while its row is enabled), **Critical**, **High**, **Medium** (also unknown priorities), **Low**. A disabled row
  never escalates automatically; with the line-stop row disabled, line stops use their priority row.
* **Columns** are levels, 1 to 5, each with a stable id and a name (rename, reorder, add and remove them in the editor).
* **Cells** (row × level): enabled or not, a **threshold**, a **target** and a **handover** mode.
  * Threshold: minutes **since the ticket was created**, 0 minutes to 30 days, strictly increasing along a row
    (disabled cells are skipped). The editor accepts `90`, `1.5h`, `2h 30m`, `1d 4h`.
  * Target kinds: *Responsible engineer* (the station's dedicated technician / team from **Dedications**, resolved
    when the ticket escalates), *Personnel group* (a team), *Specific user*, *Everyone with a role* (in the ticket's
    organization, e.g. `manager`), *External contact* (free text, e.g. an OEM hotline).
  * Handover: *Notify* (the target is informed; the assignee keeps the ticket), *Hand off* (the target takes over),
    *Work in parallel*.
* **Hold while Pending** (matrix setting, on by default): the runner does not raise a ticket while it is Pending.
  The clock is not paused: time spent pending counts once the ticket leaves Pending.

The built-in default (version 0, until someone saves a matrix):

| Row | L1 Shift lead (role shift_leader, notify) | L2 Responsible engineer (dedications, hand off) | L3 Maintenance manager (role manager, parallel) | L4 Plant management (role plant_director, notify) |
| --- | --- | --- | --- | --- |
| Line stop | 5 min | 15 min | 30 min | 1 h |
| Critical | 15 min | 30 min | 1 h | 2 h |
| High | 30 min | 2 h | 4 h | off |
| Medium | 2 h | 8 h | 1 d | off |
| Low | 8 h | 1 d | off | off |

## Automatic escalation (the runner)

`TicketEscalationRunner` (backend hosted service, `Escalations:Runner:*`: `Enabled` true, `TickSeconds` 30,
`BatchSize` 1000 tickets per page) runs every round on **one** backend instance: the holder of the `escalation_runner_leases` row
(claimed and renewed with an optimistic-concurrency update, lease = 3 rounds, at least 60 s; released on shutdown,
taken over when it lapses). Each round it pages through every unresolved ticket and every still-escalated resolved one (renewing its lease while a long round runs),
using the matrix of the ticket's organization (own versions, else the platform default, else the built-in):

1. A **Resolved / Closed** ticket that is still escalated gets its escalation closed (history: *Closed*, actor
   `System:EscalationMatrix`).
2. An **open** ticket (not Pending while the matrix holds Pending ones) whose highest due level (time since creation
   ≥ threshold of an enabled cell of its row) is above its stored `escalation_level` is raised to that level: the
   cell's target is resolved to people, handover / target / reason (`Matrix: Critical L2 after 30 min (passed L1
   unattended)`) are written to the ticket, and one history event (source *Matrix*) is added. Levels jumped over in
   one round (e.g. after downtime) are named in the reason, not recorded separately.

Idempotency: `escalation_level` is the highest level ever reached and only goes up, and the history has a unique
index on (ticket, level) for matrix escalations, so a level is reached at most once per ticket whatever the instances
do. Consequences: after a manual **de-escalation** of an open ticket the matrix escalates it again only when the
**next** level becomes due; a **reopened** ticket keeps its level; after a manual escalation to a level
**below** one the matrix already announced, the ticket stays there and the matrix skips the announced levels, raising
it again only when a level it has not announced yet becomes due. Changed tickets are announced over SignalR
(`TicketUpdated`) and invalidate the ticket caches.

## Manual escalation and other sources

* Ticket page / kanban / workbench: *Escalate* opens a dialog listing the levels of the ticket's row with their targets
  and the people they resolve to (disabled cells are "manual only"); default is one level above the current one. An
  optional override target (any kind) and handover replace the cell's. A manual escalation may set a lower level
  than the current one; the matrix raises it again when due.
* `POST /api/v1/tickets/{id}/escalate` (legacy body `{ reason, escalatedBy, handoverState, target, level? }`):
  without `level` the ticket goes one level up; the old target keywords map onto levels (`DedicatedEngineer` → first
  level escalating to the responsible engineer, `Management` → first level escalating to a manager / plant director
  role); any other text becomes an external target.
* The **robot-collision rule** on ticket creation is kept: the ticket is created escalated at the responsible-engineer
  level (L2 by default), hand-off, source *Rule*, actor `System:AutoCollisionRule`.
* Lua `tickets.escalate(id, reason, by, target)` escalates one level up the same way (source *Lua*); it no longer sets
  the assignee to the target.
* De-escalating closes the escalation (history: *De-escalated*); the reached level stays.

## Acknowledging an escalation

* *Acknowledge* in the ticket page's escalation panel (`POST /api/v1/tickets/{id}/escalation/acknowledge`, whoever may
  work the ticket) records who saw the current level and when; the panel then shows "Acknowledged by X, 5 min ago
  (L2)" instead of "Not acknowledged yet". It is idempotent (the first acknowledgement stays) and refused on a closed
  ticket or one without an active escalation. The change history and the ticket's timeline get an entry.
* On the kanban cards and in the list's escalation column the level chip (`L2`) is filled while the level is
  unacknowledged and outlined with a check once it is acknowledged; its tooltip names who acknowledged it and when.
* Picking up the work acknowledges the current level as the person acting: *Start*, *Resume*, *Take over and resume*,
  reserving the ticket and the QR pick-up. Lua status changes, the runner and other automatic paths do not.
* Reaching a level clears the acknowledgement: a higher level (or the same level again after a de-escalation) is
  unacknowledged until someone acknowledges it.
* Acknowledging records attention only. It does not stop the SLA clock or the matrix: the next level is raised when its
  threshold passes. The runner announces each level once, so there are no repeat notifications an acknowledgement
  would have to silence.

## Editing, versions and rights

* Everyone with ticket access reads the matrix, the overview and ticket escalations (tenant-scoped).
* Editing needs the `EscalationMatrixManagement` policy: `system_admin`, `heimdall_admin`, `admin`, `plant_director`,
  `engineering_admin`, `plant_engineering_manager`, `senior_engineering_manager`, `manager`. Escalating a ticket needs
  `MaintenanceOperations`.
* Tenants edit their own organization's matrix (the first save turns an inherited matrix into their own). Platform
  administrators edit the platform default, or an organization's with `?organizationId=`. Users without an
  organization read the platform default and cannot edit.
* The editor validates as you type (the same rules as the backend: 1–5 levels, unique names, thresholds 0–30 days and
  strictly increasing, targets present and existing, known roles, handover), shows errors in the cells and a summary,
  warns about line-stop cells slower than Critical and unused levels, previews a hypothetical ticket (priority, line
  stop, minutes open) under the draft, and guards unsaved changes (route leave and tab close).
* Saving needs a **change note** and creates the next version (`escalation_matrix_versions`, append-only, plus an
  `audit_logs` entry with the old and new JSON). Someone else's save in between answers `409`; reload and reapply.
* *History* lists every version (who, when, note, restored-from), shows what restoring one would change, and restores
  it as a new version (version 0 = the built-in default).

## API

`/api/v1/escalations` (called by the web app directly on its own origin) - see
[API reference §1.17](../api/API_REFERENCE.md).

## Lua

* `tickets.escalation(id)` → `{ level, level_name, is_escalated, level_reached_at, target, handover, source, row,
  resolved, suspended, matrix_version, next = { level, name, due_at, minutes_until_due, target } | nil,
  ladder = { { level, name, enabled, threshold_minutes, due_at, reached, reached_at, current, target, handover } },
  history = { { action, source, level, level_name, target, handover, reason, actor, threshold_minutes, at } } }`, nil
  for unknown or invisible tickets.
* `escalation.matrix()` → `{ version, inherited, suspend_while_pending, levels = { { level, id, name, description } },
  rows = { LineStop = { key, enabled, cells = { { level, enabled, threshold_minutes, target_kind, target_value,
  target_label, handover } } }, Critical = …, … } }` for the script's scope.

## Storage (migration `EscalationMatrix`)

* `maintenance_tickets.escalation_level` (int, default 0) and `escalation_level_reached_at`; existing escalated tickets
  start on L1.
* `escalation_matrix_versions` (organization key, version, definition JSON, change note, restored-from, created
  by / at; unique (organization key, version)).
* `ticket_escalation_events` (ticket, organization, action, source, level, level name, row, threshold, target
  kind / value / label, recipients JSON, handover, reason, actor, matrix version, time; indexes (ticket, time),
  (organization, time), unique (ticket, level) where source = Matrix and action = Escalated; cascade with the ticket).
* `escalation_runner_leases` (name, owner, expiry, last round, raised / closed counts, concurrency token).
* `maintenance_tickets.escalation_acknowledged_level`, `escalation_acknowledged_by`, `escalation_acknowledged_at`
  (migration `TicketEscalationAcknowledgement`; all null on existing tickets, which start unacknowledged).

## Not covered (yet)

* Notifications to the resolved people (e-mail, Teams, push) - the target is resolved and recorded; delivery is the
  notification stream's job.
* Matching rows by station / machine group or error category, and shift calendars (pausing the clock outside
  working hours or while Pending).
