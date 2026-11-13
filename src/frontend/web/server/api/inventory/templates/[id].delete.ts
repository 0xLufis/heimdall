import { defineEventHandler, createError } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { partsInventoryStoreFor } from '../../../utils/partsInventoryStore'
import { organizationKeyFor } from '../../../utils/organizationPartitions'
import { catalogueKey, deleteAssetTemplate } from '../../../utils/partsCatalogueBackend'

/**
 * Deletes an asset template from the backend catalogue (ComponentManagement). The BFF refuses (409)
 * while legacy BFF parts were instantiated from it; the backend refuses (409) while inventory items
 * were logged from it (`inventory_items.template_id`) or another template extends it.
 */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  const id = catalogueKey(event.context.params?.id)
  const store = partsInventoryStoreFor(await organizationKeyFor(event))
  const instances = store.getPartsOfTemplate(id)
  if (instances.length > 0) {
    throw createError({ statusCode: 409, statusMessage: `Cannot delete template "${id}" because ${instances.length} parts are currently instantiated with it.` })
  }
  await deleteAssetTemplate(event, id)
  return { success: true, deletedId: id }
})
