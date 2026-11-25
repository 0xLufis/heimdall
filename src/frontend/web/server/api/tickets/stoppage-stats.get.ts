import { defineEventHandler } from 'h3'
import { backendRequest } from '../../utils/backendFetch'
import { ticketCallerFor } from '../../utils/ticketAccess'

/**
 * Line-stop statistics of the last week (`GET /api/v1/tickets/stoppage-stats` as the caller). A refusal or failure is
 * passed on (`backendError`); there is no answer from the BFF's ticket cache, which only decorates backend tickets.
 */
export default defineEventHandler(async (event) => {
  const caller = await ticketCallerFor(event)
  return await backendRequest<Record<string, unknown>>(event, 'tickets/stoppage-stats', caller.headers)
})
