import { formatDateTime } from './dateFormat'
import type { AgentLifecycleInfo, IndustrialController } from '~/types/domain'
import type { AgentLifecycleEvent } from '~/types/maintenance'
import { pickField } from './backendTicketFields'

/**
 * Agent lifecycle reports (contract "heimdall.lifecycle/1") as the web app uses them: the
 * backend's `AgentLifecycleBroadcastDto` hub payload and the `SystemMetadata.AgentLifecycle` state
 * stored per client PC, both read with either JSON casing.
 */

/** The hub payload of `AgentLifecycleChanged`, or `null` without a client PC id. */
export function normalizeAgentLifecycleEvent(dto: any): AgentLifecycleEvent | null {
  const clientPcId = pickField(dto, 'clientPcId', 'ClientPcId')
  if (!clientPcId) return null
  return {
    clientPcId: String(clientPcId),
    machineIdentifier: pickField(dto, 'machineIdentifier', 'MachineIdentifier'),
    hostname: pickField(dto, 'hostname', 'Hostname') ?? null,
    phase: pickField(dto, 'phase', 'Phase'),
    state: pickField(dto, 'state', 'State') ?? null,
    level: pickField(dto, 'level', 'Level'),
    message: pickField(dto, 'message', 'Message'),
    sessionId: pickField(dto, 'sessionId', 'SessionId'),
    previousRunClassification: pickField(dto, 'previousRunClassification', 'PreviousRunClassification') ?? null,
    stopReason: pickField(dto, 'stopReason', 'StopReason') ?? null,
    stopInitiator: pickField(dto, 'stopInitiator', 'StopInitiator') ?? null,
    at: pickField(dto, 'atUtc', 'AtUtc')
  }
}

/** The stored lifecycle state of a client PC (`systemMetadata.AgentLifecycle`), if any. */
export function lifecycleFromSystemMetadata(systemMetadata: any): AgentLifecycleInfo | undefined {
  const state = pickField(systemMetadata, 'AgentLifecycle', 'agentLifecycle')
  if (!state || typeof state !== 'object') return undefined
  const last = pickField(state, 'LastEvent', 'lastEvent') ?? {}
  return {
    state: pickField(state, 'State', 'state') ?? null,
    phase: pickField(state, 'Phase', 'phase') ?? pickField(last, 'Phase', 'phase'),
    level: pickField(state, 'Level', 'level') ?? pickField(last, 'Level', 'level'),
    message: pickField(state, 'Message', 'message') ?? pickField(last, 'Message', 'message'),
    sessionId: pickField(state, 'SessionId', 'sessionId'),
    at: pickField(state, 'LastEventAtUtc', 'lastEventAtUtc') ?? pickField(last, 'AtUtc', 'atUtc'),
    previousRunClassification: pickField(state, 'PreviousRunClassification', 'previousRunClassification') ?? null
  }
}

/**
 * Applies a lifecycle event to the matching controller in place. A report with a folded state
 * also decides online / offline at once (instead of waiting for the 5-minute heartbeat window).
 * Returns whether a controller matched.
 */
export function applyAgentLifecycleEvent(controllers: IndustrialController[], event: AgentLifecycleEvent): boolean {
  const controller = controllers.find(c => c.id === event.clientPcId)
  if (!controller) return false
  const { clientPcId: _id, machineIdentifier: _mid, hostname: _host, ...lifecycle } = event
  controller.agentLifecycle = { ...controller.agentLifecycle, ...lifecycle }
  controller.agentLifecycleTimeline = mergeTimelineEntry(controller.agentLifecycleTimeline, timelineEntryFromEvent(event))
  if (event.state === 'online' || event.state === 'stopped' || event.state === 'offline') {
    controller.telemetry = { ...(controller.telemetry ?? { isOnline: false }), isOnline: event.state === 'online' }
    if (event.state === 'online' && event.at) {
      controller.lastOnline = event.at
      controller.lastSeen = event.at
    }
  }
  return true
}

/** Badge text for a controller: a graceful stop reads "Stopped", not "Offline". */
export function agentStatusLabel(controller: Pick<IndustrialController, 'telemetry' | 'agentLifecycle'>): 'Online' | 'Stopped' | 'Offline' {
  if (controller.telemetry?.isOnline) return 'Online'
  return controller.agentLifecycle?.state === 'stopped' ? 'Stopped' : 'Offline'
}

