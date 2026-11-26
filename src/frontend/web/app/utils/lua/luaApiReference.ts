/**
 * Functions the server's Lua sandbox exposes, one entry per `table["name"]` registered in
 * src/shared/lua/Apis/*.cs. Unit tests parse those files and fail when this list and the backend drift
 * apart (names, and `mutates` against the writes a dry run records), so the inline reference on the
 * scripts page stays truthful. The full reference (arguments, return shapes, refusals, rights) is
 * docs/api/LUA_REFERENCE.md section 4.
 */

export interface LuaApiFunction {
  name: string
  signature: string
  description: string
  /**
   * Changes plant data: a dry (test) run records it instead of applying it (`DryRunLuaPlantDataProvider`), a real run
   * needs the matching write right of the script's run-as user.
   */
  mutates?: boolean
}

export interface LuaApiGroup {
  global: string
  description: string
  functions: LuaApiFunction[]
}

export const LUA_API_REFERENCE: LuaApiGroup[] = [
  {
    global: 'machines',
    description: 'Stations: id, name, display_name, custom_identifier, machine_type, status, operational_state, criticality, group_id, technologies …',
    functions: [
      { name: 'get', signature: 'machines.get(id)', description: 'One station (by id, custom identifier or name), nil when unknown.' },
      { name: 'list', signature: 'machines.list({ status = \'active\' })', description: 'Stations, optionally filtered.' },
      { name: 'is_operational', signature: 'machines.is_operational(id)', description: 'true when the station runs.' },
      { name: 'get_property', signature: 'machines.get_property(id, key)', description: 'A custom property value.' },
      { name: 'set_property', signature: 'machines.set_property(id, key, value)', description: 'Stores a custom property.', mutates: true },
      { name: 'update_status', signature: 'machines.update_status(id, status, reason)', description: 'Sets status and operational_state; true, false when unknown or refused.', mutates: true }
    ]
  },
  {
    global: 'telemetry',
    description: 'Recent station signals by metric name (e.g. parts_produced, scrap_parts, cycle_time_s, availability_pct): the newest 200 points per series, kept in memory. machine_id is the station id, custom identifier or name.',
    functions: [
      { name: 'get_latest', signature: 'telemetry.get_latest(machine_id, metric)', description: 'Latest value (number) or nil.' },
      { name: 'get_history', signature: 'telemetry.get_history(machine_id, metric[, count])', description: 'The newest `count` points (default 20) as { value, timestamp }, oldest first.' },
      { name: 'moving_average', signature: 'telemetry.moving_average(history[, window])', description: 'Average of the last `window` points (default all).' },
      { name: 'detect_spike', signature: 'telemetry.detect_spike(value, history[, sigma])', description: '{ is_spike, … } against the history.' },
      { name: 'process_change', signature: 'telemetry.process_change(machine_id, metric, old, new)', description: 'Runs the registered on_change handlers.' },
      { name: 'on_change', signature: 'telemetry.on_change(metric, function(evt) … end)', description: 'Handler for telemetry change triggers.' },
      { name: 'emit', signature: 'telemetry.emit(machine_id, metric, value)', description: 'Adds a derived point to the Lua telemetry buffer (seen by Lua reads only, not by dashboards or history).', mutates: true }
    ]
  },
  {
    global: 'tickets',
    description: 'Maintenance tickets: id, title, status, priority, issue_type, is_line_stop, machine_id, created_at, sla_due_at, sla_hours …',
    functions: [
      { name: 'get', signature: 'tickets.get(id)', description: 'One ticket or nil.' },
      { name: 'list', signature: 'tickets.list({ machine_id = id, status = \'Open\' })', description: 'Tickets filtered by status, machine_id, priority, is_escalated.' },
      { name: 'check_sla', signature: 'tickets.check_sla(id[, max_hours])', description: '{ is_breached, elapsed_minutes, remaining_minutes, allowed_hours, priority, status }; hours by priority unless max_hours > 0 (optional).' },
      { name: 'create', signature: 'tickets.create({ title = \'…\', machine_id = id, priority = \'High\', alarm_code = \'…\' })', description: 'Opens a ticket; a refused create ends the run with an error.', mutates: true },
      { name: 'update_status', signature: 'tickets.update_status(id, status, notes)', description: 'Changes the ticket status; with Resolved or Closed the notes become the closing note\'s free text when the ticket has none.', mutates: true },
      { name: 'escalate', signature: 'tickets.escalate(id, reason, by, target)', description: 'Escalates a ticket one escalation-matrix level up (target DedicatedEngineer / Management picks that level; other text is an external target).', mutates: true },
      { name: 'escalation', signature: 'tickets.escalation(id)', description: '{ level, level_name, is_escalated, target, handover, row, next = { level, name, due_at, minutes_until_due, target }, ladder, history } or nil.' },
      { name: 'trigger_preventive_maintenance', signature: 'tickets.trigger_preventive_maintenance(machine_id, reason, opts)', description: 'Opens a preventive maintenance ticket.', mutates: true },
      { name: 'create_from_analytics', signature: 'tickets.create_from_analytics({ machine_id, anomaly_type, … })', description: 'Opens an analytics ticket.', mutates: true }
    ]
  },
  {
    global: 'tasks',
    description: 'Task board: id, key, title, status (ToDo, InProgress, Done), priority (Low…Critical), severity (Minor, Moderate, Major, Critical), assignee, due_at, is_overdue, tickets … Unknown ids and refused writes return nil.',
    functions: [
      { name: 'list', signature: 'tasks.list({ status = \'ToDo\', priority = \'High\', ticket_id = id, blocked = true, mentions = \'machine:<id>\', sort = \'priority\', desc = true, limit = 20 })', description: 'Tasks filtered by status, assignee, assignee_user_id, priority, severity, ticket_id, linked, blocked, mentions (kind:id), text; sort by priority, severity, status, due, created, key, title or manual. Each task carries blocked_by, blocks, is_blocked, mentions, comment_count.' },
      { name: 'get', signature: 'tasks.get(\'TASK-000012\')', description: 'One task by id or key, nil when unknown.' },
      { name: 'links', signature: 'tasks.links(ticket_id)', description: 'A ticket\'s linked tasks (board, Jira, generic) with status_category, is_done, blocks_closure.' },
      { name: 'create', signature: 'tasks.create({ title = \'…\', priority = \'High\', severity = \'Major\', assignee, due_at = \'2026-12-01\', ticket_id = id })', description: 'Creates a board task (with ticket_id: linked, inherits its priority).', mutates: true },
      { name: 'update', signature: 'tasks.update(id, { priority = \'Critical\', severity = \'Major\', due_at = false })', description: 'Edits fields (false clears assignee / due_at).', mutates: true },
      { name: 'move', signature: 'tasks.move(id, \'Done\')', description: 'Moves to a column; Done may auto-close a Resolved ticket, and is refused (nil) while a blocker is not Done.', mutates: true },
      { name: 'assign', signature: 'tasks.assign(id, \'name\')', description: 'Sets the assignee (nil unassigns); a user id or e-mail of a member is stored as that user.', mutates: true },
      { name: 'link', signature: 'tasks.link(ticket_id, task, { blocks_closure = true })', description: 'Links a board task to a ticket.', mutates: true },
      { name: 'block', signature: 'tasks.block(id, blocker_id)', description: 'id waits for blocker_id (ids or keys); nil for self, another organization, a duplicate or a cycle.', mutates: true },
      { name: 'unblock', signature: 'tasks.unblock(id, blocker_id)', description: 'Removes the dependency; nil when it did not exist.', mutates: true },
      { name: 'blockers', signature: 'tasks.blockers(id)', description: 'The tasks id waits for ({ id, key, title, status, assignee, is_done }), nil when unknown.' },
      { name: 'comment', signature: 'tasks.comment(id, \'Waiting for \' .. tasks.mention(\'task\', other_id))', description: 'Adds a comment (mentions resolved); nil when refused.', mutates: true },
      { name: 'comments', signature: 'tasks.comments(id)', description: 'The comments, oldest first ({ id, author, body, created_at, mentions }).' },
      { name: 'mention', signature: 'tasks.mention(\'machine\', station_id)', description: 'The token @[label](kind:id) for a description or comment; kinds user, ticket, machine, part, task, client, machine-group, personnel-group. nil when the target is unknown or not visible (unless a label is given).' },
      { name: 'overview', signature: 'tasks.overview({ scope = \'organization\', group_by = \'assignee\' })', description: 'Counts (open, overdue, due_soon, blocked, unassigned ...) and open tasks per assignee, personnel_group or status; scope mine / team need the run-as user.' }
    ]
  },
  {
    global: 'escalation',
    description: 'The escalation matrix in force (read-only): levels, rows LineStop/Critical/High/Medium/Low with per-level threshold_minutes, target and handover.',
    functions: [
      { name: 'matrix', signature: 'escalation.matrix()', description: '{ version, levels = { { level, id, name } }, rows = { Critical = { enabled, cells = { { level, enabled, threshold_minutes, target_label, handover } } } } }.' }
    ]
  },
  {
    global: 'groupings',
    description: 'Machine groups (group_type \'machine\', the default) and personnel groups (\'user\'); ids or names.',
    functions: [
      { name: 'get', signature: 'groupings.get(id, \'machine\')', description: 'One group.' },
      { name: 'list', signature: 'groupings.list(\'machine\')', description: 'All groups.' },
      { name: 'get_members', signature: 'groupings.get_members(group_id, \'machine\')', description: 'Member ids (stations of a machine group, users of a personnel group).' },
      { name: 'is_member', signature: 'groupings.is_member(group_id, machine_id, \'machine\')', description: 'Membership check.' },
      { name: 'define_rule', signature: 'groupings.define_rule(name, \'machine\', function(m) … end)', description: 'Named membership predicate.' },
      { name: 'evaluate_rule', signature: 'groupings.evaluate_rule(name)', description: 'Stations matching a rule.' },
      { name: 'add_member', signature: 'groupings.add_member(group_id, machine_id, \'machine\')', description: 'Adds a station.', mutates: true },
      { name: 'remove_member', signature: 'groupings.remove_member(group_id, machine_id, \'machine\')', description: 'Removes a station.', mutates: true }
    ]
  },
  {
    global: 'events',
    description: 'An event bus inside one run (nothing reaches other scripts or later runs).',
    functions: [
      { name: 'on', signature: 'events.on(name, function(payload) … end)', description: 'Subscribes a handler (\'*\' receives every event).' },
      { name: 'trigger', signature: 'events.trigger(name, payload)', description: 'Runs the handlers of an event; the number that ran.' }
    ]
  },
  {
    global: 'ui',
    description: 'Dynamic UI extensions (scripts with the UI Extension trigger). Targets: machine (station page), ticket (ticket page), telemetry, dashboard, sidebar; another target is refused. Only an action handler\'s writes are applied; writes at the top level are dropped.',
    functions: [
      { name: 'register_action', signature: 'ui.register_action({ id, title, target = \'machine\', handler = function(ctx) … end })', description: 'Adds an action button.' },
      { name: 'register_badge', signature: 'ui.register_badge({ id, title, target = \'ticket\', color })', description: 'Adds a badge.' },
      { name: 'register_banner', signature: 'ui.register_banner({ id, message = \'…\', level = \'amber\', target = \'dashboard\' })', description: 'Adds a banner.' },
      { name: 'get_extensions', signature: 'ui.get_extensions(\'machine\')', description: 'Registered extensions of a target.' },
      { name: 'invoke_action', signature: 'ui.invoke_action(id, ctx)', description: 'Runs an action handler.' }
    ]
  }
]

