import type { TicketAttachment } from '~/types/maintenance'

/**
 * Ticket attachments go to the backend as multipart uploads (`POST /api/tickets/{id}/attachments`,
 * field `file`, optional `commentId`; 10 MB each). The uploaders keep a picked file as a data URL
 * for the preview until the ticket exists; this turns it back into a file.
 */

/** File types the backend stores for tickets (StoredFilePolicy.TicketAttachments). */
export const TICKET_ATTACHMENT_IMAGE_TYPES = ['image/png', 'image/jpeg', 'image/webp', 'image/gif'] as const
export const MAX_TICKET_ATTACHMENT_BYTES = 10 * 1024 * 1024

/** A `data:` URL's bytes as a Blob; null for anything else (an already stored attachment's URL). */
export function dataUrlToBlob(dataUrl: string): Blob | null {
  const match = /^data:([^;,]*)(;base64)?,(.*)$/s.exec(dataUrl)
  if (!match) return null
  const [, type, base64, payload] = match
  if (base64) {
    const binary = atob(payload!)
    const bytes = new Uint8Array(binary.length)
    for (let i = 0; i < binary.length; i++) bytes[i] = binary.charCodeAt(i)
    return new Blob([bytes], { type: type || 'application/octet-stream' })
  }
  return new Blob([decodeURIComponent(payload!)], { type: type || 'text/plain' })
}

/** The multipart body for one picked attachment; null when it holds no file content. */
export function ticketAttachmentFormData(att: Pick<TicketAttachment, 'fileName' | 'contentType' | 'url'>, commentId?: string): FormData | null {
  const blob = att.url ? dataUrlToBlob(att.url) : null
  if (!blob) return null
  const form = new FormData()
  form.append('file', new File([blob], att.fileName || 'attachment', { type: att.contentType || blob.type }))
  if (commentId) form.append('commentId', commentId)
  return form
}

/** Uploads one picked attachment to a ticket; returns the stored attachment (content URL on the BFF). */
export async function uploadTicketAttachment(ticketId: string, att: TicketAttachment, commentId?: string): Promise<TicketAttachment | null> {
  const body = ticketAttachmentFormData(att, commentId)
  if (!body) return null
  const res = await $fetch<{ attachment: TicketAttachment }>(`/api/tickets/${encodeURIComponent(ticketId)}/attachments`, { method: 'POST', body })
  return res.attachment
}
