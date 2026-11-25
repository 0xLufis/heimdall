import { defineEventHandler, readMultipartFormData, createError, getHeader } from 'h3'
import { addAttachmentToTicket, isGuid } from '../../../utils/ticketsStore'
import { requireTicketForCaller, ticketCallerFor } from '../../../utils/ticketAccess'
import { MAX_TICKET_ATTACHMENT_BYTES, uploadBackendAttachment } from '../../../utils/ticketAttachmentsBackend'

/**
 * Uploads one attachment (multipart/form-data: `file`, optional `commentId`) to the backend as the
 * caller. The backend stores the content and checks type, size and count; the BFF only remembers the
 * comment it belongs to. BFF-only tickets (dev / demo, non-GUID ids) take no attachments.
 */
export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })

  const length = Number(getHeader(event, 'content-length') || 0)
  if (length > MAX_TICKET_ATTACHMENT_BYTES + 64 * 1024) {
    throw createError({ statusCode: 413, statusMessage: 'Attachments are limited to 10 MB.' })
  }
  const parts = await readMultipartFormData(event)
  const file = parts?.find(p => p.name === 'file' && p.filename)
  if (!file) throw createError({ statusCode: 400, statusMessage: 'A multipart field \'file\' is required.' })
  if (file.data.length > MAX_TICKET_ATTACHMENT_BYTES) {
    throw createError({ statusCode: 413, statusMessage: 'Attachments are limited to 10 MB.' })
  }
  const commentId = parts?.find(p => p.name === 'commentId')?.data.toString('utf8').trim() || undefined

  // Read as the caller (backend tenant filter); 404 when unknown or not theirs.
  const caller = await ticketCallerFor(event)
  const ticket = await requireTicketForCaller(caller, id)
  if (!isGuid(ticket.id)) {
    throw createError({ statusCode: 409, statusMessage: 'Attachments are stored with backend tickets only.' })
  }

  const attachment = await uploadBackendAttachment(caller, ticket.id, { data: file.data, fileName: file.filename!, contentType: file.type })
  const cached = addAttachmentToTicket(caller.scope, ticket.id, attachment, commentId)

  return { success: true, attachment: cached ?? { ...attachment, commentId } }
})
