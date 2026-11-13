import { defineEventHandler, createError } from 'h3'
import { partsInventoryStoreFor } from '../../../../utils/partsInventoryStore'
import { organizationKeyFor } from '../../../../utils/organizationPartitions'
import { catalogueKey, getAssetTemplate, templateInstances } from '../../../../utils/partsCatalogueBackend'
import { loadBackendParts, toInventoryPart } from '../../../../utils/inventoryBackend'

/** A template (backend), its parent template and the parts instantiated from it (backend links, then BFF parts). */
export default defineEventHandler(async (event) => {
  const id = catalogueKey(event.context.params?.id)
  const template = await getAssetTemplate(event, id)
  if (!template) throw createError({ statusCode: 404, statusMessage: `Asset template "${id}" not found.` })
  const [parentTemplate, backendParts] = await Promise.all([
    template.extendsTemplateId ? getAssetTemplate(event, template.extendsTemplateId) : Promise.resolve(null),
    loadBackendParts(event)
  ])
  const store = partsInventoryStoreFor(await organizationKeyFor(event))
  const instances = templateInstances(template, backendParts.map(r => toInventoryPart(r)), store.getPartsOfTemplate(id))
  return { success: true, template: { ...template, instances }, ...(parentTemplate ? { parentTemplate } : {}), instances }
})
