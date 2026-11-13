import { defineEventHandler, createError } from 'h3'
import { requireTicketForCaller, ticketCallerFor } from '../../utils/ticketAccess'
import { isGuid } from '../../utils/ticketsStore'
import { applyBackendComments, fetchBackendComments } from '../../utils/ticketCommentsBackend'
import { applyBackendAttachments, fetchBackendAttachments } from '../../utils/ticketAttachmentsBackend'

export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) {
    throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  }

  // Read as the caller: the backend's tenant filter decides, never another caller's cached copy.
  const caller = await ticketCallerFor(event)
  const ticket = await requireTicketForCaller(caller, id)
  // Comments and attachments come from the backend (the cached copy only while it is unreachable).
  if (isGuid(ticket.id)) {
    // An attachment-list failure keeps the cached list rather than failing the ticket read.
    const [comments, attachments] = await Promise.all([fetchBackendComments(caller, ticket.id), fetchBackendAttachments(caller, ticket.id).catch(() => null)])
    if (comments) applyBackendComments(ticket, comments)
    if (attachments) applyBackendAttachments(ticket, attachments)
  }
  return { ticket }
})
