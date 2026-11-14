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
  /** What the real write would have answered (its target exists). */
  wouldSucceed: boolean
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
  /** IANA zone; empty = the plant default. */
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
  timeoutSeconds: number
  maxTimeoutSeconds: number
  targetStationIds: string[]
  targetMachineGroupIds: string[]
  nextRunAt?: string | null
  lastRunAt?: string | null
  lastRunStatus?: LuaScriptRunStatus | null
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
}

export interface LuaScriptRunPage {
  items: LuaScriptRun[]
  total: number
  page: number
  pageSize: number
}
