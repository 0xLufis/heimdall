import type { H3Event } from 'h3'
import { backendFetch } from './backendFetch'
import { fromBackendGroup } from './machineGroupBackend'
import { getFeatureFlags } from './featureFlags'
import { loadTicketsForCaller, ticketCallerFor } from './ticketAccess'
import { buildGroupRollups, type RollupGroup, type RollupMachine, type RollupTicket } from '../../app/utils/groupRollup'

/** What the machine-group views read in one go: groups, machines, open tickets and the dedications board. */
export interface MachineGroupOverviewData {
  groups: Array<RollupGroup & Record<string, unknown>>
  machines: RollupMachine[]
  tickets: RollupTicket[]
  /** Dedication matrix (`GET /api/v1/delegation/dedications/matrix`); null when ticketing is off or it failed. */
  dedications: any | null
  ticketsAvailable: boolean
}

const slimTicket = (t: any): RollupTicket & { ticketNumber?: string; title?: string; stationName?: string; assignedTechnicianName?: string; createdAt?: string } => ({
  id: String(t.id),
  ticketNumber: t.ticketNumber,
  title: t.title,
  status: t.status,
  priority: t.priority,
  stationId: t.stationId,
  stationName: t.stationName,
  groupId: t.groupId,
  isLineStop: !!t.isLineStop,
  slaDueAt: t.slaDueAt,
  assignedTechnicianName: t.assignedTechnicianName,
  createdAt: t.createdAt
})

/**
 * Loads the overview as the caller (session bearer and organisation via `backendFetch` /
 * `ticketCallerFor`). Groups and machines are required; tickets and dedications are optional
 * (module off, backend refusal) so the tree still renders.
 */
export async function loadMachineGroupOverview(event: H3Event): Promise<MachineGroupOverviewData> {
  const ticketing = getFeatureFlags().enableTicketing
  const [groups, machines, tickets, dedications] = await Promise.all([
    backendFetch<any[]>(event, 'machinegroup'),
    backendFetch<any[]>(event, 'machine'),
    ticketing
      ? ticketCallerFor(event).then(loadTicketsForCaller).then(r => r.tickets).catch(() => null)
      : Promise.resolve(null),
    ticketing
      ? backendFetch<any>(event, 'delegation/dedications/matrix').catch(() => null)
      : Promise.resolve(null)
  ])
  return {
    groups: (Array.isArray(groups) ? groups : []).map(fromBackendGroup),
    machines: Array.isArray(machines) ? machines : [],
    tickets: (tickets ?? []).map(slimTicket),
    dedications,
    ticketsAvailable: tickets !== null
  }
}

export function overviewRollups(data: MachineGroupOverviewData) {
  return buildGroupRollups(data.groups, data.machines, data.tickets)
}