/** One-line description of the last lifecycle report, for a tooltip. */
export function agentLifecycleSummary(lifecycle: AgentLifecycleInfo | undefined): string {
  if (!lifecycle) return ''
  const parts = [lifecycle.phase, lifecycle.message, lifecycle.stopReason && `reason: ${lifecycle.stopReason}`, lifecycle.at && formatDateTime(lifecycle.at)]
  return parts.filter(Boolean).join(' - ')
}

// ------------------------------------------------------------------ timeline

/** Severity for colour coding a timeline entry (same scale as telemetry indicators). */
export type LifecycleSeverity = 'info' | 'success' | 'warning' | 'error' | 'critical' | 'neutral'

/** One entry of a client PC's agent lifecycle timeline, newest first in {@link lifecycleTimelineFromSystemMetadata}. */
export interface AgentLifecycleTimelineEntry {
  /** started, online, stopping, connection_lost or recovered. */
  phase: string
  /** When it happened (a last will: when the broker delivered it). */
  at: string | null
  sessionId: string | null
  level: string | null
  message: string | null
  agentVersion: string | null
  /** started: how the previous run ended (`previous.classification`) and its refinement (`previous.cause`). */
  previousClassification: string | null
  previousCause: string | null
  previousInitiator: string | null
  previousInitiatedBy: string | null
  downtimeSeconds: number | null
  crash: { exceptionType: string | null; message: string | null; activity: string | null } | null
  /** stopping: why and on whose initiative. */
  stopReason: string | null
  stopInitiator: string | null
  stopInitiatedBy: string | null
  /** True for the MQTT last will (connection_lost). */
  isLastWill: boolean
}

const CLASSIFICATIONS: Record<string, { label: string; severity: LifecycleSeverity }> = {
  first_start: { label: 'First start on this machine', severity: 'info' },
  os_shutdown: { label: 'Orderly OS shutdown / restart', severity: 'info' },
  service_stop: { label: 'Service stopped gracefully', severity: 'info' },
  agent_crash: { label: 'Agent crashed', severity: 'error' },
  agent_killed: { label: 'Agent killed (no goodbye, no crash record)', severity: 'warning' },
  unexpected_shutdown: { label: 'Unexpected shutdown (power loss, hard reset or OS crash)', severity: 'critical' },
  os_shutdown_unreported: { label: 'OS shut down without the agent saying goodbye', severity: 'warning' },
  unknown: { label: 'Unknown (session marker unreadable)', severity: 'neutral' }
}

const CAUSES: Record<string, string> = {
  os_crash: 'OS crash (bugcheck / kernel panic)',
  power_loss_or_reset: 'Power loss or hard reset'
}

const STOP_REASONS: Record<string, string> = {
  os_shutdown: 'OS shutdown',
  os_restart: 'OS restart',
  service_stop: 'Service stop',
  service_restart: 'Service restart',
  agent_fault: 'Agent fault',
  unknown: 'Unknown reason'
}

/** Human label of a previous-run classification (with its cause, when known). */
export function previousRunLabel(classification: string | null | undefined, cause?: string | null): string {
  if (!classification) return ''
  const base = CLASSIFICATIONS[classification]?.label ?? classification
  if (classification === 'unexpected_shutdown' && cause && CAUSES[cause]) return `Unexpected shutdown: ${CAUSES[cause]}`
  return base
}

export function stopReasonLabel(reason: string | null | undefined): string {
  return reason ? STOP_REASONS[reason] ?? reason : ''
}

/**
 * Colour of an entry: a start is coloured by how the previous run ended, a last will is a warning, a
 * recovery by the worst severity of what the agent recovered (its level: Warning, Error or Critical).
 */
export function lifecycleEntrySeverity(
  entry: Pick<AgentLifecycleTimelineEntry, 'phase' | 'previousClassification' | 'stopReason'> & Partial<Pick<AgentLifecycleTimelineEntry, 'level'>>
): LifecycleSeverity {
  switch (entry.phase) {
    case 'started':
      return entry.previousClassification ? CLASSIFICATIONS[entry.previousClassification]?.severity ?? 'neutral' : 'success'
    case 'online':
      return 'success'
    case 'stopping':
      return entry.stopReason === 'agent_fault' ? 'error' : 'info'
    case 'connection_lost':
      return 'warning'
    case 'recovered': {
      const level = String(entry.level ?? '').toLowerCase()
      return level === 'critical' ? 'critical' : level === 'error' ? 'error' : 'warning'
    }
    default:
      return 'neutral'
  }
}

