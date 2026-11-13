import { defineEventHandler, createError } from 'h3'
import { isGuid } from '../../../../utils/ticketsStore'
import { proxyToBackend } from '../../../../utils/backendProxy'

/**
 * An attachment's content, streamed from the backend as the caller (tenant filter on the ticket;
 * served as a download with `X-Content-Type-Options: nosniff`).
 */
export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  const attachmentId = event.context.params?.attachmentId
  if (!isGuid(id) || !isGuid(attachmentId)) throw createError({ statusCode: 404, statusMessage: 'Attachment not found' })
  return proxyToBackend(event, 'v1', `tickets/${id}/attachments/${attachmentId}`, 'TicketAttachment')
})
