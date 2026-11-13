import { defineEventHandler, readBody, createError } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { catalogueKey, patchAssetTemplate } from '../../../utils/partsCatalogueBackend'

/**
 * Updates the given template fields in the backend catalogue (`{ updates }`; omitted fields stay,
 * `fixedFields` merges key by key, an empty `extendsTemplateId` removes the parent). ComponentManagement.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  const id = catalogueKey(event.context.params?.id)
  const body = await readBody(event).catch(() => null)
  if (!body || !body.updates) throw createError({ statusCode: 400, statusMessage: 'Update payload is required.' })
  const template = await patchAssetTemplate(event, id, body.updates)
  return { success: true, template }
})
