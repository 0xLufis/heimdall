import { defineEventHandler, createError } from 'h3'
import { backendFetch } from '../../../../utils/backendFetch'
import { isGuid } from '../../../../utils/ticketsStore'

/**
 * Version history of one error definition (`GET /api/v1/ticket-templates/{id}/versions`, newest first):
 * immutable snapshots the backend records whenever the definition's number, name or content changes.
 */
export default defineEventHandler(async (event) => {
  const id = event.context.params?.id
  if (!isGuid(id)) throw createError({ statusCode: 404, statusMessage: 'Template not found' })
  return backendFetch(event, `ticket-templates/${id}/versions`)
})
