import type { StatusTone } from '~/components/common/StatusBadge.vue'
import { currentAppLocale, translate } from '~/composables/useAppI18n'
import { ticketIsOpen as sharedTicketIsOpen } from '../../shared/ticketStatus'
import { POLICY_ROLES, roleSatisfies } from '../../shared/roles'
import { localizedRoleLabel } from '~/utils/roleDisplay'

/**
 * Words and tones for the states a station and a controller can be in (Vue-free, unit-tested), so
 * lists, headers and tables say the same thing for the same state.
 */

/** Lifecycle status of the machine record: active, maintenance, decommissioned, dismantled. */
export function stationStatus(status: string | null | undefined): { label: string; tone: StatusTone } {
  const s = (status || 'active').trim().toLowerCase()
  // The terminal's lifecycle words (`kiosk.station.lifecycle.*`), so every screen names a station state alike.
  const label = (key: 'active' | 'maintenance' | 'decommissioned' | 'dismantled') => translate(currentAppLocale(), `kiosk.station.lifecycle.${key}`)
  if (s === 'active') return { label: label('active'), tone: 'ok' }
  if (s === 'maintenance') return { label: label('maintenance'), tone: 'warn' }
  if (s === 'decommissioned') return { label: label('decommissioned'), tone: 'neutral' }
  if (s === 'dismantled') return { label: label('dismantled'), tone: 'neutral' }
  return { label: s.charAt(0).toUpperCase() + s.slice(1), tone: 'neutral' }
}

/** State the station's PLC last reported (`StationTelemetryKpi.operationalStatus`). */
export function operationalState(state: string | null | undefined): { label: string; tone: StatusTone } {
  const label = (key: 'RUNNING' | 'IDLE' | 'WARNING' | 'FAULTED' | 'MAINTENANCE' | 'noSignal') => translate(currentAppLocale(), `machines.liveState.${key}`)
  switch ((state || '').trim().toUpperCase()) {
    case 'RUNNING': return { label: label('RUNNING'), tone: 'ok' }
    case 'IDLE': return { label: label('IDLE'), tone: 'info' }
    case 'WARNING': return { label: label('WARNING'), tone: 'warn' }
    case 'FAULTED': return { label: label('FAULTED'), tone: 'bad' }
    case 'MAINTENANCE': return { label: label('MAINTENANCE'), tone: 'warn' }
    default: return { label: label('noSignal'), tone: 'neutral' }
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

/** A ticket status's label in the current language (`tickets.status.*`) and tone; an unknown value is shown as sent. */
export function ticketStatus(status: string | null | undefined): { label: string; tone: StatusTone } {
  const label = (key: 'Open' | 'InProgress' | 'Pending' | 'Resolved' | 'Closed') => translate(currentAppLocale(), `tickets.status.${key}`)
  switch (status) {
    case 'Open': return { label: label('Open'), tone: 'bad' }
    case 'InProgress': return { label: label('InProgress'), tone: 'info' }
    case 'Pending': return { label: label('Pending'), tone: 'warn' }
    case 'Resolved': return { label: label('Resolved'), tone: 'ok' }
    case 'Closed': return { label: label('Closed'), tone: 'neutral' }
    default: return { label: status || translate(currentAppLocale(), 'tickets.status.unknown'), tone: 'neutral' }
  }
}

/** Open unless Closed or Resolved (shared with the BFF: shared/ticketStatus.ts). */
export const ticketIsOpen = sharedTicketIsOpen

/** Finite number with fixed digits, else an em dash (a missing reading is never shown as 0). */
export function formatReading(value: number | null | undefined, digits = 1): string {
  return typeof value === 'number' && Number.isFinite(value) ? value.toFixed(digits) : '—'
}

/** A status change the station page offers: the target, its button label, and why the viewer may not make it. */
export interface StationStatusAction {
  /** The status `PUT /api/v1/Machine/{id}/status` is sent. */
  status: 'active' | 'maintenance' | 'inactive'
  /** Which change this is (stable across languages, unlike `label`). */
  kind: 'return-to-service' | 'end-maintenance' | 'set-maintenance' | 'reactivate' | 'set-inactive'
  /** The button label in the current language. */
  label: string
  /** Null when the viewer's role may make the change; else the sentence naming who may. */
  refusal: string | null
}

const RETIRED_STATION_STATUSES = new Set(['decommissioned', 'dismantled'])

function rolesSentence(policy: 'MaintenanceOperations' | 'EndpointConfigManagement'): string {
  const key = policy === 'MaintenanceOperations' ? 'machines.statusAction.requiresMaintenance' : 'machines.statusAction.requiresUse'
  return translate(currentAppLocale(), key, { roles: POLICY_ROLES[policy].map(role => localizedRoleLabel(role)).join(', ') })
}

const ACTION_LABEL_KEYS: Record<StationStatusAction['kind'], string> = {
  'return-to-service': 'machines.statusAction.returnToService',
  'end-maintenance': 'machines.statusAction.endMaintenance',
  'set-maintenance': 'machines.statusAction.setMaintenance',
  'reactivate': 'machines.statusAction.reactivate',
  'set-inactive': 'machines.statusAction.setInactive'
}
const action = (status: StationStatusAction['status'], kind: StationStatusAction['kind'], refusal: string | null): StationStatusAction =>
  ({ status, kind, label: translate(currentAppLocale(), ACTION_LABEL_KEYS[kind]), refusal })

/**
 * The status changes the station page offers for a station in `current`, each with the refusal for `role` (null when
 * allowed). Mirrors `MachineController.UpdateMachineStatus`: `active` / `maintenance` need `MaintenanceOperations`,
 * `inactive` and any change of a retired (decommissioned / dismantled) station need `EndpointConfigManagement`;
 * retiring goes through the decommission form, never through this list. The backend's 403 stays the authority.
 */
export function stationStatusActions(current: string | null | undefined, role: unknown): StationStatusAction[] {
  const s = (current || 'active').trim().toLowerCase()
  const operate = roleSatisfies(role, 'MaintenanceOperations') ? null : rolesSentence('MaintenanceOperations')
  const configure = roleSatisfies(role, 'EndpointConfigManagement') ? null : rolesSentence('EndpointConfigManagement')
  if (RETIRED_STATION_STATUSES.has(s)) return [action('active', 'return-to-service', configure)]
  const actions: StationStatusAction[] = []
  if (s === 'maintenance') actions.push(action('active', 'end-maintenance', operate))
  else actions.push(action('maintenance', 'set-maintenance', operate))
  if (s === 'inactive') actions.push(action('active', 'reactivate', operate))
  else actions.push(action('inactive', 'set-inactive', configure))
  return actions
}
