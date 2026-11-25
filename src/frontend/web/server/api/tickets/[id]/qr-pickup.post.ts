import { defineEventHandler, readBody, createError } from 'h3'
import { backendRequest } from '../../../utils/backendFetch'
import { cacheBackendTicket, requireTicketForCaller, ticketCallerFor } from '../../../utils/ticketAccess'
import { contextSessionUser } from '../../../utils/authHelper'

/**
 * Picks a ticket up by its QR code (`POST /api/v1/tickets/{id}/qr-pickup` as the caller: In progress, reaction time).
 * The backend write is awaited: a refusal (403, 404, 409, ...) or failure is passed on (`backendError`) and nothing
 * is answered as done before the backend accepted it. The answer is the backend's ticket, merged into the cache.
 */
export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) {
    throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  }

  const body = await readBody(event).catch(() => ({}))
  const sessionUser = contextSessionUser(event)
  // The technician named in the request, else the signed-in user; never a placeholder name.
  const technician = (typeof body?.technician === 'string' && body.technician.trim()) || sessionUser?.name || sessionUser?.email || sessionUser?.id

  // Read as the caller (backend tenant filter); 404 when unknown or not theirs, never a placeholder.
  const caller = await ticketCallerFor(event)
  const ticket = await requireTicketForCaller(caller, id)
  if (!technician) throw createError({ statusCode: 400, statusMessage: 'A technician is required.' })

  const raw = await backendRequest<Record<string, unknown>>(event, `tickets/${encodeURIComponent(ticket.id)}/qr-pickup`, caller.headers, {
    method: 'POST',
    body: { technician },
    retry: 0,
    unavailableMessage: 'The Heimdall backend is unavailable; the ticket was not picked up.'
  })
  if (!raw || !(raw.id || raw.Id)) {
    throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend did not return the ticket.' })
  }

  return {
    success: true,
    ticket: cacheBackendTicket(caller, raw)
  }
})
