/** Post-mortem crash report of an edge agent (backend `AgentCrashReport`). */
export interface AgentCrashReport {
  id: string
  clientPcId?: string | null
  machineIdentifier: string
  hostname: string
  crashedAtUtc: string
  receivedAtUtc: string
  exitCode: number
  reason: string
  exceptionType?: string | null
  stackTrace?: string | null
  workingSetBytes: number
  threadCount: number
  environmentInfo?: string | null
  organizationId?: string | null
}
