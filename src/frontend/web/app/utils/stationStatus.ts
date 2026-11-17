import type { StatusTone } from '~/components/common/StatusBadge.vue'
import { ticketIsOpen as sharedTicketIsOpen } from '../../shared/ticketStatus'

/**
 * Words and tones for the states a station and a controller can be in (Vue-free, unit-tested), so
 * lists, headers and tables say the same thing for the same state.
 */

/** Lifecycle status of the machine record: active, maintenance, decommissioned, dismantled. */
export function stationStatus(status: string | null | undefined): { label: string; tone: StatusTone } {
  const s = (status || 'active').trim().toLowerCase()
  if (s === 'active') return { label: 'Active', tone: 'ok' }
  if (s === 'maintenance') return { label: 'Maintenance', tone: 'warn' }
  if (s === 'decommissioned') return { label: 'Decommissioned', tone: 'neutral' }
  if (s === 'dismantled') return { label: 'Dismantled', tone: 'neutral' }
  return { label: s.charAt(0).toUpperCase() + s.slice(1), tone: 'neutral' }
}

/** State the station's PLC last reported (`StationTelemetryKpi.operationalStatus`). */
export function operationalState(state: string | null | undefined): { label: string; tone: StatusTone } {
  switch ((state || '').trim().toUpperCase()) {
    case 'RUNNING': return { label: 'Running', tone: 'ok' }
    case 'IDLE': return { label: 'Idle', tone: 'info' }
    case 'WARNING': return { label: 'Warning', tone: 'warn' }
    case 'FAULTED': return { label: 'Faulted', tone: 'bad' }
    case 'MAINTENANCE': return { label: 'Maintenance', tone: 'warn' }
    default: return { label: 'No signal', tone: 'neutral' }
  }
}

/** Online when the agent reported within the last five minutes (same rule as `useControllers`). */
export const CONTROLLER_ONLINE_WINDOW_MS = 5 * 60_000

export function controllerOnline(lastOnline: string | null | undefined, now = Date.now()): boolean {
  if (!lastOnline) return false
  const t = Date.parse(lastOnline)
  return Number.isFinite(t) && now - t < CONTROLLER_ONLINE_WINDOW_MS
}

export function controllerState(lastOnline: string | null | undefined, now = Date.now()): { label: string; tone: StatusTone } {
  if (!lastOnline) return { label: 'Never reported', tone: 'neutral' }
  return controllerOnline(lastOnline, now) ? { label: 'Online', tone: 'ok' } : { label: 'Offline', tone: 'bad' }
}

export function ticketPriorityTone(priority: string | null | undefined): StatusTone {
  switch ((priority || '').toLowerCase()) {
    case 'critical': return 'bad'
    case 'high': return 'warn'
    case 'medium': return 'info'
    default: return 'neutral'
  }
}

export function ticketStatus(status: string | null | undefined): { label: string; tone: StatusTone } {
  switch (status) {
    case 'Open': return { label: 'Open', tone: 'bad' }
    case 'InProgress': return { label: 'In progress', tone: 'info' }
    case 'Pending': return { label: 'Pending', tone: 'warn' }
    case 'Resolved': return { label: 'Resolved', tone: 'ok' }
    case 'Closed': return { label: 'Closed', tone: 'neutral' }
    default: return { label: status || 'Unknown', tone: 'neutral' }
  }
}

/** Open unless Closed or Resolved (shared with the BFF: shared/ticketStatus.ts). */
export const ticketIsOpen = sharedTicketIsOpen

/** Finite number with fixed digits, else an em dash (a missing reading is never shown as 0). */
export function formatReading(value: number | null | undefined, digits = 1): string {
  return typeof value === 'number' && Number.isFinite(value) ? value.toFixed(digits) : '—'
}
