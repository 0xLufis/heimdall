import type { StationSlaSummary, StationTelemetryKpi } from '~/composables/useStationTelemetry'
import { currentAppLocale, translate, type MessageKey } from '~/composables/useAppI18n'

/** Text in the current language: pins are re-sampled every 500 ms, so a language switch reaches them at once. */
const text = (key: MessageKey, params?: Record<string, string | number>) => translate(currentAppLocale(), key, params)

/**
 * Colour-coded state of a station pin on the plant map, most urgent first. A pin shows one tone;
 * the reason and the open-ticket count are in its tooltip, the numbers in the station card.
 */
export type StationPinTone = 'critical' | 'warning' | 'maintenance' | 'idle' | 'running' | 'unknown'

export interface StationPinState {
  tone: StationPinTone
  /** Why the pin has this tone (tooltip / accessible name), e.g. "Faulted", "Due in 45m". */
  reason: string
  /** Last reported operational status (UNKNOWN without telemetry); live events are compared with it. */
  status: string
  /** Open tickets on the station. */
  openTickets: number
  /** Shown by the "Alerts & SLA" filter: critical or warning tone, or open tickets. */
  alert: boolean
}

/** Running stations below this OEE are shown as warnings (the station card's red OEE band). */
export const PIN_LOW_OEE_PERCENT = 70

/** Pin colour per tone; the legend's words are `map.pinTone.<tone>` in the locale files. */
export const STATION_PIN_TONES: Record<StationPinTone, { color: string }> = {
  critical: { color: '#f43f5e' },
  warning: { color: '#f59e0b' },
  maintenance: { color: '#a855f7' },
  idle: { color: '#38bdf8' },
  running: { color: '#10b981' },
  unknown: { color: '#64748b' }
}

/** Legend order. */
export const STATION_PIN_TONE_ORDER: StationPinTone[] = ['critical', 'warning', 'maintenance', 'idle', 'running', 'unknown']

export function stationPinState(
  kpi: StationTelemetryKpi | null | undefined,
  sla: StationSlaSummary | null | undefined
): StationPinState {
  const status = kpi?.operationalStatus ?? 'UNKNOWN'
  const openTickets = sla?.openTickets ?? 0
  const slaText = sla?.earliestDueText || null

  let tone: StationPinTone
  let reason: string
  if (status === 'FAULTED') {
    tone = 'critical'
    reason = text('map.pin.faulted')
  } else if (sla?.slaHealth === 'breached') {
    tone = 'critical'
    reason = slaText || text('map.pin.slaBreached')
  } else if (status === 'WARNING') {
    tone = 'warning'
    reason = text('map.pin.warning')
  } else if (sla?.slaHealth === 'warning') {
    // Due within two hours, or a critical ticket is open.
    tone = 'warning'
    reason = sla.criticalTickets > 0
      ? text('map.pin.criticalTickets', { count: sla.criticalTickets })
      : (slaText ? text('map.pin.slaDue', { due: `${slaText.charAt(0).toLowerCase()}${slaText.slice(1)}` }) : text('map.pin.slaAtRisk'))
  } else if (status === 'RUNNING' && kpi?.oee !== null && kpi?.oee !== undefined && kpi.oee < PIN_LOW_OEE_PERCENT) {
    tone = 'warning'
    reason = text('map.pin.lowOee', { percent: PIN_LOW_OEE_PERCENT })
  } else if (status === 'MAINTENANCE') {
    tone = 'maintenance'
    reason = text('map.pin.maintenance')
  } else if (status === 'IDLE') {
    tone = 'idle'
    reason = text('map.pin.idle')
  } else if (status === 'RUNNING') {
    tone = 'running'
    reason = text('map.pin.running')
  } else {
    tone = 'unknown'
    reason = kpi ? text('map.pin.stateNotReported') : text('map.pin.noTelemetry')
  }

  return { tone, reason, status, openTickets, alert: tone === 'critical' || tone === 'warning' || openTickets > 0 }
}

export const sameStationPinState = (a: StationPinState, b: StationPinState) =>
  a.tone === b.tone && a.reason === b.reason && a.status === b.status && a.openTickets === b.openTickets && a.alert === b.alert

/** "L01-OP100 · SLA due in 45m · 2 open tickets" */
export function describeStationPin(handle: string, state: StationPinState | null | undefined): string {
  if (!state) return handle
  const tickets = state.openTickets > 0 ? ` · ${text('map.pin.openTickets', { count: state.openTickets })}` : ''
  return `${handle} · ${state.reason}${tickets}`
}
