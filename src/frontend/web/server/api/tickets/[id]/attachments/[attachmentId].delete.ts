import { defineEventHandler, createError } from 'h3'
import { isGuid, removeAttachmentFromTicket } from '../../../../utils/ticketsStore'
import { ticketScopeFor } from '../../../../utils/ticketAccess'
import { backendFetch } from '../../../../utils/backendFetch'

/** Deletes an attachment in the backend as the caller (MaintenanceOperations there), then from the cache. */
export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  const attachmentId = event.context.params?.attachmentId
  if (!isGuid(id) || !isGuid(attachmentId)) throw createError({ statusCode: 404, statusMessage: 'Attachment not found' })
  await backendFetch(event, `tickets/${id}/attachments/${attachmentId}`, { method: 'DELETE' })
  removeAttachmentFromTicket(await ticketScopeFor(event), id, attachmentId)
  return { success: true }
})
