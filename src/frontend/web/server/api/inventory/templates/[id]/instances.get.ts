import { defineEventHandler, createError } from 'h3'
import { partsInventoryStoreFor } from '../../../../utils/partsInventoryStore'
import { organizationKeyFor } from '../../../../utils/organizationPartitions'
import { catalogueKey, getAssetTemplate } from '../../../../utils/partsCatalogueBackend'

/** A template (backend), its parent template and the BFF parts instantiated from it. */
export default defineEventHandler(async (event) => {
  const id = catalogueKey(event.context.params?.id)
  const template = await getAssetTemplate(event, id)
  if (!template) throw createError({ statusCode: 404, statusMessage: `Asset template "${id}" not found.` })
  const parentTemplate = template.extendsTemplateId ? await getAssetTemplate(event, template.extendsTemplateId) : null
  const store = partsInventoryStoreFor(await organizationKeyFor(event))
  const instances = store.getPartsOfTemplate(id)
  return { success: true, template: { ...template, instances }, ...(parentTemplate ? { parentTemplate } : {}), instances }
})
