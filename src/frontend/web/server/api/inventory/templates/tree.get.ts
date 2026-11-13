import { defineEventHandler } from 'h3'
import { partsInventoryStoreFor } from '../../../utils/partsInventoryStore'
import { organizationKeyFor } from '../../../utils/organizationPartitions'
import { listAssetTemplates, withInstances } from '../../../utils/partsCatalogueBackend'

/** The caller's asset templates (backend catalogue) with the BFF parts instantiated from each. */
export default defineEventHandler(async (event) => {
  const templates = await listAssetTemplates(event)
  const store = partsInventoryStoreFor(await organizationKeyFor(event))
  return { success: true, totalCount: templates.length, templates: withInstances(templates, id => store.getPartsOfTemplate(id)) }
})
