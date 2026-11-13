import { defineEventHandler, readBody, createError } from 'h3'
import { requirePolicy } from '../../utils/authz'
import { backendFetch } from '../../utils/backendFetch'
import { ticketTemplateBody } from '../../utils/ticketTemplatesBackend'

/** Creates a template in the backend as the caller (FunctionalSettingsManagement; 409 for a duplicate error code). */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'FunctionalSettingsManagement')
  const body = await readBody(event).catch(() => null)
  if (!body || typeof body !== 'object') throw createError({ statusCode: 400, statusMessage: 'Invalid payload: body is required.' })
  if (!body.errorCode || !body.shortDescription || !body.category) {
    throw createError({ statusCode: 400, statusMessage: 'Missing required template fields: errorCode, shortDescription, and category are mandatory.' })
  }
  const template = await backendFetch(event, 'ticket-templates', { method: 'POST', body: ticketTemplateBody(body) })
  return { success: true, template }
})
