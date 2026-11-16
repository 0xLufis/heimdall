import { defineEventHandler } from 'h3'
import { loadMachineGroupOverview, overviewRollups } from '../../utils/machineGroupOverview'
import { isOpenRollupTicket, isOverdueTicket, isRetiredMachine } from '../../../app/utils/groupRollup'

/**
 * Machine-group tree with a live roll-up per group (machines of the subtree, open / overdue / critical
 * tickets, station health) and the dedications board for the "who is dedicated" chips.
 */
export default defineEventHandler(async (event) => {
  const data = await loadMachineGroupOverview(event)
  return {
    groups: data.groups,
    rollups: overviewRollups(data),
    machineCount: data.machines.filter(m => !isRetiredMachine(m)).length,
    openTicketCount: data.tickets.filter(isOpenRollupTicket).length,
    overdueTicketCount: data.tickets.filter(t => isOverdueTicket(t)).length,
    ticketsAvailable: data.ticketsAvailable,
    dedications: data.dedications
  }
})
