import { defineEventHandler, readBody, createError } from 'h3'
import { isGuid, qrPickupTicketInStore } from '../../../utils/ticketsStore'
import { backendBaseUrl } from '../../../utils/backendBaseUrl'
import { requireTicketForCaller, ticketCallerFor } from '../../../utils/ticketAccess'
import { contextSessionUser } from '../../../utils/authHelper'

export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) {
    throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  }

  const body = await readBody(event).catch(() => ({}))
  const sessionUser = contextSessionUser(event)
  const technician = body?.technician || sessionUser?.name || 'On-Floor Technician'

  // Read as the caller (backend tenant filter); 404 when unknown or not theirs, never a placeholder.
  const caller = await ticketCallerFor(event)
  const ticket = await requireTicketForCaller(caller, id)

  const updated = qrPickupTicketInStore(caller.scope, ticket.id, technician)
  if (!updated) {
    throw createError({ statusCode: 404, statusMessage: 'Ticket not found' })
  }

  // Mirror backend tickets to the backend as the caller after the response; a failure leaves the BFF copy only.
  if (isGuid(ticket.id)) $fetch(`${backendBaseUrl()}/api/v1/tickets/${encodeURIComponent(ticket.id)}/qr-pickup`, {
    method: 'POST',
    headers: caller.headers,
    body: { technician }
  }).catch((err: unknown) => {
    console.warn(`[tickets] backend qr-pickup of ${ticket.id} failed: ${(err as Error)?.message || err}`)
  })

  return {
    success: true,
    ticket: updated
  }
})
