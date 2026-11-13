import { defineEventHandler, readBody, createError } from 'h3'
import { requirePolicy } from '../../utils/authz'
import { createSupplier } from '../../utils/partsCatalogueBackend'

/** Creates a supplier in the backend parts catalogue (ComponentManagement; the id is generated when omitted). */
export default defineEventHandler(async (event) => {
  await requirePolicy(event, 'ComponentManagement')
  const body = await readBody(event).catch(() => null)
  if (!body || !body.name) throw createError({ statusCode: 400, statusMessage: 'Supplier name is required.' })
  return createSupplier(event, body)
})
