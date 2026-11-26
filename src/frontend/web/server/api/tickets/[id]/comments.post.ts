import { defineEventHandler, readBody, createError } from 'h3'
import { addCommentToTicket, type TicketComment } from '../../../utils/ticketsStore'
import { requireTicketForCaller, ticketCallerFor } from '../../../utils/ticketAccess'
import { backendCommentContent, claimStatusTransition, postBackendComment } from '../../../utils/ticketCommentsBackend'
import { fetchBackendAttachments } from '../../../utils/ticketAttachmentsBackend'
import { contextSessionUser } from '../../../utils/authHelper'

/**
 * Adds a comment as the signed-in user. Backend tickets: stored by the backend
 * (`POST /api/v1/tickets/{id}/comments`, author = the session user, not the request body); the cache
 * keeps the comment with its transition / attachment links. BFF-only tickets keep it locally.
 *
 * Security review r10 D-4: the decorations are not taken from the body as sent. A `transition` is kept only when it
 * is the status change the caller just made on this ticket (`claimStatusTransition`), with the caller as actor and
 * no reason; `attachments` only as ids of attachments the backend lists for this ticket, rebuilt from the backend's
 * list (name, type, size, link). `content` is at most the backend's 10,000 characters.
 */
/** The backend's `CreateTicketCommentDto.MaxContentLength`. */
const MAX_COMMENT_CHARS = 10_000
/** Most attachment ids one comment links (the backend's per-upload limit). */
const MAX_COMMENT_ATTACHMENTS = 20
export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) {
    throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  }

  const body = await readBody(event)
  if (!body) {
    throw createError({ statusCode: 400, statusMessage: 'Request body is required' })
  }

  // Read as the caller (backend tenant filter); 404 when unknown or not theirs, never a placeholder.
  const caller = await ticketCallerFor(event)
  const ticket = await requireTicketForCaller(caller, id)

  const sessionUser = contextSessionUser(event)
  if (!sessionUser?.id) {
    throw createError({ statusCode: 401, statusMessage: 'Unauthorized: Authentication required' })
  }
  if (typeof body.content === 'string' && body.content.length > MAX_COMMENT_CHARS) {
    throw createError({ statusCode: 400, statusMessage: `A comment has at most ${MAX_COMMENT_CHARS} characters.` })
  }
  const actor = sessionUser.name || sessionUser.email || sessionUser.id
  const transition = claimStatusTransition(ticket.id, sessionUser.id, actor, body.transition)
  const attachments = await listedAttachments(caller, ticket.id, body.attachments)
  const content = backendCommentContent(body.content, transition, attachments)
  if (!content) {
    throw createError({ statusCode: 400, statusMessage: 'Comment content is required.' })
  }

  // Stored by the backend first; the cache keeps only the decorations (author id, transition, attachment links).
  const stored = await postBackendComment(caller, ticket.id, content)
  const comment: TicketComment = { ...stored, authorUserId: sessionUser.id, ...(transition ? { transition } : {}), ...(attachments ? { attachments } : {}) }
  addCommentToTicket(caller.scope, ticket.id, comment)

  return { success: true, comment, ticket }
})

/** The attachments named by id in `requested` that the backend lists for the ticket, as the backend lists them. */
async function listedAttachments(caller: Parameters<typeof fetchBackendAttachments>[0], ticketId: string, requested: unknown) {
  if (!Array.isArray(requested) || requested.length === 0) return undefined
  const ids = new Set(requested.slice(0, MAX_COMMENT_ATTACHMENTS)
    .map(a => (a && typeof a === 'object' ? (a as { id?: unknown }).id : a))
    .filter((id): id is string => typeof id === 'string' && id.length > 0))
  if (ids.size === 0) return undefined
  const listed = (await fetchBackendAttachments(caller, ticketId)) ?? []
  const kept = listed.filter(a => ids.has(a.id)).map(({ id, ticketId: tid, fileName, contentType, fileSize, uploadedAt, url }) =>
    ({ id, ticketId: tid, fileName, contentType, fileSize, uploadedAt, url }))
  return kept.length > 0 ? kept : undefined
}