/** Globals a script receives from the run context (docs/api/LUA_REFERENCE.md section 4.1). */
export const LUA_CONTEXT_GLOBALS: Array<{ name: string; description: string }> = [
  { name: 'context_machine_id', description: 'Station id of a telemetry trigger, or the test station of a test run.' },
  { name: 'context_metric', description: 'Metric that changed (telemetry trigger).' },
  { name: 'context_value', description: 'New value (telemetry trigger).' },
  { name: 'context_test_mode', description: 'true during a test run from this page.' },
  { name: 'context_simulated_time', description: 'ISO time of a test run from this page (the sandbox has no clock).' },
  { name: 'context_dry_run', description: 'true in a dry run (writes are recorded, not applied).' },
  { name: 'context_trigger', description: '\'Scheduled\' in a scheduled run.' },
  { name: 'context_run_trigger', description: 'Schedule, CatchUp or RunNow (scheduled run).' },
  { name: 'context_run_id', description: 'Id of the scheduled run in the run history.' },
  { name: 'context_scheduled_for', description: 'ISO time of the occurrence (nil for run now).' },
  { name: 'context_schedule_time_zone', description: 'IANA time zone of the schedule.' },
  { name: 'context_target_station_ids', description: 'Target stations of the schedule (array, may be empty).' },
  { name: 'context_target_machine_group_ids', description: 'Target machine groups of the schedule (array, may be empty).' }
]
