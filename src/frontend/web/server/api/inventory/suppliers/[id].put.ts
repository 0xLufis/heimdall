import { defineEventHandler, readBody, createError } from 'h3'
import { requirePolicy } from '../../../utils/authz'
import { catalogueKey, updateSupplier } from '../../../utils/partsCatalogueBackend'

/** Replaces a supplier's fields (ComponentManagement; shared suppliers only platform administrators). */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  const id = catalogueKey(event.context.params?.id)
  const body = await readBody(event).catch(() => null)
  if (!body || !body.name) throw createError({ statusCode: 400, statusMessage: 'Supplier name is required.' })
  return updateSupplier(event, id, body)
})
