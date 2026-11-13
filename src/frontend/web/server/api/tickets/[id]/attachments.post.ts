import { defineEventHandler, readBody, createError } from 'h3'
import { addAttachmentToTicket, type TicketAttachment } from '../../../utils/ticketsStore'
import { requireTicketForCaller, ticketCallerFor } from '../../../utils/ticketAccess'

export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) {
    throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  }

  const body = await readBody(event)
  if (!body || !body.fileName) {
    throw createError({ statusCode: 400, statusMessage: 'fileName is required' })
  }

  // Read as the caller (backend tenant filter); 404 when unknown or not theirs, never a placeholder.
  const caller = await ticketCallerFor(event)
  const ticket = await requireTicketForCaller(caller, id)

  const attachment: TicketAttachment = {
    id: body.id || `att_${Date.now()}_${Math.random().toString(36).slice(2, 9)}`,
    ticketId: ticket.id,
    commentId: body.commentId || undefined,
    fileName: body.fileName,
    contentType: body.contentType || 'application/octet-stream',
    fileSize: body.fileSize || 0,
    uploadedAt: new Date().toISOString(),
    url: body.url || undefined
  }

  addAttachmentToTicket(caller.scope, ticket.id, attachment)

  return {
    success: true,
    attachment,
    ticket
  }
})
