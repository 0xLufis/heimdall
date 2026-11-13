import type { MaintenanceTicket, TicketTelemetryProbe } from '~/types/maintenance'

/**
 * Field readers for the backend's `MaintenanceTicket` JSON, shared by the BFF ticket mapper
 * (server/utils/ticketsStore.ts) and the SignalR provider, so both see the same fields. The backend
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
