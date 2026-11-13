import { defineEventHandler, readBody, createError } from 'h3'
import { findCachedTicket, retractTicketInStore } from '../../../utils/ticketsStore'
import { ticketCallerFor } from '../../../utils/ticketAccess'
import { requireUser } from '../../../utils/authz'
import { runBackendTicketTransition } from '../../../utils/ticketBackendTransition'

/**
 * Retracts a ticket (closed as raised by mistake). The backend closes it, records the history entry
 * and the comment with the signed-in caller as author, and the BFF caches the returned ticket. Only
 * a ticket unknown to the backend (or an unreachable backend) is retracted in the BFF store.
 */
export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) {
    throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  }

  const user = await requireUser(event)
  const body = (await readBody(event).catch(() => ({}))) || {}
  // A name typed at the kiosk is kept as "on behalf of"; the backend records the caller as author.
  const retractedBy = (typeof body.retractedBy === 'string' && body.retractedBy.trim()) || user.name || user.email || user.id
  const reason = body.reason || 'Retracted from terminal kiosk'

  const caller = await ticketCallerFor(event)
  const result = await runBackendTicketTransition(id, 'retract', { retractedBy, reason }, caller)
  if (result.kind === 'applied') return { success: true, ticket: result.ticket }

  // Not in the backend (BFF-only) or backend unreachable: only the caller's own cached tickets.
  const cached = findCachedTicket(caller.scope, id)
  if (!cached) {
    throw createError({ statusCode: 404, statusMessage: `Ticket with ID '${id}' not found` })
  }
  const updated = retractTicketInStore(caller.scope, cached.id, retractedBy, reason)
  if (!updated) {
    throw createError({ statusCode: 404, statusMessage: 'Ticket not found' })
  }
  return { success: true, ticket: updated, backendSynced: false }
})
