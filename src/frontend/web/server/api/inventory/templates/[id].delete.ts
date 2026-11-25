import { defineEventHandler } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { catalogueKey, deleteAssetTemplate } from '../../../utils/partsCatalogueBackend'

/**
 * Deletes an asset template from the backend catalogue (ComponentManagement). The backend refuses (409) while
 * inventory items were logged from it (`inventory_items.template_id`) or another template extends it.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  const id = catalogueKey(event.context.params?.id)
  await deleteAssetTemplate(event, id)
  return { success: true, deletedId: id }
})
