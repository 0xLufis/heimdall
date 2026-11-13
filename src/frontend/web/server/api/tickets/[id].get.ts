import { defineEventHandler, createError } from 'h3'
import { requireTicketForCaller, ticketCallerFor } from '../../utils/ticketAccess'

export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!id) {
    throw createError({ statusCode: 400, statusMessage: 'Ticket ID is required' })
  }

  // Read as the caller: the backend's tenant filter decides, never another caller's cached copy.
  const ticket = await requireTicketForCaller(await ticketCallerFor(event), id)
  return { ticket }
})
