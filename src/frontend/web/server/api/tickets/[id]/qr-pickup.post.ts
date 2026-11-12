import { defineEventHandler, readBody, createError } from 'h3'
import {
  qrPickupTicketInStore,
  findTicketById,
  fetchAndCacheBackendTicket
} from '../../../utils/ticketsStore'
import { backendAuthHeaders } from '../../../utils/backendProxy'

export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) {
    throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  }

  const body = await readBody(event).catch(() => ({}))
  const sessionUser = (event.context as any)?.auth?.user
  const technician = body?.technician || sessionUser?.name || 'On-Floor Technician'

  // Backend calls run as the caller: session bearer and the session's organisation, never raw client headers.
  const authHeaders = await backendAuthHeaders(event)
  let ticket = findTicketById(id)
  if (!ticket) {
    ticket = await fetchAndCacheBackendTicket(id, authHeaders)
  }
  if (!ticket) {
    // Unknown here and in the backend: 404, never a placeholder ticket.
    throw createError({ statusCode: 404, statusMessage: `Ticket with ID '${id}' not found` })
  }

  const updated = qrPickupTicketInStore(id, technician)
  if (!updated) {
    throw createError({ statusCode: 404, statusMessage: 'Ticket not found' })
  }

  const backendBase = process.env.BACKEND_API_URL || 'http://localhost:5099'
  $fetch(`${backendBase}/api/v1/tickets/${id}/qr-pickup`, {
    method: 'POST',
    headers: authHeaders,
    body: { technician }
  }).catch(() => {
    if (backendBase.includes('5099')) {
      $fetch(`http://localhost:5001/api/v1/tickets/${id}/qr-pickup`, {
        method: 'POST',
        headers: authHeaders,
        body: { technician }
      }).catch(() => {})
    }
  })

  return {
    success: true,
    ticket: updated
  }
})
