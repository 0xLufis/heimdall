import { defineEventHandler } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { catalogueKey, deleteSupplier } from '../../../utils/partsCatalogueBackend'

/** Deletes a supplier from the backend parts catalogue (ComponentManagement). */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  const id = catalogueKey(event.context.params?.id)
  await deleteSupplier(event, id)
  return { success: true, deletedId: id }
})
