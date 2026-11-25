export type LuaScriptTriggerType =
  | 'Manual'
  | 'TelemetryChange'
  | 'MachineStateChange'
  | 'SlaPreventiveCheck'
  | 'UiExtension'
  | 'Scheduled'

export interface LuaScriptRecord {
  id: string
  name: string
  description: string
  triggerType: LuaScriptTriggerType
  code: string
  isActive: boolean
  createdBy?: string | null
  createdAt: string
  updatedAt: string
  lastExecutedAt?: string | null
  lastExecutionSuccess?: boolean | null
  lastExecutionError?: string | null
  metadata?: Record<string, string>
  /** Owning organisation; null = a global (platform-owned) script, read-only for tenants (403 on change). */
  organizationId?: string | null
  /**
   * The user the script runs as: its last editor (server-owned). Every real run resolves this user's
   * role, policies and organisations when it starts. Null / absent: saved before run-as identities
   * (or by a caller without an account); such a script runs restricted.
   */
  runAsUserId?: string | null
  runAsUserName?: string | null
  /**
   * The script runs as the built-in system identity (`runAsUserId` `system:lua`, name "System"): it
   * shipped with the product and nobody has saved it since. Not an account; its rights are fixed
   * (tickets and tasks in every organisation). Saving the script makes it run as whoever saved it.
   */
  runAsIsSystem?: boolean
}

export type LuaUiTargetZone =
  | 'MachineDetails'
  | 'TicketDetails'
  | 'LiveTelemetry'
  | 'DashboardOverview'
  | 'SidebarMenu'
  | 'GeneralWorkbench'

export type LuaUiExtensionType =
  | 'ActionButton'
  | 'Badge'
  | 'MetricCard'
  | 'BannerAlert'

export interface LuaUiExtension {
  id: string
  title: string
  description?: string | null
  targetZone: LuaUiTargetZone
  extensionType: LuaUiExtensionType
  icon: string
  color?: string | null
  handlerFunctionName?: string | null
  properties?: Record<string, unknown>
}

/** A write a dry run recorded instead of applying (backend `LuaRecordedWrite`). */
export interface LuaRecordedWrite {
  /** Bridge call, e.g. `tickets.create`, `machines.set_status`. */
  operation: string
  target?: string | null
  arguments: Record<string, unknown>
  /** What the real write would have answered (its target exists and the run's access allows it). */
  wouldSucceed: boolean
  /** Why the real run's access would refuse it (null when it would not). */
  reason?: string | null
}

export interface LuaExecutionResult {
  success: boolean
  returnValue?: unknown
  output: string
  error?: string | null
  /** .NET TimeSpan serialized as "hh:mm:ss.fffffff". */
  duration?: string
  logs?: string[]
  /** True when writes were recorded in `recordedWrites`, not applied (test runs are dry by default). */
  dryRun?: boolean
  recordedWrites?: LuaRecordedWrite[]
  /** Writes beyond the recording limit (also not applied). */
  droppedWrites?: number
}

// ---------------------------------------------------------------- scheduling (backend LuaScheduleDtos)

export type LuaScheduleKind = 'Cron' | 'Interval'
export type LuaMissedRunPolicy = 'Skip' | 'RunOnce'
export type LuaScriptRunStatus = 'Running' | 'Succeeded' | 'Failed' | 'TimedOut' | 'Skipped'
export type LuaScriptRunTrigger = 'Schedule' | 'CatchUp' | 'RunNow'

/** When a scheduled script runs (PUT body / preview body). */
export interface LuaScheduleDefinition {
  kind: LuaScheduleKind
  /** 5-field cron expression: minute hour day-of-month month day-of-week. */
  cronExpression?: string | null
  intervalSeconds?: number | null
  /** IANA zone; empty = the zone of the script's organisation. */
  timeZone?: string | null
  startsAt?: string | null
  endsAt?: string | null
}

