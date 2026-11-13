import { defineEventHandler, readBody, createError } from 'h3'
import { ticketTemplateCatalogFor } from '../../utils/ticketTemplatesStore'
import { organizationKeyFor } from '../../utils/organizationPartitions'
import { requirePolicy } from '../../utils/authz'

export default defineEventHandler(async (event) => {
  // Error templates are functional configuration (same policy as POST /api/tickets/settings).
  await requirePolicy(event, 'FunctionalSettingsManagement')
  // The caller's organisation's catalogue, never another tenant's.
  const catalog = ticketTemplateCatalogFor(await organizationKeyFor(event))
  const body = (await readBody(event).catch(() => null)) || (event as any)._body || (event.node?.req as any)?.body
  if (!body || typeof body !== 'object') {
    throw createError({ statusCode: 400, statusMessage: 'Request body is required' })
  }

  const id = body.id || body.errorCode
  if (!id) {
    throw createError({ statusCode: 400, statusMessage: 'Template id or errorCode is required' })
  }

  const updated = catalog.update(id, body)
  if (!updated) {
    throw createError({ statusCode: 404, statusMessage: `Template with ID '${id}' not found` })
  }

  return {
    success: true,
    template: updated
  }
})
