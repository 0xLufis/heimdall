import { defineEventHandler, readBody, createError } from 'h3'
import {
  autoCloseTicketInStore,
  findTicketById,
  fetchAndCacheBackendTicket
} from '../../../utils/ticketsStore'
import { backendAuthHeaders } from '../../../utils/backendProxy'

export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) {
    throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  }

  const body = (await readBody(event).catch(() => ({}))) || {}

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

  const updated = autoCloseTicketInStore(id, {
    machineId: body.machineId,
    controllerId: body.controllerId,
    clearedReason: body.clearedReason || body.reason,
    resolutionNotes: body.resolutionNotes
  })

  if (!updated) {
    throw createError({ statusCode: 404, statusMessage: 'Ticket not found' })
  }

  // Sync with backend if available
  const backendBase = process.env.BACKEND_API_URL || 'http://localhost:5099'
  $fetch(`${backendBase}/api/v1/tickets/${id}/auto-close`, {
    method: 'POST',
    headers: authHeaders,
    body: {
      machineId: body.machineId,
      controllerId: body.controllerId,
      clearedReason: body.clearedReason || 'Machine fault condition cleared',
      resolutionNotes: body.resolutionNotes
    }
  }).catch(() => {
    if (backendBase.includes('5099')) {
      $fetch(`http://localhost:5001/api/v1/tickets/${id}/auto-close`, {
        method: 'POST',
        headers: authHeaders,
        body: {
          machineId: body.machineId,
          controllerId: body.controllerId,
          clearedReason: body.clearedReason || 'Machine fault condition cleared'
        }
      }).catch(() => {})
    }
  })

  return {
    success: true,
    ticket: updated
  }
})
