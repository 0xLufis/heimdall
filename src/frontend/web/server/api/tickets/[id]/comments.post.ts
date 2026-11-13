import { defineEventHandler, readBody, createError } from 'h3'
import { addCommentToTicket } from '../../../utils/ticketsStore'
import { featureFlags } from '../../../utils/featureFlags'
import { ensureBetterAuthProfile } from '../../../utils/authProfiles'
import { requireTicketForCaller, ticketCallerFor } from '../../../utils/ticketAccess'

export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) {
    throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  }

  const body = await readBody(event)
  // Allow empty content for pure transition comments
  if (!body) {
    throw createError({ statusCode: 400, statusMessage: 'Request body is required' })
  }

  // Read as the caller (backend tenant filter); 404 when unknown or not theirs, never a placeholder.
  const caller = await ticketCallerFor(event)
  const ticket = await requireTicketForCaller(caller, id)

  const sessionUser = (event.context as any)?.auth?.user
  const authorUserId = body.authorUserId || sessionUser?.id || (featureFlags.enableDevFeatures ? 'usr-tech-01' : 'usr-admin-primary')
  const authorName = body.authorName || sessionUser?.name || (featureFlags.enableDevFeatures ? 'Technician User' : 'System Administrator')

  // Guarantee comment author has a Better-Auth user profile
  await ensureBetterAuthProfile(authorUserId, { name: authorName, role: 'technician' })

  const newComment = {
    id: `c-${Date.now()}`,
    ticketId: ticket.id,
    authorUserId,
    authorName,
    content: body.content ?? '',
    createdAt: new Date().toISOString(),
    ...(body.transition ? { transition: body.transition } : {}),
    ...(body.attachments && Array.isArray(body.attachments) && body.attachments.length > 0
      ? { attachments: body.attachments }
      : {})
  }

  addCommentToTicket(caller.scope, ticket.id, newComment)

  return {
    success: true,
    comment: newComment,
    ticket
  }
})
