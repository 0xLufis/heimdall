import { defineEventHandler, createError } from 'h3'
import { requireTicketForCaller, ticketCallerFor } from '../../../utils/ticketAccess'
import { isGuid } from '../../../utils/ticketsStore'
import { backendFetch } from '../../../utils/backendFetch'

/**
 * Machine service journal entries linked to the ticket (backend `GET /api/v1/tickets/{id}/service-logs`,
 * newest first, read as the caller). BFF-only tickets have none.
 */
export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  const ticket = await requireTicketForCaller(await ticketCallerFor(event), id)
  if (!isGuid(ticket.id)) return []
  return backendFetch<unknown[]>(event, `tickets/${encodeURIComponent(ticket.id)}/service-logs`)
})
