import { createError } from 'h3'
import { backendBaseUrl } from './backendBaseUrl'
import type { TicketCaller } from './ticketAccess'
import type { MaintenanceTicket, TicketAttachment } from './ticketsStore'
import { asFetchError } from '../../app/utils/fetchError'
import { BACKEND_FETCH_TIMEOUT_MS } from './backendError'

/**
 * Ticket attachments are stored by the backend (`/api/v1/tickets/{id}/attachments`: multipart field
 * `file`, 10 MB, PNG/JPEG/WebP/GIF/PDF/TXT/LOG/CSV/JSON, 20 per ticket) and read as the caller. The
 * BFF keeps no file content; its cache only remembers which comment an attachment was posted with
 * (the backend has no column for that). The browser downloads the content from the backend directly
 * (`/api/v1/tickets/{id}/attachments/{attachmentId}` on the web origin, as the signed-in user).
 */

/** Largest attachment the backend accepts (StoredFilePolicy.TicketAttachments). */
export const MAX_TICKET_ATTACHMENT_BYTES = 10 * 1024 * 1024

/** Web-origin path of an attachment's content (the backend's download endpoint). */
export function ticketAttachmentUrl(ticketId: string, attachmentId: string): string {
  return `/api/v1/tickets/${encodeURIComponent(ticketId)}/attachments/${encodeURIComponent(attachmentId)}`
}

/** Backend `StoredFileDto` → BFF attachment (the url is the web-origin download path, never the backend's address). */
export function fromBackendAttachment(raw: any, ticketId: string): TicketAttachment & { sha256?: string; createdBy?: string } {
  const id = String(raw?.id ?? raw?.Id ?? '')
  return {
    id,
    ticketId,
    fileName: String(raw?.fileName ?? raw?.FileName ?? 'file'),
    contentType: String(raw?.contentType ?? raw?.ContentType ?? 'application/octet-stream'),
    fileSize: Number(raw?.sizeBytes ?? raw?.SizeBytes ?? 0),
    uploadedAt: String(raw?.createdAt ?? raw?.CreatedAt ?? new Date().toISOString()),
    url: ticketAttachmentUrl(ticketId, id),
    sha256: raw?.sha256 ?? raw?.Sha256 ?? undefined,
    createdBy: raw?.createdBy ?? raw?.CreatedBy ?? undefined
  }
}

function statusOf(err: any): number {
  return Number(err?.response?.status ?? err?.statusCode ?? err?.status) || 0
}

/** The backend's attachments of a ticket as the caller; null when the backend cannot be reached. */
export async function fetchBackendAttachments(caller: TicketCaller, ticketId: string): Promise<TicketAttachment[] | null> {
  try {
    const raw = await $fetch<unknown>(`${backendBaseUrl()}/api/v1/tickets/${encodeURIComponent(ticketId)}/attachments`, { headers: caller.headers, timeout: BACKEND_FETCH_TIMEOUT_MS })
    return Array.isArray(raw) ? raw.map(r => fromBackendAttachment(r, ticketId)) : null
  } catch (err) {
    const status = statusOf(err)
    if (status === 401 || status === 403 || status === 404) {
      throw createError({ statusCode: status, statusMessage: status === 404 ? `Ticket with ID '${ticketId}' not found` : 'The backend refused the attachment read.' })
    }
    return null
  }
}

/** Uploads one file to the backend as the caller; backend refusals (400 type, 409 too many, 413 size, 403) keep their status. */
export async function uploadBackendAttachment(
  caller: TicketCaller,
  ticketId: string,
  file: { data: Uint8Array; fileName: string; contentType?: string }
): Promise<TicketAttachment> {
  const form = new FormData()
  form.append('file', new Blob([file.data as BlobPart], { type: file.contentType || 'application/octet-stream' }), file.fileName)
  try {
    const raw = await $fetch<unknown>(`${backendBaseUrl()}/api/v1/tickets/${encodeURIComponent(ticketId)}/attachments`, {
      method: 'POST',
      headers: caller.headers,
      body: form,
      timeout: 30000
    })
    return fromBackendAttachment(raw, ticketId)
  } catch (caught) {
    const err = asFetchError(caught)
    const status = statusOf(caught)
    if (status >= 400 && status < 500) {
      throw createError({ statusCode: status, statusMessage: err?.data?.message || err?.data?.title || 'The backend rejected the attachment.' })
    }
    throw createError({ statusCode: 502, statusMessage: 'The Heimdall backend is unavailable; the attachment was not stored.' })
  }
}

/**
 * The ticket's attachments: the backend's list, each tagged with the comment it was posted with
 * (from the cache), and the comments' attachment lists rebuilt from it. Attachments the backend
 * no longer lists (deleted elsewhere) disappear from the comments too.
 */
export function applyBackendAttachments(ticket: MaintenanceTicket, attachments: TicketAttachment[]): void {
  const commentOf = new Map((ticket.attachments ?? []).filter(a => a.commentId).map(a => [a.id, a.commentId!]))
  ticket.attachments = attachments.map(a => (commentOf.has(a.id) ? { ...a, commentId: commentOf.get(a.id) } : a))
  for (const comment of ticket.comments ?? []) {
    const own = ticket.attachments.filter(a => a.commentId === comment.id)
    if (own.length > 0) comment.attachments = own
    else delete comment.attachments
  }
}
