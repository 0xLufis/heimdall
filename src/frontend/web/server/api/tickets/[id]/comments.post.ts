import { defineEventHandler, readBody, createError } from 'h3'
import { addCommentToTicket, isGuid, type TicketComment } from '../../../utils/ticketsStore'
import { ensureBetterAuthProfile } from '../../../utils/authProfiles'
import { requireTicketForCaller, ticketCallerFor } from '../../../utils/ticketAccess'
import { backendCommentContent, postBackendComment } from '../../../utils/ticketCommentsBackend'
import { contextSessionUser } from '../../../utils/authHelper'

/**
 * Adds a comment as the signed-in user. Backend tickets: stored by the backend
 * (`POST /api/v1/tickets/{id}/comments`, author = the session user, not the request body); the cache
 * keeps the comment with its transition / attachment links. BFF-only tickets keep it locally.
 */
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
  const transition = body.transition && typeof body.transition === 'object' ? body.transition : undefined
  const attachments = Array.isArray(body.attachments) && body.attachments.length > 0 ? body.attachments : undefined
  const content = backendCommentContent(body.content, transition, attachments)
  if (!content) {
    throw createError({ statusCode: 400, statusMessage: 'Comment content is required.' })
  }

  let comment: TicketComment
  if (isGuid(ticket.id)) {
    const stored = await postBackendComment(caller, ticket.id, content)
    comment = { ...stored, authorUserId: sessionUser.id, ...(transition ? { transition } : {}), ...(attachments ? { attachments } : {}) }
  } else {
    comment = {
      id: `c-${Date.now()}`,
      ticketId: ticket.id,
      authorUserId: sessionUser.id,
      authorName: sessionUser.name || sessionUser.email || sessionUser.id,
      content,
      createdAt: new Date().toISOString(),
      ...(transition ? { transition } : {}),
      ...(attachments ? { attachments } : {})
    }
    await ensureBetterAuthProfile(comment.authorUserId, { name: comment.authorName, role: 'technician' })
  }
  addCommentToTicket(caller.scope, ticket.id, comment)

  return { success: true, comment, ticket }
})