/** Title of an entry. */
export function lifecycleEntryTitle(entry: Pick<AgentLifecycleTimelineEntry, 'phase'>): string {
  switch (entry.phase) {
    case 'started': return 'Agent started'
    case 'online': return 'Agent reconnected'
    case 'stopping': return 'Agent stopping'
    case 'connection_lost': return 'Connection lost (MQTT last will)'
    case 'recovered': return 'Agent recovered damaged files'
    default: return entry.phase
  }
}

const str = (v: unknown): string | null => (v === undefined || v === null || v === '' ? null : String(v))

/** A timeline entry from a stored phase summary (`LastStart` etc.: EventId, SessionId, Level, Message, AtUtc, Payload). */
function entryFromSummary(phase: string, summary: any): AgentLifecycleTimelineEntry | null {
  if (!summary || typeof summary !== 'object') return null
  const payload = pickField(summary, 'Payload', 'payload') ?? {}
  const previous = phase === 'started' ? pickField(payload, 'previous') ?? null : null
  const stop = phase === 'stopping' ? pickField(payload, 'stop') ?? null : null
  const crash = previous ? pickField(previous, 'crash') ?? null : null
  const downtime = previous ? Number(pickField(previous, 'downtimeSeconds')) : NaN
  return {
    phase,
    at: str(pickField(summary, 'AtUtc', 'atUtc')),
    sessionId: str(pickField(summary, 'SessionId', 'sessionId')),
    level: str(pickField(summary, 'Level', 'level')),
    message: str(pickField(summary, 'Message', 'message')),
    agentVersion: str(pickField(payload, 'agentVersion')),
    previousClassification: str(previous && pickField(previous, 'classification')),
    previousCause: str(previous && pickField(previous, 'cause')),
    previousInitiator: str(previous && pickField(previous, 'initiator')),
    previousInitiatedBy: str(previous && pickField(previous, 'initiatedBy')),
    downtimeSeconds: Number.isFinite(downtime) ? downtime : null,
    crash: crash ? { exceptionType: str(pickField(crash, 'exceptionType')), message: str(pickField(crash, 'message')), activity: str(pickField(crash, 'activity')) } : null,
    stopReason: str(stop && pickField(stop, 'reason')),
    stopInitiator: str(stop && pickField(stop, 'initiator')),
    stopInitiatedBy: str(stop && pickField(stop, 'initiatedBy')),
    isLastWill: phase === 'connection_lost'
  }
}

const byTimeDesc = (a: AgentLifecycleTimelineEntry, b: AgentLifecycleTimelineEntry) =>
  (Date.parse(b.at ?? '') || 0) - (Date.parse(a.at ?? '') || 0)

/**
 * The lifecycle summary the backend keeps per client PC (`systemMetadata.AgentLifecycle`): the
 * last report of each phase (start with the previous run's classification, stop, last will,
 * reconnect, recovery of damaged files while running), newest first. The full history comes from `GET /api/v1/ClientPc/{id}/agent-events`
 * ({@link timelineEntryFromStoredEvent}); this is what the controller list shows before it loads.
 */
export function lifecycleTimelineFromSystemMetadata(systemMetadata: any): AgentLifecycleTimelineEntry[] {
  const state = pickField(systemMetadata, 'AgentLifecycle', 'agentLifecycle')
  if (!state || typeof state !== 'object') return []
  const phases: Array<[string, string, string]> = [
    ['started', 'LastStart', 'lastStart'],
    ['stopping', 'LastStop', 'lastStop'],
    ['connection_lost', 'LastConnectionLost', 'lastConnectionLost'],
    ['online', 'LastOnline', 'lastOnline'],
    ['recovered', 'LastRecovery', 'lastRecovery']
  ]
  return phases
    .map(([phase, pascal, camel]) => entryFromSummary(phase, pickField(state, pascal, camel)))
    .filter((e): e is AgentLifecycleTimelineEntry => e !== null)
    .sort(byTimeDesc)
}

