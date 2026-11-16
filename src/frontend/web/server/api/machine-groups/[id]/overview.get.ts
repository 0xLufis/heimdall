import { defineEventHandler, getRouterParam, createError } from 'h3'
import { loadMachineGroupOverview, overviewRollups } from '../../../utils/machineGroupOverview'
import { ancestorGroupIds, isOpenRollupTicket, subtreeGroupIds } from '../../../../app/utils/groupRollup'

/**
 * One machine group for its detail page: the group, its path and sub-groups (with roll-ups), the
 * machines of its subtree with their open tickets, and the dedications that apply to it.
 */
export default defineEventHandler(async (event) => {
  const id = getRouterParam(event, 'id')
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Identifier is required.' })

  const data = await loadMachineGroupOverview(event)
  const group = data.groups.find(g => g.id === id)
  if (!group) throw createError({ statusCode: 404, statusMessage: 'Machine group not found.' })

  const rollups = overviewRollups(data)
  const rollup = rollups[id]!
  const memberIds = new Set(rollup.machineIds)
  const directIds = new Set(rollup.directMachineIds)
  const subtree = new Set(subtreeGroupIds(data.groups, id))
  const openTickets = data.tickets.filter(t => isOpenRollupTicket(t) && ((t.stationId && memberIds.has(t.stationId)) || (t.groupId && subtree.has(t.groupId))))
  const byId = new Map(data.groups.map(g => [g.id, g]))

  return {
    group,
    rollup,
    path: ancestorGroupIds(data.groups, id).reverse().map(a => ({ id: a, name: byId.get(a)?.name ?? a })),
    children: data.groups.filter(g => g.parentId === id).map(g => ({ ...g, rollup: rollups[g.id] })),
    machines: data.machines
      .filter(m => memberIds.has(m.id))
      .map(m => ({
        ...m,
        isDirectMember: directIds.has(m.id),
        openTickets: openTickets.filter(t => t.stationId === m.id).length
      })),
    openTickets,
    ticketsAvailable: data.ticketsAvailable,
    dedications: data.dedications
      ? {
          personnelGroups: data.dedications.personnelGroups ?? [],
          technicians: data.dedications.technicians ?? [],
          cells: (data.dedications.cells ?? []).filter((c: any) => c.machineGroupId === id)
        }
      : null
  }
})
