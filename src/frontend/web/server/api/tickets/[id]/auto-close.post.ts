import { defineEventHandler, readBody, createError } from 'h3'
import { autoCloseTicketInStore, findTicketById } from '../../../utils/ticketsStore'
import { backendAuthHeaders } from '../../../utils/backendProxy'
import { runBackendTicketTransition } from '../../../utils/ticketBackendTransition'

/**
 * Closes a ticket because the machine cleared the fault. The backend is the system of record: it
 * closes the ticket, writes the history entry and the transition comment, and the BFF caches the
 * ticket it returns. Only a ticket the backend does not know (or an unreachable backend) is closed
 * in the BFF store, which then writes the history itself - never both.
 */
export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) {
    throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  }

  const body = (await readBody(event).catch(() => ({}))) || {}
  const clearedReason = body.clearedReason || body.reason || 'Machine fault condition cleared'

  const result = await runBackendTicketTransition(id, 'auto-close', {
    machineId: body.machineId,
    controllerId: body.controllerId,
    clearedReason,
    resolutionNotes: body.resolutionNotes
  }, await backendAuthHeaders(event))
  if (result.kind === 'applied') return { success: true, ticket: result.ticket }

  if (!findTicketById(id)) {
    throw createError({ statusCode: 404, statusMessage: `Ticket with ID '${id}' not found` })
  }
  const updated = autoCloseTicketInStore(id, {
    machineId: body.machineId,
    controllerId: body.controllerId,
    clearedReason,
    resolutionNotes: body.resolutionNotes
  })
  if (!updated) {
    throw createError({ statusCode: 404, statusMessage: 'Ticket not found' })
  }
  return { success: true, ticket: updated, backendSynced: false }
})
