import { defineEventHandler, readBody, createError } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { createAssetTemplate } from '../../../utils/partsCatalogueBackend'

/** Creates an asset template in the backend catalogue (`{ template }`; ComponentManagement). */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  const body = await readBody(event).catch(() => null)
  if (!body || !body.template || !body.template.name) {
    throw createError({ statusCode: 400, statusMessage: 'Invalid template payload. Template name is required.' })
  }
  const template = await createAssetTemplate(event, body.template)
  return { success: true, template: { ...template, instances: [] } }
})
