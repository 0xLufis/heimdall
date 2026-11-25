import { defineEventHandler } from 'h3'
import { listAssetTemplates, templateInstances, withInstances } from '../../../utils/partsCatalogueBackend'
import { loadBackendParts, toInventoryPart } from '../../../utils/inventoryBackend'

/** The caller's asset templates (backend catalogue) with the backend inventory parts instantiated from each. */
export default defineEventHandler(async (event) => {
  const [templates, backendParts] = await Promise.all([listAssetTemplates(event), loadBackendParts(event)])
  const parts = backendParts.map(r => toInventoryPart(r))
  return { success: true, totalCount: templates.length, templates: withInstances(templates, t => templateInstances(t, parts)) }
})
