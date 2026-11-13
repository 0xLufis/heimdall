import { defineEventHandler } from 'h3'
import { partsInventoryStoreFor } from '../../../utils/partsInventoryStore'
import { organizationKeyFor } from '../../../utils/organizationPartitions'
import { listAssetTemplates, templateInstances, withInstances } from '../../../utils/partsCatalogueBackend'
import { loadBackendParts, toInventoryPart } from '../../../utils/inventoryBackend'

/** The caller's asset templates (backend catalogue) with the parts instantiated from each (backend links, then BFF parts). */
export default defineEventHandler(async (event) => {
  const [templates, backendParts] = await Promise.all([listAssetTemplates(event), loadBackendParts(event)])
  const parts = backendParts.map(r => toInventoryPart(r))
  const store = partsInventoryStoreFor(await organizationKeyFor(event))
  return { success: true, totalCount: templates.length, templates: withInstances(templates, t => templateInstances(t, parts, store.getPartsOfTemplate(t.id))) }
})
