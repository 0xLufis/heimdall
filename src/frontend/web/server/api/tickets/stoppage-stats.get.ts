import { defineEventHandler } from 'h3'
import { computeStoppageStats, listCachedTickets } from '../../utils/ticketsStore'
import { backendBaseUrl } from '../../utils/backendBaseUrl'
import { ticketCallerFor } from '../../utils/ticketAccess'

export default defineEventHandler(async (event) => {
  // Backend calls run as the caller: session bearer and the session's organisation, never raw client headers.
  const caller = await ticketCallerFor(event)
  try {
    const res: Record<string, unknown> | null = await $fetch<Record<string, unknown>>(`${backendBaseUrl()}/api/v1/tickets/stoppage-stats`, {
      headers: caller.headers
    })
    if (res && res.totalStoppageMinutesThisWeek !== undefined) {
      return res
    }
  } catch {
    // Backend unreachable: the caller's own cached tickets only.
  }

  return computeStoppageStats(listCachedTickets(caller.scope))
})
