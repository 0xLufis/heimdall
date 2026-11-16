/**
 * Live status roll-up of machine groups: which machines (stations) belong to a group and its sub-groups,
 * and what their open tickets and statuses add up to. Pure functions shared by the BFF
 * (`/api/machine-groups/overview`) and the grouping views, so the counts are the same everywhere.
 */

/** The machine fields the roll-up reads (backend `MachineDto`). */
export interface RollupMachine {
  id: string
  name?: string
  customIdentifier?: string
  machineType?: string | null
  technologies?: string[] | null
  status?: string | null
  groupId?: string | null
  subLineGroupId?: string | null
  lineGroupId?: string | null
  projectGroupId?: string | null
  businessUnitGroupId?: string | null
}

/** The machine-group fields the roll-up reads (UI model from `fromBackendGroup`). */
export interface RollupGroup {
  id: string
  name: string
  parentId?: string | null
  groupType?: string | null
  machineIds?: string[]
  technologyKey?: string | null
}

/** The ticket fields the roll-up reads. */
export interface RollupTicket {
  id: string
  status?: string
  priority?: string
  stationId?: string
  groupId?: string
  isLineStop?: boolean
  slaDueAt?: string
}

export interface StationHealth {
  /** Status `active` and no open line-stop / critical ticket. */
  running: number
  maintenance: number
  /** Stations with an open line-stop or critical ticket. */
  alarm: number
  /** Idle, inactive, offline or unknown. */
  other: number
}

export interface GroupRollup {
  groupId: string
  /** Machines that belong to the group itself. */
  directMachineIds: string[]
  /** Machines of the group and all its sub-groups. */
  machineIds: string[]
  openTickets: number
  overdueTickets: number
  criticalTickets: number
  lineStops: number
  health: StationHealth
}

const CLOSED = new Set(['Resolved', 'Closed', 'Cancelled'])
const RETIRED = new Set(['decommissioned', 'dismantled'])

export const isOpenRollupTicket = (t: RollupTicket) => !CLOSED.has(t.status || '')

/** Decommissioned and dismantled stations are left out of every roll-up. */
export const isRetiredMachine = (m: RollupMachine) => RETIRED.has((m.status || 'active').toLowerCase())

export function isOverdueTicket(t: RollupTicket, now: Date = new Date()): boolean {
  return isOpenRollupTicket(t) && !!t.slaDueAt && new Date(t.slaDueAt).getTime() < now.getTime()
}

const sameText = (a?: string | null, b?: string | null) => !!a && !!b && a.toLowerCase() === b.toLowerCase()

/** Whether a machine belongs to a group itself (explicit member, hierarchy column, or technology fleet). */
export function machineInGroup(group: RollupGroup, machine: RollupMachine): boolean {
  if (group.machineIds?.includes(machine.id)) return true
  if ([machine.groupId, machine.subLineGroupId, machine.lineGroupId, machine.projectGroupId, machine.businessUnitGroupId].includes(group.id)) return true
  if (group.groupType === 'Technological' && group.technologyKey) {
    return sameText(machine.machineType, group.technologyKey) || (machine.technologies ?? []).some(t => sameText(t, group.technologyKey))
  }
  return false
}

/** Group ids per parent (cycle-safe consumers below). */
function childrenOf(groups: readonly RollupGroup[]): Map<string, string[]> {
  const map = new Map<string, string[]>()
  for (const g of groups) {
    if (!g.parentId) continue
    const list = map.get(g.parentId) ?? []
    list.push(g.id)
    map.set(g.parentId, list)
  }
  return map
}

/** Ids of a group and every group below it. */
export function subtreeGroupIds(groups: readonly RollupGroup[], rootId: string): string[] {
  const children = childrenOf(groups)
  const seen = new Set<string>()
  const queue = [rootId]
  while (queue.length) {
    const id = queue.pop()!
    if (seen.has(id)) continue
    seen.add(id)
    queue.push(...(children.get(id) ?? []))
  }
  return [...seen]
}

/** Ids of a group's ancestors, nearest first (cycle-safe; stops at a parent that is not in the list). */
export function ancestorGroupIds(groups: readonly RollupGroup[], groupId: string): string[] {
  const byId = new Map(groups.map(g => [g.id, g]))
  const result: string[] = []
  const seen = new Set([groupId])
  let parent = byId.get(groupId)?.parentId
  while (parent && byId.has(parent) && !seen.has(parent)) {
    result.push(parent)
    seen.add(parent)
    parent = byId.get(parent)?.parentId
  }
  return result
}

/** Roll-ups for every group: machines of its subtree and their open tickets / health. */
export function buildGroupRollups(
  groups: readonly RollupGroup[],
  machines: readonly RollupMachine[],
  tickets: readonly RollupTicket[],
  now: Date = new Date()
): Record<string, GroupRollup> {
  const liveMachines = machines.filter(m => !isRetiredMachine(m))
  const direct = new Map<string, string[]>()
  for (const g of groups) direct.set(g.id, liveMachines.filter(m => machineInGroup(g, m)).map(m => m.id))

  const openTickets = tickets.filter(isOpenRollupTicket)
  const ticketsByMachine = new Map<string, RollupTicket[]>()
  for (const t of openTickets) {
    if (!t.stationId) continue
    const list = ticketsByMachine.get(t.stationId) ?? []
    list.push(t)
    ticketsByMachine.set(t.stationId, list)
  }
  const machineById = new Map(liveMachines.map(m => [m.id, m]))

  const result: Record<string, GroupRollup> = {}
  for (const g of groups) {
    const subtree = subtreeGroupIds(groups, g.id)
    const ids = new Set<string>()
    for (const id of subtree) for (const m of direct.get(id) ?? []) ids.add(m)

    // Tickets of the subtree's machines, plus tickets filed against one of its groups directly.
    const subtreeSet = new Set(subtree)
    const groupTickets = new Map<string, RollupTicket>()
    for (const m of ids) for (const t of ticketsByMachine.get(m) ?? []) groupTickets.set(t.id, t)
    for (const t of openTickets) if (t.groupId && subtreeSet.has(t.groupId)) groupTickets.set(t.id, t)
    const list = [...groupTickets.values()]

    const health: StationHealth = { running: 0, maintenance: 0, alarm: 0, other: 0 }
    for (const id of ids) {
      const machine = machineById.get(id)!
      const alarming = (ticketsByMachine.get(id) ?? []).some(t => t.isLineStop || t.priority === 'Critical')
      const status = (machine.status || 'active').toLowerCase()
      if (alarming) health.alarm++
      else if (status === 'active') health.running++
      else if (status === 'maintenance') health.maintenance++
      else health.other++
    }

    result[g.id] = {
      groupId: g.id,
      directMachineIds: direct.get(g.id) ?? [],
      machineIds: [...ids],
      openTickets: list.length,
      overdueTickets: list.filter(t => isOverdueTicket(t, now)).length,
      criticalTickets: list.filter(t => t.priority === 'Critical').length,
      lineStops: list.filter(t => t.isLineStop).length,
      health
    }
  }
  return result
}