/** Page size of the lifecycle history (`agent-events?take=`; the backend allows 1-500). */
export const LIFECYCLE_HISTORY_PAGE = 50

/**
 * A stored agent event (`StoredAgentEventDto` of `GET /api/v1/ClientPc/{id}/agent-events?source=AgentLifecycle`:
 * `{ id, clientPcId, source, level, message, timestamp, eventId, phase, sessionId, payload }`) as a
 * timeline entry, with the same payload reading as the stored phase summaries; null without a phase.
 */
export function timelineEntryFromStoredEvent(dto: any): AgentLifecycleTimelineEntry | null {
  const phase = str(pickField(dto, 'phase', 'Phase'))
  if (!phase) return null
  const timestamp = str(pickField(dto, 'timestamp', 'Timestamp'))
  return entryFromSummary(phase, {
    AtUtc: timestamp && !/(?:[zZ]|[+-]\d\d:?\d\d)$/.test(timestamp) ? `${timestamp}Z` : timestamp,
    SessionId: pickField(dto, 'sessionId', 'SessionId'),
    Level: pickField(dto, 'level', 'Level'),
    Message: pickField(dto, 'message', 'Message'),
    Payload: pickField(dto, 'payload', 'Payload') ?? {}
  })
}

/**
 * Merges timeline lists (stored history, the per-phase summary, live reports): newest first, each
 * report once (same phase, session and time); a richer entry (with payload detail) wins.
 */
export function mergeTimelines(...lists: Array<AgentLifecycleTimelineEntry[] | undefined>): AgentLifecycleTimelineEntry[] {
  const byKey = new Map<string, AgentLifecycleTimelineEntry>()
  const detail = (e: AgentLifecycleTimelineEntry) => [e.agentVersion, e.previousCause, e.crash, e.downtimeSeconds, e.stopInitiatedBy].filter(v => v !== null).length
  for (const list of lists) {
    for (const entry of list ?? []) {
      const key = `${entry.phase}|${entry.sessionId ?? ''}|${Date.parse(entry.at ?? '') || entry.at}`
      const existing = byKey.get(key)
      if (!existing || detail(entry) > detail(existing)) byKey.set(key, entry)
    }
  }
  return [...byKey.values()].sort(byTimeDesc)
}

/** A live `AgentLifecycleChanged` event as a timeline entry (the hub payload carries no crash detail). */
export function timelineEntryFromEvent(event: AgentLifecycleEvent): AgentLifecycleTimelineEntry {
  return {
    phase: event.phase ?? 'unknown',
    at: event.at ?? null,
    sessionId: event.sessionId ?? null,
    level: event.level ?? null,
    message: event.message ?? null,
    agentVersion: null,
    previousClassification: event.previousRunClassification ?? null,
    previousCause: null,
    previousInitiator: null,
    previousInitiatedBy: null,
    downtimeSeconds: null,
    crash: null,
    stopReason: event.stopReason ?? null,
    stopInitiator: event.stopInitiator ?? null,
    stopInitiatedBy: null,
    isLastWill: event.phase === 'connection_lost'
  }
}

/**
 * Adds a live entry to a timeline (newest first, at most `limit`); an entry already present
 * (same phase, session and time) is not added twice.
 */
export function mergeTimelineEntry(timeline: AgentLifecycleTimelineEntry[] | undefined, entry: AgentLifecycleTimelineEntry, limit = 20): AgentLifecycleTimelineEntry[] {
  const list = timeline ?? []
  if (list.some(e => e.phase === entry.phase && e.sessionId === entry.sessionId && e.at === entry.at)) return list
  return [entry, ...list].sort(byTimeDesc).slice(0, limit)
}

/** "4 min", "2 h 5 min", "3 d 1 h" for a downtime in seconds. */
export function formatDowntime(seconds: number | null | undefined): string {
  if (seconds === null || seconds === undefined || !Number.isFinite(seconds) || seconds < 0) return ''
  if (seconds < 60) return `${Math.round(seconds)} s`
  const minutes = Math.floor(seconds / 60)
  if (minutes < 60) return `${minutes} min`
  const hours = Math.floor(minutes / 60)
  if (hours < 24) return `${hours} h ${minutes % 60} min`
  return `${Math.floor(hours / 24)} d ${hours % 24} h`
}
