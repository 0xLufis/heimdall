import { addTicketToStore, type MaintenanceTicket } from './ticketsStore'
import type { MachineRaisedTicketRequest } from './machineRaisedTickets'

/**
 * Infrastructure Alert Auto-Ticketing Engine.
 * Automatically generates maintenance tickets when infrastructure thresholds
 * are breached. Implements deduplication windowing to prevent duplicate tickets
 * during persistent or flapping infrastructure events.
 */

export type InfraAlertType =
  | 'agent_communication_loss'
  | 'controller_unreachable'
  | 'disk_spool_critical'
  | 'certificate_expiring'
  | 'memory_threshold_exceeded'
  | 'network_degradation'

export interface InfraAlert {
  alertType: InfraAlertType
  machineIdentifier: string
  hostname: string
  severity: 'Critical' | 'High' | 'Medium' | 'Low'
  message: string
  metricValue?: number
  thresholdValue?: number
  detectedAt: string
}

export interface InfraTicketResult {
  generated: boolean
  ticketId?: string
  ticketNumber?: string
  reason: string
  deduplicatedWith?: string
}

const ALERT_PRIORITY_MAP: Record<InfraAlertType, { priority: MaintenanceTicket['priority']; department: string; slaHours: number }> = {
  agent_communication_loss: { priority: 'Critical', department: 'IT', slaHours: 4 },
  controller_unreachable: { priority: 'Critical', department: 'Controls', slaHours: 2 },
  disk_spool_critical: { priority: 'High', department: 'IT', slaHours: 8 },
  certificate_expiring: { priority: 'Medium', department: 'IT', slaHours: 48 },
  memory_threshold_exceeded: { priority: 'High', department: 'Controls', slaHours: 8 },
  network_degradation: { priority: 'Medium', department: 'IT', slaHours: 24 }
}

const ALERT_TITLE_MAP: Record<InfraAlertType, string> = {
  agent_communication_loss: 'Edge Agent Communication Loss',
  controller_unreachable: 'Industrial Controller Unreachable',
  disk_spool_critical: 'Offline Spool Disk Space Critical',
  certificate_expiring: 'Client Certificate Approaching Expiration',
  memory_threshold_exceeded: 'Agent Process Memory Threshold Exceeded',
  network_degradation: 'Network Degradation Detected'
}

/** Deduplication window: 15 minutes */
const DEDUP_WINDOW_MS = 15 * 60 * 1000

/**
 * Tracks recent alerts to prevent duplicate ticket creation during flapping.
 * Key: `${organizationId}:${alertType}:${machineIdentifier}` (per organisation, so one tenant's
 * alert neither suppresses nor reveals another's ticket), Value: { ticketId, timestamp }
 */
const recentAlerts = new Map<string, { ticketId: string; ticketNumber: string; timestamp: number }>()

function dedupKeyOf(alert: InfraAlert, organizationId: string | null): string {
  return `${organizationId ?? ''}:${alert.alertType}:${alert.machineIdentifier}`
}

/** The deduplicated result when a ticket for the same alert was raised within the window, else null. */
function deduplicated(dedupKey: string, now: number): InfraTicketResult | null {
  const existing = recentAlerts.get(dedupKey)
  if (!existing || (now - existing.timestamp) >= DEDUP_WINDOW_MS) return null
  return {
    generated: false,
    reason: `Deduplicated: existing ticket ${existing.ticketNumber} covers this alert (within ${Math.round(DEDUP_WINDOW_MS / 60000)}m dedup window)`,
    deduplicatedWith: existing.ticketNumber
  }
}

/** Alarm code an infrastructure alert raises a machine ticket with (`INFRA-DISK-SPOOL-CRITICAL`). */
export function infraAlarmCode(alertType: InfraAlertType): string {
  return `INFRA-${alertType.replace(/_/g, '-').toUpperCase()}`
}

function alertDescription(alert: InfraAlert): string {
  return `${alert.message}\n\nDetected: ${alert.detectedAt}\nMetric: ${alert.metricValue ?? 'N/A'} (Threshold: ${alert.thresholdValue ?? 'N/A'})`
}

/** Raises a ticket in the backend and reads its number back; supplied by the route (session + service key). */
export type BackendInfraTicketRaiser = (request: MachineRaisedTicketRequest) => Promise<{ ticketId: string; ticketNumber: string }>

/**
 * Raises (or deduplicates) the ticket for an alert on a machine the backend knows
 * (`machineId`, a GUID the caller may see): `POST /api/v1/tickets/machine-raised` through `raise`,
 * which sends the BFF service key. The backend files it in the machine's organisation and assigns
 * the number; nothing is kept in the BFF ticket cache but the dedup entry.
 */