export interface LuaScheduleUpsert extends LuaScheduleDefinition {
  enabled: boolean
  missedRunPolicy: LuaMissedRunPolicy
  timeoutSeconds?: number | null
  targetStationIds?: string[]
  targetMachineGroupIds?: string[]
}

/** GET /api/v1/lua/scripts/{id}/schedule (defaults with `configured: false` when the script has none). */
export interface LuaSchedule extends LuaScheduleUpsert {
  scriptId: string
  scriptName: string
  organizationId?: string | null
  /** The script's trigger is Scheduled: only then does the runner execute it. */
  scriptScheduled: boolean
  scriptActive: boolean
  configured: boolean
  timeZone: string
  /** The zone a schedule of this script gets when saved without one: its organisation's zone (UTC by default). */
  defaultTimeZone?: string
  timeoutSeconds: number
  maxTimeoutSeconds: number
  targetStationIds: string[]
  targetMachineGroupIds: string[]
  nextRunAt?: string | null
  lastRunAt?: string | null
  lastRunStatus?: LuaScriptRunStatus | null
  /** The user scheduled runs execute as: the schedule's last editor, else the script's run-as user; null = none (restricted run). */
  runAsUserId?: string | null
  runAsUserName?: string | null
  /** Scheduled runs execute as the system identity (the schedule falls back to a premade script's run-as user). */
  runAsIsSystem?: boolean
  /** A run holds the schedule's lease right now. */
  running: boolean
  updatedAt?: string | null
  updatedBy?: string | null
}

export interface LuaSchedulePreview {
  timeZone: string
  nextRuns: string[]
}

/** A recorded run (also the payload of the hub's `LuaScriptRunFinished`). */
export interface LuaScriptRun {
  id: string
  scriptId: string
  scriptName?: string | null
  organizationId?: string | null
  trigger: LuaScriptRunTrigger
  scheduledFor?: string | null
  startedAt: string
  finishedAt?: string | null
  status: LuaScriptRunStatus
  durationMs: number
  output?: string | null
  error?: string | null
  writesApplied: number
  triggeredBy?: string | null
  /** Name of the user the run executed (or was refused) as; null for a script without a run-as user. */
  runAs?: string | null
}

export interface LuaScriptRunPage {
  items: LuaScriptRun[]
  total: number
  page: number
  pageSize: number
}

// ---------------------------------------------------------------- run-as access (backend LuaAccessRequestController)

/** `GET /api/v1/lua/access-rights`: a right a script can be granted and the policy the REST API asks for the same write. */
export interface LuaAccessRight {
  right: string
  requiredPolicy: string
  /**
   * Only meaningful when the rights were asked for a script (`?scriptId=`): the script's run-as user
   * already holds the right in the script's scope, by role or by a grant in force, so a request for
   * it would be refused (409). False / absent without a script. A pending request is not "held".
   */
  alreadyHeld?: boolean
}

export type LuaAccessRequestStatus = 'Pending' | 'Approved' | 'Rejected' | 'Revoked' | 'Cancelled' | 'Invalidated'

/** A request / grant (also the payload of the hub's `LuaAccessRequestChanged`). */
export interface LuaAccessRequest {
  id: string
  scriptId: string
  scriptName: string
  /** The script's organisation; null = a global script (rows without an organisation). */
  organizationId?: string | null
  right: string
  reason: string
  status: LuaAccessRequestStatus
  requestedByUserId: string
  requestedByName?: string | null
  requestedAt: string
  decidedByUserId?: string | null
  decidedByName?: string | null
  decidedAt?: string | null
  decisionNote?: string | null
  expiresAt?: string | null
  closedByUserId?: string | null
  closedByName?: string | null
  closedAt?: string | null
  closedNote?: string | null
  /** An approved grant that applies to the script as it is now (not expired, source unchanged). */
  inForce: boolean
  /** The caller may approve or reject this pending request (null when not evaluated). */
  canDecide?: boolean | null
  /** Why the caller may not decide it. */
  cannotDecideReason?: string | null
}
