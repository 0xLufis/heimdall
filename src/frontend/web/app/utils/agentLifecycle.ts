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
  const parts = [lifecycle.phase, lifecycle.message, lifecycle.stopReason && `reason: ${lifecycle.stopReason}`, lifecycle.at && new Date(lifecycle.at).toLocaleString()]
  return parts.filter(Boolean).join(' - ')
}