export async function evaluateInfraAlertOnBackend(
  alert: InfraAlert,
  organizationId: string | null,
  machineId: string,
  raise: BackendInfraTicketRaiser
): Promise<InfraTicketResult> {
  const dedupKey = dedupKeyOf(alert, organizationId)
  const now = Date.now()
  const dup = deduplicated(dedupKey, now)
  if (dup) return dup

  const classification = ALERT_PRIORITY_MAP[alert.alertType]
  if (!classification) return { generated: false, reason: `Unknown alert type: ${alert.alertType}` }

  const { ticketId, ticketNumber } = await raise({
    machineId,
    alarmCode: infraAlarmCode(alert.alertType),
    title: `[INFRA] ${ALERT_TITLE_MAP[alert.alertType] || alert.alertType}: ${alert.hostname}`,
    description: alertDescription(alert),
    priority: classification.priority as MachineRaisedTicketRequest['priority'],
    isLineStop: classification.priority === 'Critical',
    controllerSource: alert.hostname
  })
  recentAlerts.set(dedupKey, { ticketId, ticketNumber: ticketNumber || ticketId, timestamp: now })
  return {
    generated: true,
    ticketId,
    ticketNumber,
    reason: `Infrastructure ticket raised in the backend: ${classification.priority} priority (backend delegation assigns it)`
  }
}

/**
 * Raises (or deduplicates) a BFF-only ticket for an alert on a host the backend does not know as a
 * machine. `organizationId` is the organisation the ticket is filed in: the reporting caller's
 * (`null` for a global ticket, UNASSIGNED_ORGANIZATION when unknown).
 */
export function evaluateInfraAlert(alert: InfraAlert, organizationId: string | null): InfraTicketResult {
  const dedupKey = dedupKeyOf(alert, organizationId)
  const now = Date.now()
  const dup = deduplicated(dedupKey, now)
  if (dup) return dup

  const classification = ALERT_PRIORITY_MAP[alert.alertType]
  if (!classification) {
    return {
      generated: false,
      reason: `Unknown alert type: ${alert.alertType}`
    }
  }

  const titlePrefix = ALERT_TITLE_MAP[alert.alertType] || alert.alertType
  const nowDate = new Date()
  const randomSuffix = Math.floor(1000 + Math.random() * 9000)
  const dateStr = nowDate.toISOString().slice(0, 10).replace(/-/g, '')
  const ticketNumber = `TKT-${dateStr}-${randomSuffix}`
  const ticketId = `tkt-${Date.now()}-${randomSuffix}`

  const ticket: MaintenanceTicket & { organizationId: string | null } = {
    id: ticketId,
    organizationId,
    ticketNumber,
    stationId: alert.machineIdentifier,
    stationName: alert.hostname,
    title: `[INFRA] ${titlePrefix}: ${alert.hostname}`,
    description: alertDescription(alert),
    status: 'Open' as const,
    priority: classification.priority,
    category: 'Infrastructure',
    // The ticket enums have no infrastructure members: a system-raised `Other` issue; the
    // `InfraAutoTicket` tag and the `Infrastructure` category mark the channel.
    issueType: 'Other',
    originatorType: 'MachineAutomatic',
    isLineStop: classification.priority === 'Critical',
    responsibleDepartment: classification.department,
    tags: ['InfraAutoTicket', alert.alertType, classification.department],
    reportedByUserId: 'system-infra-monitor',
    reportedByUserName: 'Heimdall Infrastructure Monitor',
    createdAt: nowDate.toISOString(),
    updatedAt: nowDate.toISOString(),
    slaDueAt: new Date(nowDate.getTime() + classification.slaHours * 3600 * 1000).toISOString(),
    comments: [],
    attachments: [],
    changeHistory: [],
    telemetrySnapshot: {
      timestamp: alert.detectedAt,
      source: `InfraAlert-${alert.alertType}`,
      metrics: {
        alertType: alert.alertType,
        metricValue: alert.metricValue,
        thresholdValue: alert.thresholdValue
      }
    }
  }

  // A static import: the former lazy `require` threw in the ESM server bundle and was swallowed, so
  // no infrastructure ticket ever reached the store.
  addTicketToStore(ticket)

  // Record for deduplication
  recentAlerts.set(dedupKey, { ticketId, ticketNumber, timestamp: now })

  return {
    generated: true,
    ticketId,
    ticketNumber,
    reason: `Infrastructure ticket generated: ${classification.priority} priority, assigned to ${classification.department}`
  }
}

export function clearDedupWindow(): void {
  recentAlerts.clear()
}
