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
