import { defineEventHandler, createError } from 'h3'
import { isGuid } from '../../../utils/ticketsStore'
import { requireTicketForCaller, ticketCallerFor } from '../../../utils/ticketAccess'
import { applyBackendAttachments, fetchBackendAttachments } from '../../../utils/ticketAttachmentsBackend'

/** The ticket's attachments (backend list, read as the caller; content URLs point at the BFF). */
export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  const caller = await ticketCallerFor(event)
  const ticket = await requireTicketForCaller(caller, id)
  if (isGuid(ticket.id)) {
    const attachments = await fetchBackendAttachments(caller, ticket.id)
    if (attachments === null) throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend is currently unavailable.' })
    applyBackendAttachments(ticket, attachments)
  }
  return { attachments: ticket.attachments ?? [] }
})
