import { defineEventHandler } from 'h3'
import { requirePolicy } from '../../../../utils/authz'
import { catalogueKey, deleteSparePartPolicy } from '../../../../utils/partsCatalogueBackend'

/** Deletes a spare-part policy from the backend catalogue (ComponentManagement). */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  const id = catalogueKey(event.context.params?.id)
  await deleteSparePartPolicy(event, id)
  return { success: true, deletedId: id }
})
