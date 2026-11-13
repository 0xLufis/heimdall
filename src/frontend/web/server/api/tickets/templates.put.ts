import { defineEventHandler, readBody, createError } from 'h3'
import { requirePolicy } from '../../utils/authz'
import { backendFetch } from '../../utils/backendFetch'
import { isGuid } from '../../utils/ticketsStore'
import { ticketTemplateBody } from '../../utils/ticketTemplatesBackend'

/** Updates a template (by its backend GUID `id`) as the caller; shared templates only platform administrators. */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'FunctionalSettingsManagement')
  const body = await readBody(event).catch(() => null)
  if (!body || typeof body !== 'object') throw createError({ statusCode: 400, statusMessage: 'Request body is required' })
  if (!isGuid(body.id)) throw createError({ statusCode: 400, statusMessage: 'Template id (GUID) is required' })
  const template = await backendFetch(event, `ticket-templates/${body.id}`, { method: 'PUT', body: ticketTemplateBody(body) })
  return { success: true, template }
})
