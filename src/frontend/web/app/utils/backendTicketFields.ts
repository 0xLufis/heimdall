import type { MaintenanceTicket, TicketTelemetryProbe } from '~/types/maintenance'

/**
 * Field readers for the backend's `MaintenanceTicket` JSON, shared by the BFF ticket mapper
 * (server/utils/ticketsStore.ts) and the SignalR provider, so both see the same fields and the same
 * enum names. The backend
 * serializes camelCase, older payloads and stored JSON columns sometimes PascalCase.
 */

/** A JSON column the backend serializes as a string (or already parsed); `fallback` when unreadable. */
export function parseJsonColumn<T>(value: unknown, fallback: T): T {
  if (value === undefined || value === null || value === '') return fallback
  if (typeof value !== 'string') return value as T
  try {
    return JSON.parse(value) as T
  } catch {
    return fallback
  }
}

/** First non-null value among the given spellings of a field. */
export function pickField(source: any, ...keys: string[]): any {
  for (const key of keys) {
    if (source?.[key] !== undefined && source[key] !== null) return source[key]
  }
  return undefined
}

/** A backend `TicketTelemetryProbe` (either casing) in the web app's shape. */
export function normalizeTelemetryProbe(p: any): TicketTelemetryProbe {
  const buffer = pickField(p, 'probeBuffer', 'ProbeBuffer')
  return {
    probeId: String(pickField(p, 'probeId', 'ProbeId') ?? ''),
    datapointKey: String(pickField(p, 'datapointKey', 'DatapointKey') ?? ''),
    metricName: String(pickField(p, 'metricName', 'MetricName') ?? ''),
    numericValue: pickField(p, 'numericValue', 'NumericValue') ?? null,
    stringValue: pickField(p, 'stringValue', 'StringValue') ?? null,
    unit: pickField(p, 'unit', 'Unit') ?? null,
    nominalLow: pickField(p, 'nominalLow', 'NominalLow') ?? null,
    nominalHigh: pickField(p, 'nominalHigh', 'NominalHigh') ?? null,
    triggerStatus: String(pickField(p, 'triggerStatus', 'TriggerStatus') ?? 'ThresholdExceeded'),
    sampledAt: String(pickField(p, 'sampledAt', 'SampledAt') ?? ''),
    probeBuffer: Array.isArray(buffer)
      ? buffer.map((b: any) => ({ timestamp: String(pickField(b, 'timestamp', 'Timestamp') ?? ''), value: Number(pickField(b, 'value', 'Value') ?? 0) }))
      : null
  }
}

/** Machine-raised context of a backend ticket: PLC alarm, controller, target component, probes. */
export function machineAlarmFields(t: any): Pick<MaintenanceTicket, 'alarmCode' | 'plcErrorId' | 'controllerSource' | 'targetComponentId' | 'targetComponentBmk' | 'telemetryProbes'> {
  const probes = parseJsonColumn<unknown>(pickField(t, 'telemetryProbes', 'telemetryProbesJson', 'TelemetryProbesJson'), [])
  return {
    alarmCode: pickField(t, 'alarmCode', 'AlarmCode') ?? null,
    plcErrorId: pickField(t, 'plcErrorId', 'PlcErrorId') ?? null,
    controllerSource: pickField(t, 'controllerSource', 'ControllerSource') ?? null,
    targetComponentId: pickField(t, 'targetComponentId', 'TargetComponentId') ?? null,
    targetComponentBmk: pickField(t, 'targetComponentBmk', 'TargetComponentBmk') ?? null,
    telemetryProbes: Array.isArray(probes) ? probes.map(normalizeTelemetryProbe) : []
  }
}

/**
 * The ticket number the backend assigned (`TKT-000042`, sequential per organisation), from either
 * JSON casing; `''` when the payload carries none. The number is never derived from the id any
 * more: the old `TKT-<first eight id characters>` form matched nothing in the backend's search.
 */
export function backendTicketNumber(raw: unknown): string {
  const t = (raw ?? {}) as Record<string, unknown>
  const value = t.ticketNumber ?? t.TicketNumber ?? t.ticket_number
  return typeof value === 'string' ? value.trim() : ''
}

// App.Contracts.Enums.EscalationHandoverState travels as a number: the backend has no string-enum
// converter, so "None" / "HandOff" made every ticket update and escalation fail with 400.
export const ESCALATION_HANDOVER_STATES = ['None', 'Notification', 'HandOff', 'ParallelWork', 'HandedOffToField'] as const
export type EscalationHandoverStateName = (typeof ESCALATION_HANDOVER_STATES)[number]

/** The backend's numeric EscalationHandoverState for a name or number. */
export function escalationHandoverStateNumber(value: unknown, fallback = 0): number {
  if (typeof value === 'number' && Number.isInteger(value) && value >= 0 && value < ESCALATION_HANDOVER_STATES.length) return value
  const index = (ESCALATION_HANDOVER_STATES as readonly string[]).indexOf(String(value ?? ''))
  return index >= 0 ? index : fallback
}

/**
 * The name for the backend's numeric EscalationHandoverState (or a name). `None` (0) and
 * unknown values read as `null`, as before, so an escalation without a handover state still
 * defaults to `Notification`.
 */
export function escalationHandoverStateName(value: unknown): Exclude<EscalationHandoverStateName, 'None'> | null {
  if (value === null || value === undefined || value === '') return null
  const index = escalationHandoverStateNumber(value, -1)
  const name = ESCALATION_HANDOVER_STATES[index]
  return index > 0 && name && name !== 'None' ? name : null
}

// App.Contracts.Enums.PendingReason, also numeric on the wire.
export const PENDING_REASONS = ['None', 'Parts', 'ExternalOk', 'Action', 'SignOff', 'Custom'] as const
const PENDING_REASON_CUSTOM = 5

/**
 * The backend's numeric PendingReason. Reasons the backend does not know (BFF-only ones such as
 * `Retracted`) travel as `Custom`; empty values as `None`.
 */
export function pendingReasonNumber(value: unknown): number {
  if (typeof value === 'number' && Number.isInteger(value) && value >= 0 && value < PENDING_REASONS.length) return value
  const text = String(value ?? '').trim()
  if (!text) return 0
  const index = PENDING_REASONS.findIndex(r => r.toLowerCase() === text.toLowerCase())
  return index >= 0 ? index : PENDING_REASON_CUSTOM
}

/** The name for the backend's numeric PendingReason (names, also BFF-only ones, pass through). */
export function pendingReasonName(value: unknown): string {
  if (typeof value === 'number') return PENDING_REASONS[value] ?? 'None'
  const text = String(value ?? '').trim()
  return text || 'None'
}
